using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using AutoZapret.App;

namespace AutoZapret.Update
{
    /// <summary>Распаковка и замена на том же диске. Рабочий каталог находится внутри установки.</summary>
    internal static class PortableUpdate
    {
        private const string Exe = "AutoZapret.exe";
        private static readonly string[] Required = {
            Exe, "WebView2Loader.dll", "engine/bin/winws.exe", "engine/bin/winws2.exe",
            "engine/bin/WinDivert.dll", "engine/bin/WinDivert64.sys", "engine/bin/cygwin1.dll",
            "engine/lua/blobs.lua", "engine/lua/zapret-lib.lua", "engine/lua/zapret-antidpi.lua",
            "engine/lists/list-general.txt", "assets/strategies/strategies.v1.json", "assets/strategies/strategies.v2.json"
        };

        private static readonly string[] Legacy = {
            "AutoZapret.dll", "AutoZapret.deps.json", "AutoZapret.runtimeconfig.json",
            "Microsoft.Web.WebView2.Core.dll", "Microsoft.Web.WebView2.WinForms.dll"
        };

        private static bool Personal(string relative, string existing)
        {
            string path = relative.Replace('\\', '/').ToLowerInvariant();
            // В старой поставке шаблон состоял из одного CRLF. Рабочий список
            // в engine/lists сохраняем даже пустым, как и любой изменённый шаблон.
            if (path == "assets/lists/list-general-user.txt")
                return new FileInfo(existing).Length > 2 || !string.IsNullOrWhiteSpace(File.ReadAllText(existing));
            return path.StartsWith("data/") || path.StartsWith("exported-strategies/") ||
                path == "portable.txt" || path == "assets/strategies/strategies.custom.json" ||
                path == "assets/hosts/fixes.user.json" || path == "assets/presets/processes.json" ||
                path.EndsWith("-user.txt") || path == "engine/lists/ipset-all.txt" ||
                (path.StartsWith("engine/utils/") && path.EndsWith(".enabled"));
        }

        private static string Inside(string root, string relative)
        {
            string path = Path.GetFullPath(Path.Combine(root, relative));
            if (!path.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Путь за пределами папки обновления.");
            return path;
        }

        internal static void Extract(string archive, string destination, string version, CancellationToken token = default)
        {
            if (Directory.Exists(destination) || File.Exists(destination)) throw new IOException("Каталог распаковки уже занят.");
            Directory.CreateDirectory(destination);
            RejectLink(destination);
            using var zip = ZipFile.OpenRead(archive);
            if (zip.Entries.Count > 15000) throw new InvalidDataException("Слишком много файлов в обновлении.");
            bool wrapped = zip.Entries.Any(e => e.FullName.Replace('\\', '/').Equals("AutoZapret/" + Exe, StringComparison.OrdinalIgnoreCase));
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long remaining = 512L * 1024 * 1024;
            foreach (var entry in zip.Entries)
            {
                token.ThrowIfCancellationRequested();
                string name = entry.FullName.Replace('\\', '/');
                if (wrapped)
                {
                    if (!name.StartsWith("AutoZapret/", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("В архиве несколько корневых каталогов.");
                    name = name.Substring("AutoZapret/".Length);
                    if (name.Length == 0) continue;
                }
                if (name.EndsWith('/')) name = name.Substring(0, name.Length - 1);
                if (name.Split('/').Any(part => part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') ||
                    part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) || !paths.Add(name) ||
                    name.StartsWith(".az-", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Некорректный или повторяющийся путь в архиве.");
                if (entry.Name.Length == 0) continue;
                if (Legacy.Contains(name, StringComparer.OrdinalIgnoreCase))
                    throw new InvalidDataException("Ожидается автономная сборка AutoZapret.");
                if (entry.Length > remaining) throw new InvalidDataException("Слишком большой объём распаковки.");
                remaining -= entry.Length;
                if (name.StartsWith("data/", StringComparison.OrdinalIgnoreCase) || name.StartsWith("exported-strategies/", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("assets/strategies/strategies.custom.json", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("assets/hosts/fixes.user.json", StringComparison.OrdinalIgnoreCase)) continue;
                string file = Inside(destination, name);
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                entry.ExtractToFile(file, false);
                if (new FileInfo(file).Length != entry.Length) throw new InvalidDataException("Файл распакован не полностью.");
            }
            Validate(destination, version);
        }

        internal static void Validate(string source, string version)
        {
            foreach (string name in Required)
            {
                var file = new FileInfo(Inside(source, name));
                if (!file.Exists || file.Length == 0) throw new InvalidDataException("В обновлении нет " + name);
            }
            var info = FileVersionInfo.GetVersionInfo(Path.Combine(source, Exe));
            if (!string.Equals(info.ProductVersion?.Split('+')[0], version, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Версия программы внутри архива не совпадает с версией релиза.");
        }

        // Проверяем запуск установленного EXE до удаления резервных файлов.
        internal static void VerifyInstalled(string target, string version)
        {
            Validate(target, version);
            var start = new ProcessStartInfo(Path.Combine(target, Exe), "--version") {
                UseShellExecute = false, WorkingDirectory = target, RedirectStandardOutput = true, CreateNoWindow = true
            };
            using var check = Process.Start(start) ?? throw new IOException("Не запустилась новая версия.");
            if (!check.WaitForExit(20000))
            {
                try { check.Kill(true); check.WaitForExit(1500); } catch { }
                throw new TimeoutException("Новая версия не ответила за 20 секунд.");
            }
            if (check.ExitCode != 0 || check.StandardOutput.ReadToEnd().Trim() != "AutoZapret " + version)
                throw new InvalidDataException("Новая версия не прошла проверку запуска.");
        }

        private static void RejectLink(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("В папке обновления обнаружена ссылка: " + Path.GetFileName(path));
        }

        private static IEnumerable<string> Files(string root)
        {
            RejectLink(root);
            foreach (string file in Directory.EnumerateFiles(root)) { RejectLink(file); yield return file; }
            foreach (string sub in Directory.EnumerateDirectories(root))
                foreach (string file in Files(sub)) yield return file;
        }

        // На ошибке возвращаем заменённые файлы в обратном порядке, включая старые DLL.
        internal static void Apply(string source, string target, string backup, Action verify)
        {
            RejectLink(target);
            if (Directory.Exists(backup)) throw new IOException("Резервный каталог уже существует.");
            Directory.CreateDirectory(backup);
            var changed = new Stack<(string Destination, string Old)>();
            var created = new Stack<string>();
            try
            {
                foreach (string file in Files(source).OrderBy(p => Path.GetFileName(p).Equals(Exe, StringComparison.OrdinalIgnoreCase)))
                {
                    string relative = Path.GetRelativePath(source, file);
                    string dest = Inside(target, relative);
                    string parent = target;
                    foreach (string part in relative.Split(Path.DirectorySeparatorChar).SkipLast(1))
                    {
                        parent = Path.Combine(parent, part);
                        if (!Directory.Exists(parent)) { Directory.CreateDirectory(parent); created.Push(parent); }
                        RejectLink(parent);
                    }
                    string old = null;
                    if (File.Exists(dest))
                    {
                        RejectLink(dest);
                        if (Personal(relative, dest)) continue;
                        if (new FileInfo(file).Length == new FileInfo(dest).Length &&
                            Checksums.Sha256File(file) is { Length: 64 } hash && hash == Checksums.Sha256File(dest)) continue;
                        old = Inside(backup, relative);
                        Directory.CreateDirectory(Path.GetDirectoryName(old));
                        File.Replace(file, dest, old);
                    }
                    else File.Move(file, dest);
                    changed.Push((dest, old));
                }
                // Переход с framework-dependent на single-file: прежние сборки больше не используются.
                foreach (string legacy in Legacy)
                {
                    string dest = Path.Combine(target, legacy);
                    if (!File.Exists(dest)) continue;
                    RejectLink(dest);
                    string old = Path.Combine(backup, legacy);
                    File.Move(dest, old);
                    changed.Push((dest, old));
                }
                verify();
            }
            catch (Exception failure)
            {
                var problems = new List<Exception> { failure };
                foreach (var entry in changed)
                {
                    try
                    {
                        if (entry.Old == null) File.Delete(entry.Destination);
                        else File.Move(entry.Old, entry.Destination, true);
                    }
                    catch (Exception ex) { problems.Add(ex); }
                }
                foreach (string dir in created) { try { Directory.Delete(dir); } catch (IOException) { } }
                if (problems.Count > 1) throw new AggregateException("Откат неполный. Сохраните папку rollback.", problems);
                throw;
            }
        }

        // Запускается копия текущей программы из .az-update-<guid>/worker.
        // Каталог назначения выводится из расположения копии, в аргументах путей нет.
        internal static void Launch(string work, string version, string digest, bool service)
        {
            using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, "Local\\AutoZapret-" + Path.GetFileName(work));
            string worker = Directory.CreateDirectory(Path.Combine(work, "worker")).FullName;
            foreach (string file in Legacy.Append(Exe))
            {
                string path = Path.Combine(AppContext.BaseDirectory, file);
                if (File.Exists(path)) File.Copy(path, Path.Combine(worker, file));
            }
            var start = new ProcessStartInfo(Path.Combine(worker, Exe)) { UseShellExecute = false, WorkingDirectory = worker };
            start.ArgumentList.Add("--apply-update");
            start.ArgumentList.Add(Environment.ProcessId.ToString());
            start.ArgumentList.Add(version);
            start.ArgumentList.Add(digest);
            start.ArgumentList.Add(service ? "service" : "app");
            using var process = Process.Start(start) ?? throw new IOException("Не запустился процесс обновления.");
            // До выхода родителя заменщик должен получить дескриптор именно этого процесса.
            // Выход по таймеру создавал гонку при холодной загрузке single-file.
            if (!ready.WaitOne(15000))
            {
                if (!process.HasExited) { process.Kill(true); process.WaitForExit(1500); }
                throw new IOException("Заменщик не подтвердил готовность.");
            }
        }

        internal static int Run(string[] args)
        {
            var worker = new DirectoryInfo(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
            var work = worker.Parent;
            if (worker.Name != "worker" || work?.Parent == null || !work.Name.StartsWith(".az-update-", StringComparison.Ordinal) ||
                !Guid.TryParseExact(work.Name.Substring(11), "N", out _) || args.Length != 5 ||
                !int.TryParse(args[1], out int pid) || SelfUpdater.SanitizeTag(args[2], true) != args[2] ||
                !Checksums.LooksLikeHash(args[3]) || (args[4] != "service" && args[4] != "app")) return 2;
            string target = work.Parent.FullName;
            string exe = Path.Combine(target, Exe);
            bool service = args[4] == "service";
            bool readySent = false, exited = false;
            try
            {
                RejectLink(work.FullName);
                using (var parent = Process.GetProcessById(pid))
                using (var ready = EventWaitHandle.OpenExisting("Local\\AutoZapret-" + work.Name))
                {
                    if (!string.Equals(Path.GetFullPath(parent.MainModule.FileName), Path.GetFullPath(exe), StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Расположение запущенной программы изменилось.");
                    ready.Set();
                    readySent = true;
                    if (!parent.WaitForExit(30000)) throw new TimeoutException("Приложение не завершилось за 30 секунд.");
                }
                exited = true;
                Thread.Sleep(1500);
                string archive = Path.Combine(work.FullName, "update.zip");
                if (!string.Equals(Checksums.Sha256File(archive), args[3], StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Контрольная сумма архива изменилась.");
                string source = Path.Combine(work.FullName, "new");
                Extract(archive, source, args[2]);
                Apply(source, target, Path.Combine(work.FullName, "rollback"), () => VerifyInstalled(target, args[2]));
                try
                {
                    File.WriteAllText(Path.Combine(work.FullName, "completed"), args[2]);
                    File.Delete(archive);
                    Directory.Delete(source, true);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { /* Уборка не влияет на результат замены. */ }
                return 0;
            }
            catch (Exception error)
            {
                try { File.WriteAllText(Path.Combine(work.FullName, "error.txt"), error.Message); } catch { }
                if (readySent) System.Windows.Forms.MessageBox.Show("Обновление не завершено: " + error.Message + "\n" + work.Name, "AutoZapret");
                return 1;
            }
            finally
            {
                if (readySent && service && IsServiceFor(exe) && File.Exists(exe))
                {
                    var result = ServiceManager.Start();
                    if (!result.Ok) System.Windows.Forms.MessageBox.Show(result.Message, "AutoZapret");
                }
                if (exited && File.Exists(exe))
                {
                    try { Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = target }); }
                    catch (Exception ex) { System.Windows.Forms.MessageBox.Show("Не удалось перезапустить приложение: " + ex.Message, "AutoZapret"); }
                }
            }
        }

        internal static bool IsServiceFor(string exe)
        {
            string configured = ServiceManager.Query().Path.Trim();
            return configured.StartsWith("\"" + exe + "\" ", StringComparison.OrdinalIgnoreCase) ||
                   configured.StartsWith(exe + " ", StringComparison.OrdinalIgnoreCase);
        }
    }
}
