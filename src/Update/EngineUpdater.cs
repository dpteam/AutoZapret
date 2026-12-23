using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using AutoZapret.Core;
using AutoZapret.Zapret;

namespace AutoZapret.Update
{
    public sealed class UpdateCheck
    {
        public bool Ok;
        public string CurrentVersion = "";
        public string LatestVersion = "";
        public string Message = "";
        public string Url = "";

        /// <summary>Предлагается тестовая сборка, а не стабильный релиз.</summary>
        public bool Prerelease;

        /// <summary>По какому каналу получен результат. Кэш от другого канала непригоден.</summary>
        public string Channel = "stable";

        public bool HasUpdate
        {
            get
            {
                if (string.IsNullOrEmpty(LatestVersion) || string.IsNullOrEmpty(CurrentVersion)) return false;

                return CompareReleases(LatestVersion, CurrentVersion) > 0;
            }
        }

        /// <summary>Метаданные сборки после плюса не влияют на порядок релизов.</summary>
        public static bool IsPrerelease(string version)
        {
            if (string.IsNullOrEmpty(version)) return false;
            return version.Split('+')[0].IndexOf('-') > 0;
        }

        internal static int CompareReleases(string a, string b)
        {
            int numeric = CompareVersions(a, b);
            if (numeric != 0) return numeric;
            static (int, int) Rank(string version)
            {
                if (!IsPrerelease(version)) return (4, 0);
                Match m = Regex.Match(version, @"-(alpha|beta|pre|rc)\.?([0-9]*)", RegexOptions.IgnoreCase);
                int rank = Array.IndexOf(new[] { "alpha", "beta", "pre", "rc" }, m.Groups[1].Value.ToLowerInvariant());
                int.TryParse(m.Groups[2].Value, out int number);
                return (rank, number);
            }
            return Rank(a).CompareTo(Rank(b));
        }

        /// <summary>Сравнение версий вида «1.10.4» / «1.9» / «v1.2.3».</summary>
        public static int CompareVersions(string a, string b)
        {
            int[] pa = ParseParts(a);
            int[] pb = ParseParts(b);

            int len = Math.Max(pa.Length, pb.Length);
            for (int i = 0; i < len; i++)
            {
                int va = i < pa.Length ? pa[i] : 0;
                int vb = i < pb.Length ? pb[i] : 0;
                if (va != vb) return va > vb ? 1 : -1;
            }
            return 0;
        }

        private static int[] ParseParts(string version)
        {
            if (string.IsNullOrEmpty(version)) return new int[0];

            string v = version.Trim().TrimStart('v', 'V');

            // отрезаем суффикс после дефиса/плюса: 1.2.3-beta -> 1.2.3
            int cut = v.IndexOfAny(new[] { '-', '+' });
            if (cut > 0) v = v.Substring(0, cut);

            string[] chunks = v.Split('.');
            List<int> parts = new List<int>(chunks.Length);

            foreach (string chunk in chunks)
            {
                // «10b» -> 10
                int end = 0;
                while (end < chunk.Length && char.IsDigit(chunk[end])) end++;

                int value;
                if (end > 0 && int.TryParse(chunk.Substring(0, end), NumberStyles.Integer,
                                            CultureInfo.InvariantCulture, out value))
                    parts.Add(value);
                else
                    parts.Add(0);
            }

            return parts.ToArray();
        }
    }

    /// <summary>
    /// Обновление движка zapret (winws + списки + фейки).
    ///
    /// Порядок важен и выстрадан (см. AGENTS.md):
    ///   1) получить тег Flowseal и проверить комплект v2;
    ///   2) остановить обход и дождаться завершения winws;
    ///   3) сохранить резервную копию;
    ///   4) применить, НЕ перезаписывая пользовательские списки;
    ///   5) при любой ошибке — откатить.
    ///
    /// Источник — git clone, а не zip: антивирус рвёт скачивание архива целиком,
    /// потому что внутри WinDivert64.sys.
    /// </summary>
    public sealed class EngineUpdater
    {
        // Меняется вместе с fetch-engine.ps1, EngineInstaller и каталогом стратегий.
        internal const string FlowsealTag = "2.0.0";
        private const string FlowsealCommit = "7c8937de28e0cf6534e565f2ee3820450018e7f0";
        public const string VersionUrl = "https://github.com/Flowseal/zapret-discord-youtube/releases/tag/" + FlowsealTag;

        /// <summary>
        /// Апстрим движка: bol-van/zapret.
        ///
        /// Зачем проверять отдельно: наш движок приходит пересобранным из
        /// Flowseal, а тот берёт исходники bol-van. Нумерация у них разная, и
        /// «у bol-van вышло новее» НЕ значит «надо обновляться»: Flowseal
        /// пересобирает с патчами, и его версия может опережать тег bol-van.
        /// Поэтому это сведение, а не предложение обновиться — иначе человек
        /// гонится за тегом и теряет рабочий движок.
        /// </summary>
        public const string UpstreamAtom = "https://github.com/bol-van/zapret/releases.atom";

        private readonly string _engineDir;
        private readonly string _backupDir;

        private static int _installing;

        public EngineUpdater() : this(Paths.EngineDir, Path.Combine(Paths.DataDir, "engine-backup")) { }

        internal EngineUpdater(string engineDir, string backupDir)
        {
            _engineDir = engineDir;
            _backupDir = backupDir;
        }

        public event Action<string> Progress;

        /// <summary>Сравнивает локальный комплект с поддерживаемым тегом Flowseal.</summary>
        public UpdateCheck Check()
        {
            UpdateCheck check = new UpdateCheck();

            string current = ReadLocalVersion();
            check.CurrentVersion = current;

            string latest = FlowsealTag;
            string display = current == "0.0.0" ? "неизвестна" : current;
            check.Ok = true;
            check.LatestVersion = latest;
            check.Url = VersionUrl;

            // Апстрим bol-van — отдельной строкой. Нумерация другая, поэтому
            // это сведение, а не повод обновляться (см. комментарий у
            // UpstreamAtom).
            string upstream = UpstreamVersion();

            string message = check.HasUpdate
                ? "доступна версия Flowseal " + latest + " (сейчас " + display + ")"
                : "установлена версия " + current + ", поддерживаемая версия Flowseal: " + latest;

            if (upstream.Length > 0) message += " · апстрим zapret: " + upstream;

            check.Message = message;

            Log.Info("UPD", "движок: " + check.Message);
            return check;
        }

        /// <summary>
        /// Последний тег bol-van/zapret. Пусто — не узнали (нет сети).
        ///
        /// Через atom-фид, а не API: у API лимит 60 запросов в час на адрес, и
        /// при частых проверках он кончается молча, показывая «не удалось».
        /// </summary>
        public static string UpstreamVersion()
        {
            try
            {
                // Через PinnedHttp, а не HttpClient: на линии с подменой DNS
                // имя может разрешиться в чужой адрес, и тогда «апстрим не
                // узнали» — это не отсутствие сети, а перехват. PinnedHttp
                // пробует прямой путь, затем адрес из DoH, затем зеркало.
                PinnedResult result = PinnedHttp.GetWithFallback(UpstreamAtom, 10000, 2 * 1024 * 1024);

                if (!result.Ok)
                {
                    Log.Debug("UPD", "апстрим zapret: " + result.Error);
                    return "";
                }

                Match m = Regex.Match(result.Body, "/releases/tag/(v?[0-9][0-9A-Za-z.\\-]*)");

                return m.Success ? m.Groups[1].Value : "";
            }
            catch (Exception ex)
            {
                Log.Debug("UPD", "апстрим zapret: " + ex.Message);
                return "";
            }
        }

        /// <summary>
        /// Скачивает и устанавливает движок. Возвращает null при успехе.
        /// stopEngine — колбэк, который останавливает обход и ждёт освобождения файлов.
        /// </summary>
        public string Install(Func<bool> stopEngine)
        {
            if (stopEngine == null) return "не задана остановка движка";
            if (Interlocked.Exchange(ref _installing, 1) != 0) return "обновление движка уже идёт";
            string temp = null;

            try
            {
                temp = Directory.CreateTempSubdirectory("az-engine-").FullName;

                // 1) скачать
                Report("скачиваю движок…");
                string repoDir = Path.Combine(temp, "src");
                string cloneError = GitClone("https://github.com/Flowseal/zapret-discord-youtube.git",
                                             repoDir, FlowsealTag);
                if (cloneError != null)
                {
                    return "не удалось скачать: " + cloneError;
                }

                string head = File.ReadAllText(Path.Combine(repoDir, ".git", "HEAD")).Trim();
                if (!string.Equals(head, FlowsealCommit, StringComparison.OrdinalIgnoreCase))
                    return "Загруженный комплект не совпадает с проверенным тегом Flowseal " + FlowsealTag;
                return InstallFromDirectory(repoDir, stopEngine, () => WaitForWinwsGone(15000));
            }
            catch (Exception ex)
            {
                return "не удалось подготовить обновление: " + ex.GetType().Name;
            }
            finally
            {
                try { if (temp != null) Directory.Delete(temp, true); } catch { }
                Interlocked.Exchange(ref _installing, 0);
            }
        }

        internal string InstallFromDirectory(string source, Func<bool> stopEngine, Func<bool> waitForExit)
        {
            string stage = "проверка комплекта Flowseal", file = "";
            var written = new Stack<string>();
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                List<string> files = CollectFiles(source);
                string sourceVersion = Path.Combine(source, ".service", "version.txt");
                if (!File.Exists(sourceVersion) || File.ReadAllText(sourceVersion).Trim().TrimStart('v') != FlowsealTag)
                    return "Неверная версия комплекта Flowseal";
                if (UpdateCheck.CompareVersions(ReadLocalVersion(), FlowsealTag) > 0)
                    return "установлена более новая версия Flowseal";
                stage = "остановка движка";
                Report("останавливаю обход…");
                if (stopEngine == null || !stopEngine()) return "не удалось остановить обход";
                if (!waitForExit()) return "winws или winws2 не завершился — закройте его и повторите";

                stage = "резервная копия";
                Report("сохраняю резервную копию…");
                string pending = _backupDir + "." + Guid.NewGuid().ToString("N");
                try
                {
                    Directory.CreateDirectory(pending);
                    foreach (string relative in files)
                    {
                        file = relative;
                        string target = CheckedPath(_engineDir, relative);
                        if (!File.Exists(target)) continue;
                        string backup = Path.Combine(pending, relative);
                        Directory.CreateDirectory(Path.GetDirectoryName(backup));
                        File.Copy(target, backup);
                        existing.Add(relative);
                    }
                    file = "";
                    if (Directory.Exists(_backupDir)) Directory.Delete(_backupDir, true);
                    Directory.Move(pending, _backupDir);
                }
                finally
                {
                    try { if (Directory.Exists(pending)) Directory.Delete(pending, true); } catch { }
                }

                stage = "применение обновления";
                Report("применяю обновление…");
                foreach (string relative in files)
                {
                    file = relative;
                    string target = CheckedPath(_engineDir, relative);
                    string input = relative == "version2.txt"
                        ? null : Path.Combine(source, relative);
                    ReplaceFile(input, target, existing.Contains(relative));
                    written.Push(relative);
                }
                Report("готово: версия " + FlowsealTag);
                return null;
            }
            catch (Exception ex)
            {
                string error = stage + (file.Length == 0 ? "" : ": " + file) + " (" + ex.GetType().Name + ")";
                if (ex is InvalidDataException && stage == "проверка комплекта Flowseal") error += ": " + ex.Message;
                if (written.Count == 0) return error;
                Report("ошибка, откатываю…");
                var failed = new List<string>();
                foreach (string relative in written)
                {
                    try
                    {
                        string target = CheckedPath(_engineDir, relative);
                        if (existing.Contains(relative)) ReplaceFile(Path.Combine(_backupDir, relative), target, true);
                        else File.Delete(target);
                    }
                    catch { failed.Add(relative); }
                }
                return error + (failed.Count == 0 ? "; изменения отменены" : "; не удалось восстановить: " + string.Join(", ", failed));
            }
        }

        /// <summary>
        /// Копирование с ретраями: файлы движка могут быть заняты ещё секунду-две
        /// после остановки процесса (антивирус, индексатор, сам Windows).
        /// </summary>
        private static void ReplaceFile(string source, string target, bool overwrite)
        {
            if (Directory.Exists(target)) throw new IOException("вместо файла найден каталог");
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            string temp = target + "." + Guid.NewGuid().ToString("N") + ".upd";
            try
            {
                if (source == null) File.WriteAllText(temp, FlowsealTag, new UTF8Encoding(false));
                else File.Copy(source, temp);
                for (int attempt = 0; ; attempt++)
                {
                    try { File.Move(temp, target, overwrite); return; }
                    catch (Exception ex) when (attempt < 11 && (ex is IOException || ex is UnauthorizedAccessException))
                    { Thread.Sleep(250); }
                }
            }
            finally { try { File.Delete(temp); } catch { } }
        }

        private static string CheckedPath(string root, string relative)
        {
            string path = root;
            if (Directory.Exists(root) && (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("каталог движка является ссылкой");
            foreach (string part in relative.Split(Path.DirectorySeparatorChar))
            {
                path = Path.Combine(path, part);
                if ((Directory.Exists(path) || File.Exists(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("ссылка в каталоге: " + relative);
            }
            return path;
        }

        private static List<string> CollectFiles(string source)
        {
            var files = new List<string>();
            foreach (string folder in new[] { "bin", "lua", "lists", "utils" })
            {
                string directory = CheckedPath(source, folder);
                if (!Directory.Exists(directory)) continue;
                var options = new EnumerationOptions { RecurseSubdirectories = folder == "lua",
                    AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
                foreach (string path in Directory.EnumerateFiles(directory, "*", options))
                {
                    string name = Path.GetFileName(path).ToLowerInvariant();
                    if (folder == "bin" && name != "winws2.exe" && name != "cygwin1.dll" && name != "windivert.dll" &&
                        name != "windivert64.sys" && !name.EndsWith(".bin", StringComparison.Ordinal)) continue;
                    if (folder == "lists" && (!name.EndsWith(".txt", StringComparison.Ordinal) ||
                        name.EndsWith("-user.txt", StringComparison.Ordinal) || name == "ipset-all.txt")) continue;
                    if (folder == "utils" && name != "targets.txt") continue;
                    files.Add(Path.GetRelativePath(source, path));
                }
            }

            void Require(string folder, string name)
            {
                string relative = Path.Combine(folder, name);
                var info = new FileInfo(CheckedPath(source, relative));
                if (!info.Exists || info.Length == 0 || info.Length > 64 * 1024 * 1024)
                    throw new InvalidDataException("нет файла или неверный размер: " + relative);
            }
            foreach (string name in new[] { "winws2.exe", "cygwin1.dll", "WinDivert.dll", "WinDivert64.sys" })
            {
                Require("bin", name);
                using var stream = File.OpenRead(Path.Combine(source, "bin", name));
                if (stream.ReadByte() != 'M' || stream.ReadByte() != 'Z' || (name == "winws2.exe" && stream.Length < 102400))
                    throw new InvalidDataException("неверный формат: " + name);
            }
            foreach (string name in new[] { "blobs.lua", "zapret-lib.lua", "zapret-antidpi.lua",
                "quic-upgrade.lua", "wssize-compensate.lua", "wssize-retry.lua" }) Require("lua", name);
            Require("lists", "list-general.txt");
            string blobs = File.ReadAllText(Path.Combine(source, "lua", "blobs.lua"));
            MatchCollection names = Regex.Matches(blobs, "[\"']([A-Za-z0-9_.-]+\\.bin)[\"']");
            if (names.Count == 0) throw new InvalidDataException("в blobs.lua нет ссылок на файлы");
            foreach (Match match in names) Require("bin", match.Groups[1].Value);
            files.Add("version2.txt");
            return files;
        }

        // -------------------------------------------------------------- helpers

        internal string ReadLocalVersion()
        {
            foreach (string name in new[] { "version2.txt", "version.txt" })
            {
                try
                {
                    string path = Path.Combine(_engineDir, name);
                    if (!File.Exists(path)) continue;
                    string value = File.ReadAllText(path).Trim();
                    if (Regex.IsMatch(value, @"^v?\d+\.\d+\.\d+([-+][\w.-]+)?$")) return value;
                }
                catch { }
            }
            return "0.0.0";
        }

        private static bool WaitForWinwsGone(int timeoutMs)
        {
            DateTime until = DateTime.UtcNow.AddMilliseconds(timeoutMs);

            while (DateTime.UtcNow < until)
            {
                if (!WinwsSupervisor.AnyWinwsRunning()) return true;
                Thread.Sleep(300);
            }

            return false;
        }

        private static string GitClone(string url, string target, string branch)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = "git",
                    Arguments = "clone --depth 1 --single-branch --branch " + branch +
                                " --quiet \"" + url + "\" \"" + target + "\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using (Process p = Process.Start(psi))
                {
                    p.BeginErrorReadLine();
                    p.BeginOutputReadLine();

                    if (!p.WaitForExit(180000))
                    {
                        try { p.Kill(true); p.WaitForExit(1500); } catch { }
                        return "таймаут git clone";
                    }

                    if (p.ExitCode != 0) return "git clone завершился с кодом " + p.ExitCode;
                    return null;
                }
            }
            catch (System.ComponentModel.Win32Exception) { return "не удалось запустить Git; проверьте установку и PATH"; }
            catch (Exception ex) { return "ошибка Git: " + ex.GetType().Name; }
        }

        private void Report(string message)
        {
            Action<string> handler = Progress;
            if (handler != null) { try { handler(message); } catch { } }
        }
    }
}
