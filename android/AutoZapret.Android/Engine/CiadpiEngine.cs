using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using Android.Content;

namespace AutoZapret.Android.Engine
{
    /// <summary>
    /// Движок обхода на основе byedpi (ciadpi).
    ///
    /// Почему не свой C#-фейк. Он был написан и проверен, но на живой сети
    /// (МТС, Android 16) вёл себя нестабильно: соединение доходило до TLS и
    /// рвалось, а иногда не устанавливалось вовсе. Тот же телефон, та же сеть,
    /// тот же TTL 8 — ciadpi отвечает 200 за 0,5 с. Разница в том, что ciadpi
    /// собран из исходников, отлаженных на тысячах сетей, а наш фейк — первая
    /// версия.
    ///
    /// Лицензия: byedpi — MIT (github.com/hufrea/byedpi), копирование кода
    /// разрешено, но мы его не копируем: используем как отдельный процесс.
    /// Это важно и по другой причине: падение движка не уронит приложение.
    ///
    /// Схема:
    ///   hev → наш SOCKS5 (резолв через DoH, перехват DNS)
    ///       → ciadpi (desync) → интернет
    ///
    /// Наш прокси остаётся спереди, потому что только он умеет честный DNS:
    /// оператор подменяет ответы, и без DoH мы уходим в чёрную дыру 198.18.x.
    /// </summary>
    public sealed class CiadpiEngine
    {
        private Java.Lang.Process _process;
        private int _port;

        /// <summary>
        /// Сервер, выводящий сокеты движка из-под VPN (`--protect-path`).
        ///
        /// Живёт ровно столько, сколько процесс движка: после Stop() сокет
        /// удаляется, иначе следующий запуск получил бы EADDRINUSE.
        /// </summary>
        private ProtectServer _protect;

        /// <summary>
        /// Убивать ли «свои» процессы `libciadpi.so` по /proc при остановке.
        ///
        /// Для рабочего движка — да (это лечение «остался жить после Stop»).
        /// Для временного экземпляра в подборе техник — НЕТ: у работающего
        /// приложения такой процесс уже есть, и это ЕГО обход. Проба, которая
        /// гасит рабочий обход, выглядит снаружи как «подбор сломал интернет».
        /// </summary>
        private readonly bool _killStale = true;

        public CiadpiEngine()
        {
        }

        /// <summary>Временный экземпляр для пробы: не трогает процессы, которых не запускал.</summary>
        internal CiadpiEngine(bool killStale)
        {
            _killStale = killStale;
        }

        public bool IsRunning
        {
            get
            {
                Java.Lang.Process process = _process;

                return process != null && IsAlive(process);
            }
        }

        /// <summary>Порт, на котором слушает ciadpi (127.0.0.1).</summary>
        public int Port { get { return _port; } }

        /// <summary>Запустить из nativeLibraryDir. Успех — процесс жив и слушает порт.</summary>
        public string Start(Context context, int port, string extraArgs, Action<string> log,
                            CancellationToken token = default)
        {
            // Всегда останавливаем предыдущий экземпляр: второй процесс на том
            // же порту падает с "accept: Invalid argument", и снаружи это
            // выглядит как «движок не работает».
            Stop();

            if (IsRunning) return "Предыдущий процесс ByeDPI ещё не завершился.";
            if (token.IsCancellationRequested) return "Запуск ByeDPI отменён.";

            try
            {
                string error = CheckExecutable(context, out string path, out _);
                if (error != null) return error;

                // Не принять чужой слушатель на 1081 за только что запущенный
                // экземпляр. ОС выберет запасной порт при конфликте.
                try
                {
                    using var check = new TcpListener(IPAddress.Loopback, port);
                    check.Start();
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
                {
                    using var fallback = new TcpListener(IPAddress.Loopback, 0);
                    fallback.Start();
                    port = ((IPEndPoint)fallback.LocalEndpoint).Port;
                }

                // Аргументы — только латиница: cmd-строка процесса не должна
                // зависеть от локали. Техника задаётся флагами byedpi.
                // (Строка ниже — для журнала: ProcessBuilder собирает массив сам.)

                // ---- protect-path: вывести сокеты движка из-под VPN
                //
                // ЗАЧЕМ. Мы исключаем свой пакет из VPN, иначе получается
                // петля «tun → hev → наш прокси → снова tun». Но исключённое
                // приложение остаётся БЕЗ маршрута по умолчанию: `default`
                // живёт в таблице физической сети, куда ведёт fwmark от
                // `VpnService.protect()`. Свои сокеты мы защищаем сами, а
                // ciadpi — отдельный процесс, и позвать protect() из него
                // нельзя.
                //
                // Замерено 05.12.2026 (Nothing A015, Android 16): через SOCKS5
                // без VPN те же адреса отвечают 405 (работают), а с включённым
                // VPN в журнале `byedpi: connect: Connection timed out`.
                // Снаружи это «обход включён, а YouTube не грузится».
                //
                // Флаг передаём ТОЛЬКО когда protect вообще доступен (то есть
                // в VPN-режиме). В режиме «только прокси» VPN нет, маршрут
                // обычный, и лишний сокет-сервер ни к чему.
                string protectPath = null;

                if (Socks5Proxy.ProtectFd != null)
                {
                    _protect = new ProtectServer();

                    if (!_protect.Start(context.CacheDir.AbsolutePath, log))
                    {
                        // Не «попробовать и посмотреть»: без protect движок в
                        // VPN-режиме гарантированно не сможет выйти наружу, и
                        // человек получит «не работает» без причины.
                        _protect.Dispose();
                        _protect = null;

                        return "не удалось поднять protect-path для движка";
                    }

                    protectPath = _protect.Path;
                }

                Java.Lang.ProcessBuilder builder = new Java.Lang.ProcessBuilder(
                    new[] { path, "-p", port.ToString(), "-i", "127.0.0.1", "-x", "0" });

                if (protectPath != null)
                {
                    builder.Command().Add("--protect-path");
                    builder.Command().Add(protectPath);
                }

                // Разбиваем extraArgs по пробелам: ProcessBuilder ждёт массив,
                // а не строку.
                if (!string.IsNullOrEmpty(extraArgs))
                {
                    foreach (string part in extraArgs.Split(' '))
                    {
                        if (part.Trim().Length > 0) builder.Command().Add(part.Trim());
                    }
                }

                builder.RedirectErrorStream(true);

                _process = builder.Start();
                _port = port;

                // Читаем stdout в фоне, чтобы процесс не встал на заполненном
                // буфере. Логи движка полезны при разборе.
                StartReader(log);

                error = WaitListening(token);
                if (error != null)
                {
                    Stop();
                    return error;
                }

                log?.Invoke("движок ByeDPI запущен на 127.0.0.1:" + port + " " + extraArgs +
                            (protectPath != null ? " · сокеты выводятся из-под VPN" : ""));

                return null;
            }
            catch (Exception ex)
            {
                // Protect-сервер уже поднят, а процесс не запустился: гасим
                // его, иначе до следующего Stop() висит поток и слушающий
                // unix-сокет, а при повторных неудачах они накапливаются.
                Stop();
                return "Не удалось запустить ByeDPI (" + ex.GetType().Name + "). Проверьте сборку APK.";
            }
        }

        private string WaitListening(CancellationToken token)
        {
            long deadline = Environment.TickCount64 + 1500;
            while (Environment.TickCount64 < deadline && !token.IsCancellationRequested)
            {
                if (!IsRunning) break;
                try
                {
                    using var client = new TcpClient(AddressFamily.InterNetwork);
                    if (client.ConnectAsync(IPAddress.Loopback, _port).Wait(100, token) && IsRunning)
                        return null;
                }
                catch (AggregateException) { /* порт ещё не открыт */ }
                catch (OperationCanceledException) { break; }
                if (token.WaitHandle.WaitOne(50)) break;
            }
            if (token.IsCancellationRequested) return "Запуск ByeDPI отменён.";
            if (!IsRunning)
            {
                int code = _process.ExitValue();
                return "ByeDPI завершился при запуске (код " + code + "). " +
                       (code == 139 ? "Проверьте сборку APK для этого устройства." : "Проверьте журнал запуска.");
            }
            return "ByeDPI не открыл локальный порт " + _port + " за 1,5 с.";
        }

        private void StartReader(Action<string> log)
        {
            Java.Lang.Process process = _process;

            if (process == null) return;

            Thread thread = new Thread(delegate ()
            {
                try
                {
                    using (Stream stream = process.InputStream)
                    using (StreamReader reader = new StreamReader(stream))
                    {
                        string line;

                        while ((line = reader.ReadLine()) != null) log?.Invoke("ByeDPI: " + line);
                    }
                }
                catch
                {
                }
            })
            {
                IsBackground = true,
                Name = "ciadpi-log"
            };

            thread.Start();
        }

        /// <summary>
        /// Остановить движок. Гарантированно: SIGTERM, ожидание, SIGKILL.
        ///
        /// ПОЧЕМУ НЕ ОДИН Destroy()
        ///   `Process.Destroy()` — это SIGTERM, и он НЕ гарантирует завершения.
        ///   Проверено на телефоне: после «выключить обход» процесс
        ///   `libciadpi.so` оставался жив (`ps -A`), держал порт и продолжал
        ///   перехватывать трафик, а кнопка показывала «выключено». Снаружи это
        ///   «обход не выключается».
        ///
        ///   Хуже: прежняя версия обнуляла `_process` ДО подтверждения смерти.
        ///   Если SIGTERM не сработал, дескриптор терялся, и убить процесс
        ///   больше было нечем — только перезапуском приложения.
        ///
        /// ПОРЯДОК
        ///   1. SIGTERM (Destroy) — движок успевает закрыть сокеты;
        ///   2. ждём до 1.5 с;
        ///   3. если жив — SIGKILL (DestroyForcibly) и ждём ещё;
        ///   4. дескриптор обнуляем ТОЛЬКО когда процесс действительно мёртв.
        /// </summary>
        public void Stop()
        {
            Java.Lang.Process process = _process;

            if (process == null)
            {
                // Процесса в поле нет, но он мог остаться от прошлой версии,
                // аварии или второго экземпляра сервиса. Ищем своих по /proc.
                if (_killStale) KillStale();

                StopProtect();

                return;
            }

            try { process.Destroy(); } catch { }

            if (!WaitExit(process, 1500))
            {
                try { process.DestroyForcibly(); } catch { }
                WaitExit(process, 1500);
            }

            if (IsAlive(process))
            {
                // Не смогли даже SIGKILL — оставляем дескриптор, чтобы
                // следующий Stop() попробовал снова, а не потерял процесс.
                return;
            }

            _process = null;

            // protect-сервер держим только пока живёт движок: после его
            // смерти принимать дескрипторы не от кого, а файл сокета
            // помешал бы следующему запуску.
            StopProtect();
        }

        /// <summary>Погасить protect-сервер (если он был).</summary>
        private void StopProtect()
        {
            ProtectServer server = _protect;

            _protect = null;

            if (server == null) return;

            try { server.Dispose(); } catch { }
        }

        /// <summary>Подождать завершения процесса. true — процесс мёртв.</summary>
        private static bool WaitExit(Java.Lang.Process process, int timeoutMs)
        {
            try
            {
                for (int i = 0; i < timeoutMs / 50; i++)
                {
                    if (!IsAlive(process)) return true;

                    Thread.Sleep(50);
                }
            }
            catch
            {
            }

            return !IsAlive(process);
        }

        /// <summary>
        /// Добить свои процессы `libciadpi.so`, оставшиеся без дескриптора.
        ///
        /// Свои — значит запущенные нашим процессом из нашего каталога библиотек:
        /// `cmdline` содержит полный путь `.../lib/libciadpi.so`, а `ppid`
        /// совпадает с нашим PID. Чужой движок (другое приложение) не трогаем:
        /// это не наша зона и убийство чужого процесса — не наше дело.
        ///
        /// Возвращает число убитых.
        /// </summary>
        public static int KillStale()
        {
            int killed = 0;

            try
            {
                int self = global::Android.OS.Process.MyPid();

                foreach (string dir in Directory.GetDirectories("/proc"))
                {
                    string name = Path.GetFileName(dir);

                    int pid;
                    if (!int.TryParse(name, out pid)) continue;
                    if (pid == self) continue;

                    string cmdline = ReadText(Path.Combine(dir, "cmdline"));

                    if (cmdline.IndexOf("libciadpi.so", StringComparison.Ordinal) < 0) continue;

                    if (ParentPid(Path.Combine(dir, "stat")) != self) continue;

                    try
                    {
                        // Signal.Kill — это SIGKILL (9). Число не принимается:
                        // в .NET for Android второй аргумент — перечисление.
                        global::Android.OS.Process.SendSignal(pid, global::Android.OS.Signal.Kill);
                        killed++;
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }

            return killed;
        }

        /// <summary>
        /// PID родителя из /proc/&lt;pid&gt;/stat.
        ///
        /// Формат: `pid (comm) state ppid ...`, где `comm` может содержать
        /// пробелы и скобки, поэтому разбираем по ПОСЛЕДНЕЙ скобке, а не
        /// регуляркой по всему файлу.
        /// </summary>
        private static int ParentPid(string statPath)
        {
            try
            {
                string stat = ReadText(statPath);

                int close = stat.LastIndexOf(')');
                if (close < 0) return -1;

                string rest = stat.Substring(close + 1).Trim();
                string[] parts = rest.Split(' ');

                // parts[0] — состояние, parts[1] — ppid
                if (parts.Length < 2) return -1;

                int ppid;
                return int.TryParse(parts[1], out ppid) ? ppid : -1;
            }
            catch
            {
                return -1;
            }
        }

        private static string ReadText(string path)
        {
            try
            {
                using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (StreamReader reader = new StreamReader(stream))
                {
                    return reader.ReadToEnd();
                }
            }
            catch
            {
                return "";
            }
        }

        private static bool IsAlive(Java.Lang.Process process)
        {
            return process.IsAlive;
        }

        /// <summary>
        /// Путь к бинарнику движка.
        ///
        /// Только из каталога нативных библиотек: с Android 10 приложению
        /// запрещено запускать файлы из своего каталога данных (W^X), попытка
        /// даёт "error=13, Permission denied". Каталог lib — read-only и
        /// исполняемый, поэтому движок лежит там как libciadpi.so.
        /// </summary>
        internal static string CheckExecutable(Context context, out string path, out string arch)
        {
            path = null;
            arch = RuntimeInformation.ProcessArchitecture.ToString();
            try
            {
                string dir = context.ApplicationInfo.NativeLibraryDir;
                if (!string.IsNullOrEmpty(dir)) path = Path.Combine(dir, "libciadpi.so");
                if (!File.Exists(path)) return "В APK отсутствует ByeDPI для " + arch + ". Установите полную сборку.";
                using var reader = new BinaryReader(File.OpenRead(path));
                return ValidateExecutable(reader, RuntimeInformation.ProcessArchitecture);
            }
            catch (Exception ex)
            {
                return "Не удалось прочитать ByeDPI (" + ex.GetType().Name + "). Проверьте APK.";
            }
        }

        // Android извлекает файл с именем .so, но ProcessBuilder нужен ELF PIE.
        // Обычная библиотека тоже ET_DYN; у неё нет точки входа или PT_INTERP.
        internal static string ValidateExecutable(BinaryReader reader, Architecture arch)
        {
            const string invalid = "ByeDPI в этом APK собран неправильно. Установите исправленную сборку AutoZapret.";
            bool wide = arch == Architecture.Arm64 || arch == Architecture.X64;
            int machine = arch switch { Architecture.Arm => 40, Architecture.Arm64 => 183, Architecture.X64 => 62, _ => -1 };
            var stream = reader.BaseStream;
            if (stream.Length < (wide ? 64 : 52) || reader.ReadUInt32() != 0x464c457f ||
                reader.ReadByte() != (wide ? 2 : 1) || reader.ReadByte() != 1) return invalid;
            stream.Position = 16;
            if (reader.ReadUInt16() != 3 || reader.ReadUInt16() != machine) return invalid;
            stream.Position = 24;
            ulong entry = wide ? reader.ReadUInt64() : reader.ReadUInt32();
            ulong offset = wide ? reader.ReadUInt64() : reader.ReadUInt32();
            stream.Position = wide ? 54 : 42;
            int stride = reader.ReadUInt16(), count = reader.ReadUInt16();
            if (entry == 0 || stride != (wide ? 56 : 32) || count > 256 ||
                offset < (wide ? 64UL : 52UL) || offset > (ulong)stream.Length ||
                stream.Length - (long)offset < stride * count) return invalid;
            for (int i = 0; i < count; i++)
            {
                stream.Position = (long)offset + i * stride;
                if (reader.ReadUInt32() == 3) return null; // PT_INTERP
            }
            return invalid;
        }
    }
}
