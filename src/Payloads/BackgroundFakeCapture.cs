using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using AutoZapret.Core;
using AutoZapret.Zapret;

namespace AutoZapret.Payloads
{
    /// <summary>
    /// Фоновое снятие фейков с посещаемых сайтов (галочка в настройках).
    ///
    /// WinDivert открывается в режиме sniff с приоритетом 5000 — чуть выше
    /// winws (2000): на каждом уровне приоритета пакет достаётся одному
    /// обработчику, а sniff-копия не забирает пакет у движка. Фильтр узкий:
    /// только исходящий TCP/443, начинающийся с ClientHello, и UDP/443 с
    /// QUIC Initial (>= 1200 байт).
    ///
    /// Снятое складывается в Paths.UserFakesDir (data/state/fakes-user),
    /// а не в assets: обновление программы не должно стирать свои фейки.
    /// Повторы не пишутся: HashSet по имени файла + проверка на диске.
    /// </summary>
    public sealed class BackgroundFakeCapture
    {
        public const int MaxFiles = 300;

        private const string Filter =
            "outbound and ((tcp.DstPort == 443 and tcp.PayloadLength >= 6 and " +
            "tcp.Payload[0] == 0x16 and tcp.Payload[1] == 0x03 and tcp.Payload[5] == 0x01) or " +
            "(udp.DstPort == 443 and udp.PayloadLength >= 1200))";

        private readonly object _gate = new object();
        private readonly HashSet<string> _seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private Thread _thread;
        private IntPtr _handle;
        private volatile bool _running;
        private string _status = "выключен";
        private string _lastError = "";
        private int _saved;
        private bool _limitLogged;
        private int _epoch;

        /// <summary>Имя сохранённого файла (для лога/статуса). Вызывается из фонового потока.</summary>
        public event Action<string> Captured;

        public bool IsRunning { get { return _running; } }

        public string Status { get { lock (_gate) return _status; } }

        public string LastError { get { lock (_gate) return _lastError; } }

        public void Start()
        {
            Thread thread;

            lock (_gate)
            {
                if (_running) return;

                _running = true;
                _lastError = "";
                _status = "запуск…";
                _saved = 0;
                _limitLogged = false;
                _seen.Clear();

                int epoch = ++_epoch;
                thread = new Thread(delegate () { Run(epoch); })
                {
                    IsBackground = true,
                    Name = "fake-capture"
                };
                _thread = thread;
            }

            try
            {
                thread.Start();
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    if (_thread == thread) _thread = null;
                    _running = false;
                    _lastError = "не удалось запустить поток: " + ex.Message;
                    _status = "ошибка: " + _lastError;
                }
                Log.Warn("CAP", _lastError);
            }
        }

        public void Stop()
        {
            Thread thread;

            lock (_gate)
            {
                thread = _thread;
                _running = false;
            }

            CloseHandle();

            if (thread != null && thread != Thread.CurrentThread)
            {
                try { thread.Join(1500); } catch { }
            }

            lock (_gate)
            {
                if (_thread == thread) _thread = null;
                if (!_running)
                {
                    _status = _lastError.Length > 0 ? "ошибка: " + _lastError : "выключен";
                }
            }
        }

        // ------------------------------------------------------------- поток

        private void Run(int epoch)
        {
            IntPtr addressPtr = IntPtr.Zero;

            try
            {
                if (!WinDivertInterop.IsAvailable())
                {
                    Fail(epoch, "WinDivert.dll не найден в " + Paths.EngineBinDir);
                    return;
                }

                IntPtr handle;
                try
                {
                    handle = WinDivertInterop.WinDivertOpen(
                        Filter, WinDivertInterop.LayerNetwork, (short)5000, WinDivertInterop.FlagSniff);
                }
                catch (Exception ex)
                {
                    Fail(epoch, ex is DllNotFoundException
                        ? "WinDivert.dll не загрузилась: " + ex.Message
                        : "WinDivert не открылся: " + ex.Message);
                    return;
                }

                if (handle == IntPtr.Zero || handle == new IntPtr(-1))
                {
                    int code = Marshal.GetLastWin32Error();
                    Fail(epoch, code == 5
                        ? "WinDivert не открылся (код 5): нужны права администратора"
                        : "WinDivert не открылся (код " + code + ")");
                    return;
                }

                lock (_gate)
                {
                    if (!_running || epoch != _epoch)
                    {
                        try { WinDivertInterop.WinDivertClose(handle); } catch { }
                        return;
                    }
                    _handle = handle;
                }

                SetStatus("снимаю фейки с трафика…");

                addressPtr = Marshal.AllocHGlobal(WinDivertInterop.AddressSize);
                byte[] packet = new byte[WinDivertInterop.MaxPacketSize];
                byte[] address = new byte[WinDivertInterop.AddressSize];

                while (_running && epoch == _epoch)
                {
                    uint recvLen;
                    bool ok = WinDivertInterop.WinDivertRecv(
                        handle, packet, (uint)packet.Length, out recvLen, addressPtr);

                    if (!ok)
                    {
                        int code = Marshal.GetLastWin32Error();

                        // 6/995 — handle закрыт нами в Stop(), штатный выход
                        if (code == 6 || code == 995 || code == 1223) break;

                        if (code == WinDivertInterop.ErrorTimeout || code == WinDivertInterop.ErrorNoData)
                        {
                            Thread.Sleep(20);
                            continue;
                        }

                        if (!_running || epoch != _epoch) break;

                        Fail(epoch, "ошибка приёма WinDivert (код " + code + ")");
                        break;
                    }

                    if (recvLen < 20) continue;

                    try
                    {
                        Marshal.Copy(addressPtr, address, 0, WinDivertInterop.AddressSize);
                        WinDivertAddress addr = WinDivertAddress.FromBuffer(address);

                        PacketInfo info;
                        if (!PacketParser.TryParse(packet, (int)recvLen, addr.IsIPv6, out info)) continue;
                        if (!info.HasPayload || info.DstPort != 443) continue;

                        if (info.IsTcp) HandleTcp(packet, info);
                        else if (info.IsUdp) HandleUdp(packet, info);
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("CAP", "разбор пакета: " + ex.Message);
                    }
                }
            }
            catch (Exception ex)
            {
                bool current;
                lock (_gate)
                {
                    current = _running && epoch == _epoch;
                    if (current) _lastError = ex.GetType().Name + ": " + ex.Message;
                }
                if (current) Log.Warn("CAP", "поток снятия: " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                CloseHandle();

                if (addressPtr != IntPtr.Zero)
                {
                    try { Marshal.FreeHGlobal(addressPtr); } catch { }
                }

                lock (_gate)
                {
                    if (epoch == _epoch)
                    {
                        if (_thread == Thread.CurrentThread) _thread = null;
                        _running = false;
                        _status = _lastError.Length > 0 ? "ошибка: " + _lastError : "выключен";
                    }
                }
            }
        }

        // -------------------------------------------------------- разбор пакетов

        private void HandleTcp(byte[] packet, PacketInfo info)
        {
            int offset = info.PayloadOffset;
            int length = info.PayloadLength;

            if (length < 6) return;
            if (packet[offset] != 0x16 || packet[offset + 1] != 0x03 || packet[offset + 5] != 0x01) return;

            int recordLength = (packet[offset + 3] << 8) | packet[offset + 4];
            if (recordLength <= 0 || 5 + recordLength > length) return;

            byte[] data = new byte[5 + recordLength];
            Buffer.BlockCopy(packet, offset, data, 0, data.Length);

            string reason;
            if (PayloadValidator.DetectKind(data, out reason) != PayloadKind.TlsClientHello) return;

            string sni = PayloadValidator.ExtractSni(data, PayloadKind.TlsClientHello);
            sni = FakeGenerator.NormalizeHost(sni);
            if (sni.Length == 0) return;

            string name = FakeGenerator.FileNameFor(sni, PayloadKind.TlsClientHello);
            SaveOnce(name, data, sni);
        }

        private void HandleUdp(byte[] packet, PacketInfo info)
        {
            int offset = info.PayloadOffset;
            int length = info.PayloadLength;

            if (length < 1200) return;
            if ((packet[offset] & 0x80) == 0) return;

            byte[] data = new byte[length];
            Buffer.BlockCopy(packet, offset, data, 0, length);

            string reason;
            if (PayloadValidator.DetectKind(data, out reason) != PayloadKind.QuicInitial) return;

            string sni = "";
            try { QuicCrypto.TryExtractSni(data, out sni); } catch { sni = ""; }
            sni = FakeGenerator.NormalizeHost(sni);

            string name;
            if (sni.Length > 0)
            {
                name = FakeGenerator.FileNameFor(sni, PayloadKind.QuicInitial);
            }
            else
            {
                name = "quic_initial_captured_" + ShortHash(data) + ".bin";
            }

            SaveOnce(name, data, sni.Length > 0 ? sni : "без SNI");
        }

        // ------------------------------------------------------------- сохранение

        private void SaveOnce(string name, byte[] data, string sni)
        {
            try
            {
                lock (_gate)
                {
                    if (_seen.Contains(name)) return;
                }

                string dir = Paths.UserFakesDir;
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, name);

                if (File.Exists(path))
                {
                    lock (_gate) _seen.Add(name);
                    return;
                }

                if (CountFiles(dir) >= MaxFiles)
                {
                    bool log;
                    lock (_gate)
                    {
                        log = !_limitLogged;
                        _limitLogged = true;
                    }
                    if (log) Log.Info("CAP", "лимит " + MaxFiles + " файлов исчерпан, новые фейки не сохраняю");
                    return;
                }

                AtomicFile.WriteAllBytes(path, data);

                lock (_gate)
                {
                    _seen.Add(name);
                    _saved++;
                    _status = "снимаю фейки с трафика… снято " + _saved;
                }

                Log.Info("CAP", "снят " + name + " (" + data.Length + " Б" +
                                  (sni.Length > 0 ? ", " + sni : "") + ")");

                Action<string> handler = Captured;
                if (handler != null)
                {
                    try { handler(name); }
                    catch (Exception ex) { Log.Warn("CAP", "подписчик: " + ex.Message); }
                }
            }
            catch (Exception ex)
            {
                Log.Warn("CAP", "сохранение " + name + ": " + ex.Message);
            }
        }

        private static int CountFiles(string dir)
        {
            try { return Directory.GetFiles(dir, "*.bin").Length; }
            catch { return 0; }
        }

        private static string ShortHash(byte[] data)
        {
            int count = Math.Min(data.Length, 64);
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(data, 0, count);
                char[] text = new char[8];
                for (int i = 0; i < 4; i++)
                {
                    text[i * 2] = Hex(hash[i] >> 4);
                    text[i * 2 + 1] = Hex(hash[i] & 0x0F);
                }
                return new string(text);
            }
        }

        private static char Hex(int value)
        {
            return (char)(value < 10 ? ('0' + value) : ('a' + (value - 10)));
        }

        // ------------------------------------------------------------- служебное

        private void CloseHandle()
        {
            IntPtr handle;
            lock (_gate)
            {
                handle = _handle;
                _handle = IntPtr.Zero;
            }

            if (handle != IntPtr.Zero)
            {
                try { WinDivertInterop.WinDivertClose(handle); } catch { }
            }
        }

        private void SetStatus(string text)
        {
            lock (_gate) _status = text;
        }

        private void Fail(int epoch, string message)
        {
            bool current;
            lock (_gate)
            {
                current = epoch == _epoch;
                if (current)
                {
                    _lastError = message;
                    _status = "ошибка: " + message;
                }
            }
            if (current) Log.Warn("CAP", message);
        }
    }
}
