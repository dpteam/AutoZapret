using System;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;

namespace AutoZapret.Android.Engine
{
    /// <summary>
    /// Выводит из-под VPN сокеты ДОЧЕРНЕГО процесса (ciadpi).
    ///
    /// ЗАЧЕМ ЭТО ВООБЩЕ НУЖНО.
    /// Мы исключаем свой пакет из VPN (`addDisallowedApplication`), чтобы не
    /// было петли «tun → hev → наш прокси → снова tun». Но исключённое
    /// приложение остаётся БЕЗ маршрута по умолчанию: в таблице `main` только
    /// локальная подсеть, а `default` живёт в таблице физической сети, куда
    /// ведёт fwmark от `VpnService.protect()`.
    ///
    /// Свои сокеты мы защищаем сами (`Socks5Proxy.ProtectSocket`). А ciadpi —
    /// ОТДЕЛЬНЫЙ ПРОЦЕСС: позвать `protect()` из него нельзя, у него нет
    /// объекта VpnService. Поэтому его исходящие соединения в VPN-режиме
    /// получают `connect: Connection timed out`, и обход не работает ровно
    /// там, где нужен.
    ///
    /// Замерено 05.12.2026 (Nothing A015, Android 16): через SOCKS5 без VPN
    /// те же адреса отвечают 405 (работают), а с включённым VPN в журнале
    /// `byedpi: connect: Connection timed out (addr=172.217.116.4)`.
    ///
    /// КАК ЭТО РАБОТАЕТ (протокол взят из byedpi, extend.c:840-889).
    /// ciadpi при `--protect-path` на каждый новый сокет:
    ///   1. открывает unix-сокет по этому пути,
    ///   2. шлёт 1 байт '1' + SCM_RIGHTS с дескриптором сокета,
    ///   3. ждёт 1 байт ответа.
    /// Мы принимаем дескриптор, зовём `VpnService.protect(fd)` и отвечаем.
    ///
    /// ПОЧЕМУ P/Invoke, А НЕ ОБЫЧНЫЙ SOCKET. Дескриптор приходит во
    /// вспомогательных данных (`cmsg`), а у `System.Net.Sockets.Socket` нет
    /// способа их прочитать — `ReceiveMessageFrom` отдаёт только адрес и
    /// данные. Нужен `recvmsg` из libc.
    /// </summary>
    internal sealed class ProtectServer : IDisposable
    {
        private const int SolSocket = 1;
        private const int ScmRights = 1;

        /// <summary>
        /// Смещение данных внутри управляющего буфера.
        ///
        /// CMSG_ALIGN(sizeof(struct cmsghdr)): на 64-битной платформе
        /// cmsghdr занимает 16 байт, на 32-битной — 12. Размер указателя и
        /// `size_t` тоже разный, поэтому смещения в `msghdr` считаются
        /// отдельно (см. `Serve`).
        ///
        /// ЗАЧЕМ ЭТО УЧТЕНО. Мы собираем APK и для `armeabi-v7a`, то есть
        /// 32-битный процесс — не редкость. С зашитой 64-битной раскладкой
        /// `recvmsg` получил бы битый `msghdr`, дескриптор не принялся бы,
        /// `protect` не вызвался бы, и на 32-битном телефоне VPN включался бы
        /// «успешно», но не грузил ничего.
        /// </summary>
        private static readonly bool Is64 = IntPtr.Size == 8;

        private static int CmsgDataOffset { get { return Is64 ? 16 : 12; } }

        [DllImport("libc", EntryPoint = "recvmsg", SetLastError = true)]
        private static extern int RecvMsg(int sockfd, IntPtr msg, int flags);

        [DllImport("libc", EntryPoint = "close", SetLastError = true)]
        private static extern int CloseFd(int fd);

        private Socket _listener;
        private Thread _thread;
        private volatile bool _running;

        /// <summary>Путь unix-сокета — его же передаём движку в `--protect-path`.</summary>
        public string Path { get; private set; }

        /// <summary>Сколько дескрипторов удалось вывести из-под VPN.</summary>
        public int Protected { get { return _protected; } }

        /// <summary>Сколько не удалось (protect вернул false или ошибка приёма).</summary>
        public int Failed { get { return _failed; } }

        private int _protected;
        private int _failed;

        private Action<string> _log;

        /// <summary>
        /// Поднять сервер. Возвращает false, если слушать не удалось — тогда
        /// движок запускать без `--protect-path` нельзя, и вызывающий обязан
        /// отказаться от запуска, а не «попробовать и посмотреть».
        /// </summary>
        public bool Start(string directory, Action<string> log)
        {
            Stop();

            _log = log;

            try
            {
                // Путь УНИКАЛЕН на каждый экземпляр сервера.
                //
                // Раньше здесь стоял фиксированный `pp.sock`, и это ломало
                // рабочий движок при подборе техник: `NetworkTuner` при
                // включённом VPN поднимает СВОЙ `CiadpiEngine`, тот создаёт
                // свой `ProtectServer`, `Start` удаляет файл и биндится на
                // тот же путь — путь рабочего движка исчезает. После этого
                // его новые сокеты не protect'ятся, `socket_mod` даёт -1, и
                // движок отвергает ВСЕ соединения. Снаружи: «нажал Подобрать —
                // обход перестал работать».
                //
                // Короткий суффикс: лимит длины unix-сокета около 108 байт, а
                // CacheDir на Android уже занимает ~45.
                int id = Interlocked.Increment(ref _counter);

                Path = System.IO.Path.Combine(directory, "pp" + id + ".sock");

                // Старый файл мог остаться после падения: bind на него не
                // пройдёт с EADDRINUSE.
                try { if (File.Exists(Path)) File.Delete(Path); } catch { }

                _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                _listener.Bind(new UnixDomainSocketEndPoint(Path));
                _listener.Listen(64);

                _running = true;

                _thread = new Thread(AcceptLoop)
                {
                    IsBackground = true,
                    Name = "protect-fd"
                };

                _thread.Start();

                return true;
            }
            catch (Exception ex)
            {
                Note("protect-path: слушать не удалось — " + ex.GetType().Name + ": " + ex.Message);

                Stop();

                return false;
            }
        }

        public void Stop()
        {
            _running = false;

            try { if (_listener != null) _listener.Close(); } catch { }
            _listener = null;

            try { if (_thread != null) _thread.Join(500); } catch { }
            _thread = null;

            try { if (Path != null && File.Exists(Path)) File.Delete(Path); } catch { }
        }

        public void Dispose()
        {
            Stop();
        }

        private void AcceptLoop()
        {
            while (_running)
            {
                Socket client;

                try
                {
                    client = _listener.Accept();
                }
                catch (ObjectDisposedException)
                {
                    // Stop() закрыл слушатель — штатный выход.
                    return;
                }
                catch (Exception ex)
                {
                    // НЕ выходим навсегда.
                    //
                    // Раньше здесь стоял голый `catch { return; }`, и любая
                    // разовая ошибка (EMFILE, ECONNABORTED) навсегда
                    // выключала protect-сервер, оставляя `_running = true`.
                    // После этого НИ ОДИН новый сокет движка не выводился
                    // из-под VPN, и все его соединения таймаутили — снаружи
                    // «обход включён, а сайты не грузятся».
                    if (!_running) return;

                    if (Interlocked.Increment(ref _acceptErrors) <= 3)
                        Note("protect-path: ошибка приёма — " + ex.GetType().Name + ": " + ex.Message);

                    // Пауза, чтобы не крутить цикл на 100% CPU при устойчивой
                    // ошибке (например, исчерпаны дескрипторы).
                    Thread.Sleep(50);

                    continue;
                }

                try
                {
                    Serve(client);
                }
                catch (Exception ex)
                {
                    Note("protect-path: " + ex.GetType().Name + ": " + ex.Message);
                }
                finally
                {
                    try { client.Close(); } catch { }
                }
            }
        }

        /// <summary>Принять дескриптор, вывести его из-под VPN, ответить байтом.</summary>
        private void Serve(Socket client)
        {
            int fd = (int)client.Handle;

            // Единственный читатель. Poll ограничивает ожидание без ручной
            // сборки struct timeval, размер которой зависит от ABI.
            if (!client.Poll(500000, SelectMode.SelectRead))
            {
                Interlocked.Increment(ref _failed);
                return;
            }

            IntPtr data = IntPtr.Zero;
            IntPtr iov = IntPtr.Zero;
            IntPtr control = IntPtr.Zero;
            IntPtr msg = IntPtr.Zero;

            try
            {
                data = Marshal.AllocHGlobal(8);
                iov = Marshal.AllocHGlobal(16);
                // Место ровно для одного fd. Ядро закроет лишние при усечении.
                int controlSize = CmsgDataOffset + sizeof(int);
                control = Marshal.AllocHGlobal(controlSize);
                msg = Marshal.AllocHGlobal(56);

                // Управляющий буфер обязан быть нулевым: по cmsg_len мы
                // отличаем «дескриптор пришёл» от «ничего не пришло».
                for (int i = 0; i < controlSize; i++) Marshal.WriteByte(control, i, 0);

                // struct iovec { void *base; size_t len; }
                Marshal.WriteIntPtr(iov, 0, data);
                Marshal.WriteIntPtr(iov, IntPtr.Size, (IntPtr)1);

                // struct msghdr. Раскладка РАЗНАЯ на 64- и 32-битной платформе:
                //
                //   64-бит: name@0, namelen@8,  iov@16, iovlen@24,
                //           control@32, controllen@40, flags@48   (56 байт)
                //   32-бит: name@0, namelen@4,  iov@8,  iovlen@12,
                //           control@16, controllen@20, flags@24   (28 байт)
                //
                // С зашитой 64-битной раскладкой на armeabi-v7a дескриптор не
                // принимается вовсе, и protect молча не работает.
                if (Is64)
                {
                    Marshal.WriteIntPtr(msg, 0, IntPtr.Zero);   // msg_name
                    Marshal.WriteInt32(msg, 8, 0);              // msg_namelen
                    Marshal.WriteIntPtr(msg, 16, iov);          // msg_iov
                    Marshal.WriteInt64(msg, 24, 1);             // msg_iovlen
                    Marshal.WriteIntPtr(msg, 32, control);      // msg_control
                    Marshal.WriteInt64(msg, 40, controlSize);   // msg_controllen
                    Marshal.WriteInt32(msg, 48, 0);             // msg_flags
                }
                else
                {
                    Marshal.WriteIntPtr(msg, 0, IntPtr.Zero);   // msg_name
                    Marshal.WriteInt32(msg, 4, 0);              // msg_namelen
                    Marshal.WriteIntPtr(msg, 8, iov);           // msg_iov
                    Marshal.WriteInt32(msg, 12, 1);             // msg_iovlen
                    Marshal.WriteIntPtr(msg, 16, control);      // msg_control
                    Marshal.WriteInt32(msg, 20, controlSize);   // msg_controllen
                    Marshal.WriteInt32(msg, 24, 0);             // msg_flags
                }

                int n = RecvMsg(fd, msg, 0);

                if (n <= 0)
                {
                    Interlocked.Increment(ref _failed);
                    return;
                }

                // cmsg_len — size_t, то есть на 32-битной платформе 4 байта.
                long cmsgLen = Is64
                    ? Marshal.ReadInt64(control, 0)
                    : Marshal.ReadInt32(control, 0);

                if (cmsgLen < CmsgDataOffset + 4)
                {
                    Interlocked.Increment(ref _failed);
                    Note("protect-path: ответ без дескриптора");
                    return;
                }

                // После size_t идут два int. На ARMv7 это смещения 4 и 8;
                // по смещению 12 уже лежит сам переданный дескриптор.
                int level = Marshal.ReadInt32(control, IntPtr.Size);
                int type = Marshal.ReadInt32(control, IntPtr.Size + sizeof(int));

                if (level != SolSocket || type != ScmRights)
                {
                    Interlocked.Increment(ref _failed);
                    Note("protect-path: неожиданный cmsg (level=" + level + ", type=" + type + ")");
                    return;
                }

                int received = Marshal.ReadInt32(control, CmsgDataOffset);

                bool ok = false;
                try
                {
                    if (Interlocked.Increment(ref _seen) <= 3)
                        Note("protect-path: дескриптор получен (fd=" + received + ")");
                    ok = Socks5Proxy.ProtectFd?.Invoke(received) == true;
                }
                catch (Exception ex) { Note("protect-path: " + ex.GetType().Name); }
                finally
                {
                    // SCM_RIGHTS передаёт копию. Оригинал остаётся у движка.
                    CloseFd(received);
                }

                if (ok && Interlocked.Increment(ref _protected) <= 3)
                    Note("protect-path: сокет выведен из-под VPN");

                if (!ok)
                {
                    Interlocked.Increment(ref _failed);

                    if (Interlocked.CompareExchange(ref _protectWarned, 1, 0) == 0)
                        Note("protect-path: VpnService.protect() отказал, соединение отменено");
                }

                // extend.c проверяет только число принятых байт. Даже нулевой
                // байт означает успех. При отказе AcceptLoop закроет соединение.
                if (ok) client.Send(new byte[] { 1 });
            }
            finally
            {
                if (msg != IntPtr.Zero) Marshal.FreeHGlobal(msg);
                if (control != IntPtr.Zero) Marshal.FreeHGlobal(control);
                if (iov != IntPtr.Zero) Marshal.FreeHGlobal(iov);
                if (data != IntPtr.Zero) Marshal.FreeHGlobal(data);
            }
        }

        private int _protectWarned;

        /// <summary>Сколько раз приём упал (для журнала).</summary>
        private int _acceptErrors;

        /// <summary>Счётчик экземпляров: путь unix-сокета обязан быть уникальным.</summary>
        private static int _counter;

        /// <summary>Сколько дескрипторов вообще пришло (для диагностики).</summary>
        private int _seen;

        private void Note(string message)
        {
            Action<string> log = _log;

            if (log == null) return;

            try { log(message); } catch { }
        }
    }
}
