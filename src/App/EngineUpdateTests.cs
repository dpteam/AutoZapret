using System;
using System.IO;
using AutoZapret.Update;

namespace AutoZapret.App
{
    internal static class EngineUpdateTests
    {
        internal static void Run(Action<string, bool> check)
        {
            string root = Directory.CreateTempSubdirectory("az-update-test-").FullName;
            try
            {
                string source = Path.Combine(root, "source");
                string local = Path.Combine(root, "local");
                string backup = Path.Combine(root, "backup");
                var updater = new EngineUpdater(local, backup);

                static void Put(string dir, string name, string contents)
                {
                    string path = Path.Combine(dir, name);
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    File.WriteAllText(path, contents);
                }
                bool Is(string name, string contents) => File.Exists(Path.Combine(local, name)) &&
                    File.ReadAllText(Path.Combine(local, name)) == contents;
                bool Original() => Is("bin/winws2.exe", "old") && Is("lua/sub/module.lua", "old") &&
                    Is("version.txt", "1.10.4") && !File.Exists(Path.Combine(local, "bin/new.bin"));
                static bool Yes() => true;

                Put(source, ".service/version.txt", EngineUpdater.FlowsealTag);
                Put(source, "bin/winws2.exe", "MZ" + new string('x', 102400));
                foreach (string name in new[] { "cygwin1.dll", "WinDivert.dll", "WinDivert64.sys" })
                    Put(source, "bin/" + name, "MZdata");
                foreach (string name in new[] { "zapret-lib", "zapret-antidpi", "quic-upgrade",
                    "wssize-compensate", "wssize-retry", "sub/module" }) Put(source, "lua/" + name + ".lua", "new");
                Put(source, "lua/blobs.lua", "local blob = \"new.bin\"");
                Put(source, "lists/list-general.txt", "new");
                Put(local, "bin/winws2.exe", "old");
                Put(local, "lua/sub/module.lua", "old");
                Put(local, "version.txt", "1.10.4");
                Put(local, "version2.txt", "2.0.0-rc2");
                string[] keep = { "bin/winws.exe", "bin/elevator.exe", "lists/ipset-all.txt", "lists/list-general-user.txt",
                    "lists/list-exclude-user.txt", "lists/ipset-exclude-user.txt", "utils/game_filter.enabled" };
                foreach (string name in keep)
                {
                    Put(source, name, "incoming");
                    Put(local, name, "mine");
                }
                Put(local, "lua/custom.lua", "mine");
                check("Flowseal: приоритет version2.txt", updater.ReadLocalVersion() == "2.0.0-rc2");
                int stops = 0;
                bool Stop() { stops++; return true; }
                check("Flowseal: нет блоба — отказ до остановки",
                    updater.InstallFromDirectory(source, Stop, Yes) != null && stops == 0 && Original());
                Put(source, "bin/new.bin", "new");
                File.Delete(Path.Combine(source, "lua/wssize-retry.lua"));
                check("Flowseal: неполный Lua — отказ до остановки",
                    updater.InstallFromDirectory(source, Stop, Yes) != null && stops == 0 && Original());
                Put(source, "lua/wssize-retry.lua", "new");
                Put(source, ".service/version.txt", "1.10.4");
                check("Flowseal: другая версия отклонена до остановки", updater.InstallFromDirectory(source, Stop, Yes) != null && stops == 0);
                Put(source, ".service/version.txt", EngineUpdater.FlowsealTag);
                check("Flowseal: отказ остановки", updater.InstallFromDirectory(source, () => false, Yes) != null && Original());
                check("Flowseal: исключение остановки", updater.InstallFromDirectory(source,
                    () => throw new InvalidOperationException(), Yes) != null && Original());
                check("Flowseal: процесс остался", updater.InstallFromDirectory(source, Yes, () => false) != null &&
                    !Directory.Exists(backup) && Original());
                File.WriteAllText(backup, "occupied");
                check("Flowseal: отказ резервной копии", updater.InstallFromDirectory(source, Stop, Yes) != null &&
                    stops == 1 && Original() && File.ReadAllText(backup) == "occupied");
                File.Delete(backup);

                // Последнюю запись блокирует каталог: к этому моменту уже заменены Lua и bin.
                string marker = Path.Combine(local, "version2.txt");
                File.Delete(marker);
                Directory.CreateDirectory(marker);
                string error = updater.InstallFromDirectory(source, Yes, Yes);
                check("Flowseal: поздний отказ возвращает старые файлы и удаляет новые",
                    error != null && error.Contains("version2.txt") && error.Contains("изменения отменены") && Original() &&
                    !File.Exists(Path.Combine(local, "lists/list-general.txt")) &&
                    Directory.GetFiles(local, "*.upd", SearchOption.AllDirectories).Length == 0);
                Directory.Delete(marker);
                check("Flowseal: резервная версия из version.txt", updater.ReadLocalVersion() == "1.10.4");
                Put(local, "version2.txt", "2.0.0-rc2");
                error = updater.InstallFromDirectory(source, Yes, Yes);
                check("Flowseal: единый комплект v2", error == null && Is("bin/new.bin", "new") &&
                    Is("lua/sub/module.lua", "new") && Is("lists/list-general.txt", "new") &&
                    new FileInfo(Path.Combine(local, "bin/winws2.exe")).Length == 102402);
                check("Flowseal: версия v1 сохранена, v2 из тега", Is("version.txt", "1.10.4") && Is("version2.txt", "2.0.0"));
                check("Flowseal: v1 и файлы пользователя сохранены", Array.TrueForAll(keep, name => Is(name, "mine")) &&
                    Is("lua/custom.lua", "mine"));
            }
            finally { Directory.Delete(root, true); }
        }
    }
}
