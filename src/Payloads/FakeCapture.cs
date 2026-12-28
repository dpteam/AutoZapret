using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AutoZapret.Core;
using AutoZapret.Zapret;

namespace AutoZapret.Payloads
{
    /// <summary>
    /// Результат снятия или генерации фейка.
    ///
    /// Source — честная строка источника: «снято с сайта (Schannel)»,
    /// «снято с сайта (QUIC)», «сгенерирован ClientHello (резерв)» и т.п.
    /// Detail — пояснение, в том числе причина, по которой пришлось уйти в резерв.
    /// </summary>
    public sealed class CaptureResult
    {
        public bool Ok;
        public byte[] Data;
        public PayloadKind Kind = PayloadKind.Unknown;
        public string Sni = "";
        public string Source = "";
        public string Detail = "";
        public string Error = "";
    }

    /// <summary>
    /// Снятие настоящих фейков с сайтов.
    ///
    /// TLS: локальный клиент Windows (Schannel через SslStream) подключается к
    /// нашему же TcpListener на 127.0.0.1, отдаёт свой настоящий ClientHello,
    /// а мы его читаем. Ни WinDivert, ни прав администратора не нужно — это
    /// не слежка за трафиком, а собственный процесс на петле.
    ///
    /// QUIC: настоящий Initial ловится с исходящего трафика WinDivert в режиме
    /// sniff (копия без перехвата), пока наш HttpClient делает HTTP/3-запрос.
    /// Без прав/драйвера честно возвращаем ошибку — вызывающий возьмёт резерв
    /// (синтетический QUIC Initial с настоящим ClientHello в CRYPTO).
    /// </summary>
    public static class FakeCapture
    {
        private const int TlsTotalBudgetMs = 8000;
        private const int SiteConnectTimeoutMs = 3000;
        private const int SiteReadTimeoutMs = 3000;

        // ------------------------------------------------------------------ TLS

        public static CaptureResult CaptureTls(string domain)
        {
            CaptureResult result = new CaptureResult { Kind = PayloadKind.TlsClientHello };

            string host = FakeGenerator.NormalizeHost(domain);
            if (host.Length == 0)
            {
                result.Error = "нужен домен для SNI";
                return result;
            }

            Stopwatch total = Stopwatch.StartNew();
            byte[] hello = null;
            string error = "";

            try
            {
                hello = CaptureLoopbackHello(host, 4000, out error);
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
            }

            if (hello == null || hello.Length < 5)
            {
                result.Error = error.Length > 0 ? error : "ClientHello не снят";
                return result;
            }

            string reason;
            if (PayloadValidator.DetectKind(hello, out reason) != PayloadKind.TlsClientHello)
            {
                result.Error = "снятый ClientHello не прошёл проверку: " + reason;
                return result;
            }

            string sni = PayloadValidator.ExtractSni(hello, PayloadKind.TlsClientHello);
            if (sni.Length == 0)
            {
                result.Error = "Schannel не прислал SNI для " + host;
                return result;
            }
            if (!string.Equals(sni, host, StringComparison.OrdinalIgnoreCase))
            {
                result.Error = "SNI в снятом ClientHello не совпал: " + sni + " вместо " + host;
                return result;
            }

            string detail;
            try
            {
                detail = ProbeRealSite(host, hello, total);
            }
            catch (Exception ex)
            {
                detail = "сайт не ответил (" + ex.Message + "), снято локально";
            }

            result.Ok = true;
            result.Data = hello;
            result.Kind = PayloadKind.TlsClientHello;
            result.Sni = host;
            result.Source = "снято с сайта (Schannel)";
            result.Detail = detail;
            return result;
        }

        /// <summary>
        /// Снимает настоящий ClientHello у локального Schannel. Релей на
        /// 127.0.0.1 намеренно не завершает рукопожатие: клиенту нужен только
        /// первый полёт, поэтому рукопожатие отменяется сразу после снятия.
        /// </summary>
        private static byte[] CaptureLoopbackHello(string host, int timeoutMs, out string error)
        {
            error = "";
            TcpListener listener = null;

            try
            {
                listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;

                TcpListener owner = listener;
                byte[] handshake = null;
                string readError = "";
                CancellationTokenSource cts = new CancellationTokenSource(timeoutMs);

                Task server = Task.Run(delegate ()
                {
                    try
                    {
                        using (TcpClient accepted = owner.AcceptTcpClientAsync(cts.Token).GetAwaiter().GetResult())
                        {
                            NetworkStream stream = accepted.GetStream();
                            stream.ReadTimeout = timeoutMs;
                            handshake = ReadClientHelloHandshake(stream, out readError);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        readError = "таймаут локального снятия ClientHello";
                    }
                    catch (Exception ex)
                    {
                        readError = ex.Message;
                    }
                });

                Task client = Task.Run(delegate ()
                {
                    TcpClient tcp = null;
                    SslStream ssl = null;
                    try
                    {
                        tcp = new TcpClient();
                        tcp.Connect(IPAddress.Loopback, port);

                        ssl = new SslStream(tcp.GetStream(), false, delegate { return true; });

                        // Колбэк проверки сертификата уже задан в конструкторе SslStream:
                        // повторно в options его ставить нельзя (InvalidOperationException).
                        SslClientAuthenticationOptions options = new SslClientAuthenticationOptions
                        {
                            TargetHost = host
                        };

                        ssl.AuthenticateAsClientAsync(options, cts.Token).GetAwaiter().GetResult();
                    }
                    catch
                    {
                        // Релей намеренно не отвечает: рукопожатие не завершается,
                        // и это штатный исход локального снятия.
                    }
                    finally
                    {
                        try { if (ssl != null) ssl.Dispose(); } catch { }
                        try { if (tcp != null) tcp.Close(); } catch { }
                    }
                });

                try { Task.WaitAny(new Task[] { server, client }, timeoutMs + 500); } catch { }

                cts.Cancel();

                try { server.Wait(500); } catch { }
                try { client.Wait(500); } catch { }

                if (handshake == null || handshake.Length == 0)
                {
                    error = readError.Length > 0 ? readError : "ClientHello не получен";
                    return null;
                }

                int length = handshake.Length;
                if (length > 65535)
                {
                    error = "недопустимая длина ClientHello: " + length;
                    return null;
                }

                // Пересобираем в одну валидную TLS-запись: заголовок 0x16 0x03 0x01.
                byte[] record = new byte[5 + length];
                record[0] = 0x16;
                record[1] = 0x03;
                record[2] = 0x01;
                record[3] = (byte)(length >> 8);
                record[4] = (byte)(length & 0xFF);
                Buffer.BlockCopy(handshake, 0, record, 5, length);
                return record;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
                return null;
            }
            finally
            {
                try { if (listener != null) listener.Stop(); } catch { }
            }
        }

        /// <summary>Читает handshake-байты ClientHello, склеивая записи 0x16.</summary>
        private static byte[] ReadClientHelloHandshake(NetworkStream stream, out string error)
        {
            error = "";
            byte[] header = new byte[5];

            if (!ReadExact(stream, header, 5))
            {
                error = "локальный клиент закрыл соединение до ClientHello";
                return null;
            }

            using (MemoryStream handshake = new MemoryStream(512))
            {
                for (int recordIndex = 0; recordIndex < 16; recordIndex++)
                {
                    if (header[0] != 0x16)
                    {
                        error = "первая запись не handshake (тип " + header[0] + ")";
                        return null;
                    }

                    int length = (header[3] << 8) | header[4];
                    if (length <= 0 || length > 18432)
                    {
                        error = "недопустимая длина TLS-записи: " + length;
                        return null;
                    }

                    byte[] body = new byte[length];
                    if (!ReadExact(stream, body, length))
                    {
                        error = "обрыв при чтении записи ClientHello";
                        return null;
                    }

                    if (recordIndex == 0 && body[0] != 0x01)
                    {
                        error = "handshake не ClientHello (тип " + body[0] + ")";
                        return null;
                    }

                    handshake.Write(body, 0, body.Length);
                    byte[] all = handshake.ToArray();

                    if (all.Length >= 4)
                    {
                        int need = 4 + ((all[1] << 16) | (all[2] << 8) | all[3]);
                        if (all.Length >= need)
                        {
                            byte[] result = new byte[need];
                            Buffer.BlockCopy(all, 0, result, 0, need);
                            return result;
                        }
                    }

                    if (recordIndex == 15 || !ReadExact(stream, header, 5))
                    {
                        error = "ClientHello не завершён (получено " + all.Length + " Б)";
                        return null;
                    }
                }
            }

            error = "слишком много записей в ClientHello";
            return null;
        }

        private static bool ReadExact(Stream stream, byte[] buffer, int count)
        {
            int offset = 0;
            while (offset < count)
            {
                int n = stream.Read(buffer, offset, count - offset);
                if (n <= 0) return false;
                offset += n;
            }
            return true;
        }

        /// <summary>
        /// Отправляет снятый ClientHello на настоящий host:443 и ждёт любые
        /// байты ответа. Это только подтверждение, что сайт/DPI ответил;
        /// неудача не делает снятие ошибочным.
        /// </summary>
        private static string ProbeRealSite(string host, byte[] hello, Stopwatch total)
        {
            try
            {
                Task<IPAddress[]> resolve = Task.Run(delegate () { return Dns.GetHostAddresses(host); });
                IPAddress[] addresses = null;
                if (resolve.Wait(1500)) addresses = resolve.Result;

                if (addresses == null || addresses.Length == 0)
                    return "сайт не ответил (DNS), снято локально";

                List<IPAddress> v4 = new List<IPAddress>();
                foreach (IPAddress address in addresses)
                {
                    if (address.AddressFamily == AddressFamily.InterNetwork) v4.Add(address);
                }
                if (v4.Count == 0)
                    return "сайт не ответил (нет IPv4-адреса), снято локально";

                string lastError = "";
                int tried = 0;

                foreach (IPAddress address in v4)
                {
                    if (tried >= 2) break;
                    tried++;

                    int remaining = TlsTotalBudgetMs - (int)total.ElapsedMilliseconds;
                    if (remaining < 300)
                    {
                        lastError = "исчерпан бюджет времени";
                        break;
                    }

                    TcpClient site = new TcpClient();
                    try
                    {
                        Task connect = site.ConnectAsync(address, 443);
                        if (!connect.Wait(Math.Min(SiteConnectTimeoutMs, remaining)))
                        {
                            lastError = "таймаут подключения";
                            continue;
                        }

                        NetworkStream ns = site.GetStream();
                        ns.WriteTimeout = 1500;
                        ns.Write(hello, 0, hello.Length);
                        ns.Flush();

                        remaining = TlsTotalBudgetMs - (int)total.ElapsedMilliseconds;
                        if (remaining < 200) remaining = 200;
                        ns.ReadTimeout = Math.Min(SiteReadTimeoutMs, remaining);

                        byte[] buffer = new byte[4096];
                        int got = ns.Read(buffer, 0, buffer.Length);
                        if (got > 0) return "сайт ответил " + got + " Б";
                        return "сайт закрыл соединение без ответа, снято локально";
                    }
                    catch (Exception ex)
                    {
                        Exception inner = ex is AggregateException && ex.InnerException != null ? ex.InnerException : ex;
                        lastError = inner.Message;
                    }
                    finally
                    {
                        try { site.Close(); } catch { }
                    }
                }

                if (lastError.Length == 0) lastError = "нет ответа";
                return "сайт не ответил (" + lastError + "), снято локально";
            }
            catch (Exception ex)
            {
                return "сайт не ответил (" + ex.Message + "), снято локально";
            }
        }

        // ----------------------------------------------------------------- QUIC

        public static CaptureResult CaptureQuic(string domain, int timeoutMs = 6000)
        {
            CaptureResult result = new CaptureResult { Kind = PayloadKind.QuicInitial };

            string host = FakeGenerator.NormalizeHost(domain);
            if (host.Length == 0)
            {
                result.Error = "нужен домен";
                return result;
            }
            result.Sni = host;

            if (!WinDivertInterop.IsAvailable())
            {
                result.Error = "WinDivert.dll не найден в " + Paths.EngineBinDir;
                return result;
            }

            IntPtr handle;
            try
            {
                handle = WinDivertInterop.WinDivertOpen(
                    "outbound and udp.DstPort == 443 and udp.PayloadLength >= 1200",
                    WinDivertInterop.LayerNetwork, 0, WinDivertInterop.FlagSniff);
            }
            catch (Exception ex)
            {
                result.Error = ex is DllNotFoundException
                    ? "WinDivert.dll не загрузилась: " + ex.Message
                    : "WinDivert не открылся: " + ex.GetType().Name + ": " + ex.Message;
                return result;
            }

            if (handle == IntPtr.Zero || handle == new IntPtr(-1))
            {
                int code = Marshal.GetLastWin32Error();
                result.Error = code == 5
                    ? "WinDivert не открылся (код 5): нужны права администратора"
                    : "WinDivert не открылся (код " + code + ")";
                return result;
            }

            IntPtr addressPtr = IntPtr.Zero;
            byte[] packet = new byte[WinDivertInterop.MaxPacketSize];
            byte[] address = new byte[WinDivertInterop.AddressSize];
            byte[] captured = null;
            string readError = "";
            ManualResetEventSlim gotPacket = new ManualResetEventSlim(false);
            CancellationTokenSource requestCancel = new CancellationTokenSource();
            int waitMs = Math.Max(1000, timeoutMs);

            try
            {
                addressPtr = Marshal.AllocHGlobal(WinDivertInterop.AddressSize);
                IntPtr recvAddress = addressPtr;

                Thread reader = new Thread(delegate ()
                {
                    try
                    {
                        while (!gotPacket.IsSet)
                        {
                            uint recvLen;
                            bool ok = WinDivertInterop.WinDivertRecv(
                                handle, packet, (uint)packet.Length, out recvLen, recvAddress);

                            if (!ok)
                            {
                                int code = Marshal.GetLastWin32Error();
                                if (code == 6 || code == 995 || code == 1223) break;
                                if (code == WinDivertInterop.ErrorTimeout || code == WinDivertInterop.ErrorNoData)
                                {
                                    Thread.Sleep(10);
                                    continue;
                                }
                                readError = "ошибка приёма WinDivert (код " + code + ")";
                                break;
                            }

                            if (recvLen < 20) continue;

                            Marshal.Copy(recvAddress, address, 0, WinDivertInterop.AddressSize);
                            WinDivertAddress addr = WinDivertAddress.FromBuffer(address);

                            PacketInfo info;
                            if (!PacketParser.TryParse(packet, (int)recvLen, addr.IsIPv6, out info)) continue;
                            if (!info.IsUdp || info.DstPort != 443) continue;
                            if (!info.HasPayload || info.PayloadLength < 1200) continue;
                            if ((packet[info.PayloadOffset] & 0x80) == 0) continue;

                            byte[] payload = new byte[info.PayloadLength];
                            Buffer.BlockCopy(packet, info.PayloadOffset, payload, 0, info.PayloadLength);
                            captured = payload;
                            gotPacket.Set();
                            break;
                        }
                    }
                    catch (Exception ex)
                    {
                        readError = ex.Message;
                    }
                })
                { IsBackground = true, Name = "quic-capture" };

                reader.Start();

                Task request = Task.Run(delegate ()
                {
                    try
                    {
                        using (SocketsHttpHandler handler = new SocketsHttpHandler())
                        using (HttpClient http = new HttpClient(handler))
                        {
                            http.Timeout = TimeSpan.FromMilliseconds(Math.Min(5000, waitMs));
                            http.DefaultRequestVersion = HttpVersion.Version30;
                            http.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact;

                            using (HttpRequestMessage message = new HttpRequestMessage(HttpMethod.Get, "https://" + host + "/"))
                            using (http.Send(message, HttpCompletionOption.ResponseHeadersRead, requestCancel.Token))
                            {
                            }
                        }
                    }
                    catch
                    {
                        // Ответ не важен: важно, чтобы клиент отправил Initial.
                    }
                });

                Stopwatch waited = Stopwatch.StartNew();
                while (waited.ElapsedMilliseconds < waitMs)
                {
                    if (gotPacket.Wait(50)) break;
                    if (request.IsCompleted && waited.ElapsedMilliseconds > 150)
                    {
                        // Запрос завершился (например HTTP/3 не поддержан) —
                        // даём драйверу короткую паузу на последний пакет.
                        gotPacket.Wait(200);
                        break;
                    }
                }

                requestCancel.Cancel();
                try { WinDivertInterop.WinDivertClose(handle); } catch { }
                handle = IntPtr.Zero;

                try { reader.Join(1500); } catch { }
                try { request.Wait(300); } catch { }
            }
            catch (Exception ex)
            {
                readError = ex.GetType().Name + ": " + ex.Message;
            }
            finally
            {
                requestCancel.Cancel();
                try { if (handle != IntPtr.Zero) WinDivertInterop.WinDivertClose(handle); } catch { }
                try { if (addressPtr != IntPtr.Zero) Marshal.FreeHGlobal(addressPtr); } catch { }
                try { gotPacket.Dispose(); } catch { }
            }

            if (captured == null)
            {
                result.Error = readError.Length > 0 ? readError : "QUIC Initial не пойман за " + waitMs + " мс";
                return result;
            }

            string reason;
            if (PayloadValidator.DetectKind(captured, out reason) != PayloadKind.QuicInitial)
            {
                result.Error = "пойманный QUIC-пакет не прошёл проверку: " + reason;
                return result;
            }

            string sni = "";
            try { QuicCrypto.TryExtractSni(captured, out sni); } catch { sni = ""; }

            result.Ok = true;
            result.Data = captured;
            result.Kind = PayloadKind.QuicInitial;
            result.Sni = sni;
            result.Source = "снято с сайта (QUIC)";
            result.Detail = sni.Length > 0
                ? "пакет " + captured.Length + " Б, SNI " + sni
                : "пакет " + captured.Length + " Б";
            return result;
        }

        // ------------------------------------------------------------- фасад

        public static CaptureResult Capture(string domain, string type)
        {
            CaptureResult result = new CaptureResult();

            string host = FakeGenerator.NormalizeHost(domain);
            if (host.Length == 0)
            {
                result.Error = "нужен домен";
                return result;
            }

            bool quic = string.Equals(type, "quic", StringComparison.OrdinalIgnoreCase);

            CaptureResult captured = quic ? CaptureQuic(host) : CaptureTls(host);
            if (captured != null && captured.Ok && captured.Data != null && captured.Data.Length > 0)
            {
                if (string.IsNullOrEmpty(captured.Sni)) captured.Sni = host;
                return captured;
            }

            string failure = captured != null && captured.Error.Length > 0 ? captured.Error : "не снято";

            if (quic)
            {
                byte[] data = QuicCrypto.BuildInitialWithSni(host, FakeGenerator.QuicSize);
                if (data == null)
                {
                    result.Error = "QUIC Initial не снят (" + failure + ") и резерв не собран";
                    return result;
                }

                string reason;
                if (PayloadValidator.DetectKind(data, out reason) != PayloadKind.QuicInitial)
                {
                    result.Error = "сгенерированный QUIC Initial не прошёл проверку: " + reason;
                    return result;
                }

                result.Ok = true;
                result.Data = data;
                result.Kind = PayloadKind.QuicInitial;
                result.Sni = host;
                result.Source = "сгенерирован QUIC Initial с SNI (резерв)";
                result.Detail = failure;
                return result;
            }

            GeneratedFake fake = FakeGenerator.TlsClientHello(host, FakeGenerator.DefaultTlsSize);
            if (fake == null || !fake.Valid || fake.Data == null)
            {
                result.Error = "ClientHello не снят (" + failure + ") и резерв не собран: " +
                               (fake != null ? fake.Error : "нет данных");
                return result;
            }

            result.Ok = true;
            result.Data = fake.Data;
            result.Kind = PayloadKind.TlsClientHello;
            result.Sni = host;
            result.Source = "сгенерирован ClientHello (резерв)";
            result.Detail = failure;
            return result;
        }

        // ------------------------------------------------------------- сохранение

        /// <summary>
        /// Сохраняет снятый/сгенерированный фейк в Paths.UserFakesDir.
        /// Имя — по SNI и типу; совпадающие байты не переписываются.
        /// PayloadLibrary.Invalidate() здесь не вызывается — это делает AppHost.
        /// </summary>
        public static string SaveToUserFakes(CaptureResult capture, out string error)
        {
            error = "";

            if (capture == null || !capture.Ok || capture.Data == null || capture.Data.Length == 0)
            {
                error = capture == null
                    ? "нечего сохранять"
                    : (capture.Error.Length > 0 ? capture.Error : "пустые данные");
                return null;
            }

            try
            {
                string dir = Paths.UserFakesDir;
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

                string name = FakeGenerator.FileNameFor(capture.Sni, capture.Kind);
                string path = Path.Combine(dir, name);

                if (File.Exists(path))
                {
                    try
                    {
                        if (BytesEqual(File.ReadAllBytes(path), capture.Data)) return path;
                    }
                    catch { }
                }

                AtomicFile.WriteAllBytes(path, capture.Data);
                Log.Info("FAKE", "сохранён " + name + " (" + capture.Data.Length + " Б, " +
                                  (capture.Source ?? "") + ")");
                return path;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Log.Warn("FAKE", "сохранение фейка: " + ex.Message);
                return null;
            }
        }

        private static bool BytesEqual(byte[] a, byte[] b)
        {
            if (a == null || b == null) return false;
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i]) return false;
            }
            return true;
        }
    }
}
