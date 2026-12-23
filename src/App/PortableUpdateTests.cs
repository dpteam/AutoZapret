using System;
using System.IO;
using System.IO.Compression;
using AutoZapret.Update;

namespace AutoZapret.App
{
    internal static class PortableUpdateTests
    {
        internal static void Run(Action<string, bool> check)
        {
            check("Обновление: beta10 новее beta2", UpdateCheck.CompareReleases("1.2.3-beta10", "1.2.3-beta2") > 0);
            check("Обновление: релиз новее rc", UpdateCheck.CompareReleases("1.2.3", "1.2.3-rc3") > 0);
            check("Обновление: метаданные не меняют версию", UpdateCheck.CompareReleases("1.2.3+build", "1.2.3") == 0);
            foreach (string tag in new[] { "v1.2.3/next", "1.2.3-test", "v1.2.3-betaX", "1.foo", "vv1.2.3" })
                check("Обновление: отклонён тег " + tag, SelfUpdater.SanitizeTag(tag, true) == null);

            string root = Directory.CreateTempSubdirectory("az update проверка ").FullName;
            try
            {
                string local = Path.Combine(root, "old"), source = Path.Combine(root, "new");
                void Put(string dir, string name, string content)
                {
                    string path = Path.Combine(dir, name);
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    File.WriteAllText(path, content);
                }
                bool Is(string relative, string content) => File.ReadAllText(Path.Combine(local, relative)) == content;
                string[] personal = { "data/state/settings.json", "engine/lists/list-general-user.txt", "engine/lists/ipset-all.txt",
                    "assets/presets/processes.json", "assets/strategies/strategies.custom.json", "assets/hosts/fixes.user.json" };
                foreach (string path in personal) { Put(local, path, "user"); Put(source, path, "package"); }
                Put(local, "AutoZapret.dll", "old dll");
                Put(local, "AutoZapret.exe", "old exe");
                Put(local, "a.txt", "old");
                const string template = "assets/lists/list-general-user.txt";
                Put(local, template, "\r\n");
                void Prepare()
                {
                    Put(source, template, "example.org");
                    Put(source, "AutoZapret.exe", "new exe");
                    Put(source, "nested/new.txt", "new");
                    Put(source, "a.txt", "new");
                }
                bool Restored() => Is("AutoZapret.exe", "old exe") && Is("AutoZapret.dll", "old dll") &&
                    Is("a.txt", "old") && Is(template, "\r\n") && !File.Exists(Path.Combine(local, "nested/new.txt"));
                Prepare();
                bool locked = false;
                using (File.Open(Path.Combine(local, "AutoZapret.exe"), FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    try { PortableUpdate.Apply(source, local, Path.Combine(root, "backup1"), () => { }); }
                    catch (IOException) { locked = true; }
                }
                check("Обновление: занят EXE, предыдущие файлы возвращены", locked && Restored());
                Prepare();
                try { PortableUpdate.Apply(source, local, Path.Combine(root, "backup2"), () => throw new InvalidDataException()); }
                catch (InvalidDataException) { }
                check("Обновление: откат после проверки версии", Restored());
                Prepare();
                PortableUpdate.Apply(source, local, Path.Combine(root, "backup3"), () => { });
                check("Обновление: сохранены данные, списки и свои стратегии", Array.TrueForAll(personal, p => Is(p, "user")));
                check("Обновление: заменён пустой шаблон поставки", Is(template, "example.org"));
                Put(source, template, "example.net");
                Put(local, "engine/lists/list-general-user.txt", "\r\n");
                PortableUpdate.Apply(source, local, Path.Combine(root, "backup4"), () => { });
                check("Обновление: сохранены непустой шаблон и пустой личный список",
                    Is(template, "example.org") && Is("engine/lists/list-general-user.txt", "\r\n"));
                check("Обновление: переход на single-file", Is("AutoZapret.exe", "new exe") && Is("nested/new.txt", "new") &&
                    !File.Exists(Path.Combine(local, "AutoZapret.dll")));
                string archive = Path.Combine(root, "package.zip");
                foreach (string prefix in new[] { "", "AutoZapret/" })
                {
                    string folder = Path.Combine(root, "unpack-" + prefix.Length);
                    File.Delete(archive);
                    using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
                        zip.CreateEntryFromFile(Path.Combine(local, "AutoZapret.exe"), prefix + "AutoZapret.exe");
                    bool rejected = false;
                    try { PortableUpdate.Extract(archive, folder, "1.0.0"); }
                    catch (InvalidDataException) { rejected = true; }
                    check("Обновление: корень ZIP и отказ неполному пакету " + prefix, rejected && File.Exists(Path.Combine(folder, "AutoZapret.exe")));
                }
            }
            finally { Directory.Delete(root, true); }
        }
    }
}
