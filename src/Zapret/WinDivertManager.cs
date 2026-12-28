using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using AutoZapret.App;
using AutoZapret.Core;

namespace AutoZapret.Zapret
{
    /// <summary>
    /// Управление драйвером WinDivert как службой Windows.
    ///
    /// Зачем это нужно руками: драйвер создаёт сама `WinDivert.dll` при первом
    /// открытии, и путь к `.sys` намертво остаётся в службе. После обновления
    /// файл занят загруженным драйвером (`Access denied` при замене), а служба
    /// смотрит на старый путь. Пока она жива, новый `.sys` не загрузится,
    /// поэтому единственный честный путь — остановить службу, удалить её и
    /// создать заново из файла рядом с движком.
    ///
    /// Правила те же, что для движка:
    ///   * `sc stop` возвращается раньше выгрузки — ждём `STOPPED` опросом;
    ///   * у kernel-службы нет процесса, поэтому проверять только `sc query`;
    ///   * вывод `sc` локализован — читаем через `chcp 437`.
    /// </summary>
    public static class WinDivertManager
    {
        public const string ServiceName = "WinDivert";

        /// <summary>Состояние службы: not-installed / stopped / running / unknown.</summary>
        public enum ServiceState
        {
            NotInstalled,
            Stopped,
            Running,
            Unknown
        }

        /// <summary>Путь к драйверу, который поставляется вместе с движком.</summary>
        public static string DriverPath()
        {
            return Path.Combine(Paths.EngineBinDir, "WinDivert64.sys");
        }

        /// <summary>
        /// Разобрать вывод `sc query WinDivert`. Отдельная функция, потому что
        /// на русской Windows всё локализовано, а состояние ищется словом
        /// `RUNNING`/`STOPPED` (оно не переводится); коды 1060 — «нет службы».
        /// </summary>
        public static ServiceState ParseState(string output)
        {
            if (string.IsNullOrEmpty(output)) return ServiceState.Unknown;

            if (output.IndexOf("1060", StringComparison.Ordinal) >= 0 ||
                output.IndexOf("not exist", StringComparison.OrdinalIgnoreCase) >= 0 ||
                output.IndexOf("не найдена", StringComparison.OrdinalIgnoreCase) >= 0)
                return ServiceState.NotInstalled;

            if (output.IndexOf("RUNNING", StringComparison.OrdinalIgnoreCase) >= 0)
                return ServiceState.Running;

            if (output.IndexOf("STOPPED", StringComparison.OrdinalIgnoreCase) >= 0)
                return ServiceState.Stopped;

            // START_PENDING/STOP_PENDING и прочее — не готовое состояние.
            return ServiceState.Unknown;
        }

        public static ServiceState Query()
        {
            return ParseState(Run("sc query " + ServiceName));
        }

        /// <summary>
        /// Откуда загружен драйвер. У kernel-службы нет процесса, и без этого
        /// поля нельзя отличить «наш драйвер» от чужой копии программы.
        /// </summary>
        public static string ImagePath()
        {
            string output = Run("sc qc " + ServiceName);

            foreach (string line in output.Split('\n'))
            {
                int index = line.IndexOf("BINARY_PATH_NAME", StringComparison.OrdinalIgnoreCase);

                if (index < 0)
                {
                    // локализованный вывод: ищем по двоеточию после слова
                    if (line.IndexOf("BINARY", StringComparison.OrdinalIgnoreCase) >= 0)
                        index = line.IndexOf(':');
                    else
                        continue;
                }

                int colon = line.IndexOf(':', index);
                if (colon < 0) continue;

                return line.Substring(colon + 1).Trim();
            }

            return "";
        }

        public static Dictionary<string, object> Describe()
        {
            ServiceState state = Query();
            string image = state == ServiceState.NotInstalled ? "" : ImagePath();
            string expected = DriverPath();

            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "state", StateText(state) },
                { "running", state == ServiceState.Running },
                { "installed", state != ServiceState.NotInstalled },
                { "image", image },
                { "expected", expected },
                { "fileExists", File.Exists(expected) },
                { "fromOurCopy", image.Length > 0 &&
                    string.Equals(Path.GetFullPath(image), Path.GetFullPath(expected), StringComparison.OrdinalIgnoreCase) }
            };
        }

        public static string StateText(ServiceState state)
        {
            switch (state)
            {
                case ServiceState.Running: return "running";
                case ServiceState.Stopped: return "stopped";
                case ServiceState.NotInstalled: return "not-installed";
                default: return "unknown";
            }
        }

        /// <summary>
        /// Установить драйвер из файла рядом с движком.
        ///
        /// Сначала снимаем прежнюю службу (иначе `sc create` ответит 1073), затем
        /// создаём заново с ПРАВИЛЬНЫМ путём и запускаем. `start= demand`
        /// повторяет поведение WinDivert: драйвер поднимается по требованию,
        /// а не при загрузке системы.
        /// </summary>
        public static string Install()
        {
            string driver = DriverPath();

            if (!File.Exists(driver))
                return "нет файла драйвера: " + driver + " — сначала установите движок";

            if (!Elevation.IsElevated)
                return "нужны права администратора";

            string output = Run("sc stop " + ServiceName);
            WaitStopped(10000);

            output = Run("sc delete " + ServiceName);
            WaitMissing(10000);

            output = Run("sc create " + ServiceName +
                         " type= kernel start= demand error= normal binPath= \"" + driver + "\"");

            if (!Created(output))
                return "не удалось создать службу: " + FirstLine(output);

            output = Run("sc start " + ServiceName);

            if (!Started(output))
                return "служба создана, но не запустилась: " + FirstLine(output);

            ServiceState state = WaitState(ServiceState.Running, 10000);

            if (state != ServiceState.Running)
                return "служба не перешла в RUNNING: " + StateText(state);

            return null;
        }

        /// <summary>Остановить и удалить службу вместе с загруженным драйвером.</summary>
        public static string Uninstall()
        {
            if (!Elevation.IsElevated)
                return "нужны права администратора";

            string output = Run("sc stop " + ServiceName);

            if (!WaitStopped(10000) && Query() == ServiceState.Running)
                return "драйвер не остановился за 10 с: " + FirstLine(output);

            output = Run("sc delete " + ServiceName);

            if (!WaitMissing(10000))
            {
                ServiceState state = Query();
                if (state != ServiceState.NotInstalled)
                    return "служба не удалилась: " + FirstLine(output) + " (" + StateText(state) + ")";
            }

            return null;
        }

        /// <summary>Переустановка: снять и поставить заново уже из нашего файла.</summary>
        public static string Reinstall()
        {
            string error = Uninstall();
            if (error != null) return error;

            return Install();
        }

        /// <summary>Снять службу и затем положить файл драйвера из нашего каталога.</summary>
        public static string ReplaceDriver(string sourceFile)
        {
            if (!Elevation.IsElevated)
                return "нужны права администратора";

            if (!File.Exists(sourceFile))
                return "нет файла-источника: " + sourceFile;

            string error = Uninstall();
            if (error != null) return error;

            try
            {
                File.Copy(sourceFile, DriverPath(), true);
            }
            catch (Exception ex)
            {
                return "не удалось заменить драйвер: " + ex.Message;
            }

            return Install();
        }

        // ------------------------------------------------------------------ sc

        /// <summary>
        /// CLI: `--windivert status|install|uninstall|reinstall`.
        ///
        /// Операции идут отдельным повышенным процессом (см. AppHost), поэтому
        /// здесь печатаем результат одной строкой и возвращаем код: 0 — успех,
        /// 3 — отказ, 4 — нет прав, 5 — ошибка операции.
        /// </summary>
        public static int RunCli(string[] args)
        {
            string action = "status";

            for (int i = 0; i < args.Length; i++)
            {
                if (!string.Equals(args[i], "--windivert", StringComparison.OrdinalIgnoreCase)) continue;
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) action = args[i + 1].ToLowerInvariant();
                break;
            }

            if (action == "status")
            {
                Dictionary<string, object> info = Describe();
                Console.WriteLine("WinDivert: " + info["state"] +
                                  (Convert.ToString(info["image"]).Length > 0 ? " | " + info["image"] : ""));
                return 0;
            }

            if (!Elevation.IsElevated)
            {
                Console.WriteLine("ОТКАЗ: нужны права администратора");
                return 4;
            }

            string error;

            switch (action)
            {
                case "install": error = Install(); break;
                case "uninstall": error = Uninstall(); break;
                case "reinstall": error = Reinstall(); break;
                default:
                    Console.WriteLine("неизвестное действие: " + action);
                    return 3;
            }

            if (error != null)
            {
                Console.WriteLine("ОШИБКА: " + error);
                return 5;
            }

            Console.WriteLine("WinDivert: " + StateText(Query()));
            return 0;
        }

        private static bool Created(string output)
        {
            if (string.IsNullOrEmpty(output)) return false;

            return output.IndexOf("SUCCESS", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   output.IndexOf("УСПЕХ", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   output.IndexOf("успешно", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   output.IndexOf("1073", StringComparison.Ordinal) < 0 &&
                   output.IndexOf("FAILED", StringComparison.OrdinalIgnoreCase) < 0 &&
                   output.IndexOf("ОШИБКА", StringComparison.OrdinalIgnoreCase) < 0;
        }

        private static bool Started(string output)
        {
            if (string.IsNullOrEmpty(output)) return false;

            // 1056 «служба уже запущена» — не ошибка для нашей задачи.
            if (output.IndexOf("1056", StringComparison.Ordinal) >= 0) return true;

            return Created(output);
        }

        private static bool WaitStopped(int timeoutMs)
        {
            return WaitState(ServiceState.Stopped, timeoutMs) == ServiceState.Stopped;
        }

        private static bool WaitMissing(int timeoutMs)
        {
            Stopwatch watch = Stopwatch.StartNew();

            while (watch.ElapsedMilliseconds < timeoutMs)
            {
                if (Query() == ServiceState.NotInstalled) return true;
                System.Threading.Thread.Sleep(250);
            }

            return Query() == ServiceState.NotInstalled;
        }

        private static ServiceState WaitState(ServiceState wanted, int timeoutMs)
        {
            Stopwatch watch = Stopwatch.StartNew();
            ServiceState state = Query();

            while (watch.ElapsedMilliseconds < timeoutMs)
            {
                state = Query();

                if (state == wanted) return state;

                // служба исчезла — это тоже «остановлена» для нашей задачи
                if (wanted == ServiceState.Stopped && state == ServiceState.NotInstalled)
                    return ServiceState.Stopped;

                System.Threading.Thread.Sleep(250);
            }

            return state;
        }

        private static string FirstLine(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";

            foreach (string line in text.Split('\n'))
                if (line.Trim().Length > 0) return line.Trim();

            return "";
        }

        /// <summary>
        /// Запуск консольной команды с CP437. Русская Windows иначе отдаёт
        /// локализованный текст в OEM-кодировке, и разбор ломается на кириллице.
        /// </summary>
        private static string Run(string command)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c chcp 437 >nul & " + command,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };

                using (Process process = Process.Start(psi))
                {
                    if (process == null) return "";

                    string output = process.StandardOutput.ReadToEnd();
                    string error = process.StandardError.ReadToEnd();

                    if (!process.WaitForExit(15000))
                    {
                        try { process.Kill(); } catch { }
                        return output + error;
                    }

                    return output + error;
                }
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }
    }
}
