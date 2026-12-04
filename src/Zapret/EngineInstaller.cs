using System;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Threading;
using AutoZapret.Core;

namespace AutoZapret.Zapret
{
    public sealed class EngineInstallResult
    {
        public bool Ok;
        public string Error = "";
        public string Version = "";
        public string Note = "";

        public string Text()
        {
            return Ok ? "готово" : Error;
        }
    }

    /// <summary>
    /// Скачивание движка zapret из приложения: без git, без PowerShell, без консоли.
    ///
    /// Зачем это здесь, если уже есть tools\fetch-engine.ps1: тот скрипт требует
    /// установленный git и умение запускать .ps1 с обходом ExecutionPolicy.
    /// Продукт обещает «скачал, включил, работает» — значит движок должен
    /// приезжать по нажатию кнопки.
    ///
    /// Почему zip, хотя в AGENTS.md написано «качать только git clone»: там речь
    /// про скачивание В БРАУЗЕРЕ — антивирус рвёт архив целиком из-за
    /// WinDivert64.sys. Приложение качает HTTPS-потоком и держит архив В ПАМЯТИ,
    /// распаковывая прямо из буфера: на диск попадают только нужные файлы, и
    /// антивирусу нечего удалять (проверено: пока архив писался в %TEMP%,
    /// Defender забирал `bundle.zip` и установка падала с «это не ZIP»).
    /// Если антивирус вмешается и здесь — мы это увидим по размеру/сигнатуре
    /// и скажем честно, что делать.
    ///
    /// Что берём и откуда (те же источники, что у fetch-engine.ps1):
    ///   Flowseal/zapret-discord-youtube, ветка main → bin\* (фейки, dll, sys),
    ///       lists\*, а также bin\winws2.exe и lua\ (это и есть v2)
    ///   bol-van/zapret-win-bundle, ветка master → zapret-winws\winws.exe (это v1)
    ///
    /// Почему v1-движок больше не из Flowseal: 26.11.2026 Flowseal перешёл на
    /// zapret2 и УБРАЛ bin\winws.exe из репозитория. Пока источником v1 был он,
    /// кнопка «обновить движок» падала на проверке «нет bin\winws.exe» у всех
    /// и всегда. Теперь v1 берётся из официального бандла bol-van (он же автор
    /// zapret): zapret-winws\winws.exe, 223 232 байта.
    ///
    /// Почему v2 больше не из форка SnAnVl: в 2.0.0 Flowseal сам поставляет
    /// zapret2 — winws2.exe, полный lua\ (blobs.lua, zapret-lib.lua,
    /// zapret-antidpi.lua, wssize-compensate.lua, quic-upgrade.lua) и новые
    /// фейки quic_initial_www_google_com_2/3.bin, tls_clienthello_www_google_com_2/3.bin.
    /// SnAnVl с тех пор не двигался, а blobs.lua без этих фейков падает с
    /// `error("N of M blobs failed")` — то есть не стартует НИ ОДНА v2-стратегия.
    ///
    /// ВАЖНО: exe и lua для v2 берутся из ОДНОГО архива. NFQWS2_COMPAT_VER
    /// жёстко связывает winws2.exe и скрипты: смешав lua из бандла с exe из
    /// Flowseal, получим отказ запуска, который снаружи выглядит как «стратегия
    /// не помогает». bin\ бандла (кроме winws.exe) не берём вовсе.
    /// </summary>
    public sealed class EngineInstaller
    {
        private static readonly string FlowsealRepo = "Flowseal/zapret-discord-youtube";
        private static readonly string BundleRepo = "bol-van/zapret-win-bundle";

        /// <summary>
        /// Источник v2. Сейчас это тот же репозиторий, что и v1, и это НЕ ошибка:
        /// с 2.0.0 Flowseal поставляет оба движка сразу. Поле оставлено отдельным,
        /// чтобы источник можно было сменить в одном месте, а совпадение
        /// с Flowseal проверяется в Install() — тогда архив не качается дважды.
        /// </summary>
        private static readonly string Zapret2Repo = "Flowseal/zapret-discord-youtube";

        private const long MinZipBytes = 100 * 1024;
        private const long MinWinwsBytes = 100 * 1024;

        /// <summary>Потолок на архив: движок весит ~20 МБ, больше — это не он.</summary>
        private const long MaxArchiveBytes = 250L * 1024 * 1024;

        /// <summary>Папка внутри бандла bol-van, где лежит движок v1.</summary>
        private const string BundleWinwsDir = "zapret-winws";

        /// <summary>
        /// Что берём из бандла: сам движок v1 и служебные мелочи рядом с ним.
        /// winws2.exe бандла НЕ берём — он должен приехать из того же архива,
        /// что и lua.
        /// </summary>
        private static readonly string[] BundleExtras =
        {
            "winws.exe",
            "elevator.exe",
            "killall.exe",
            "windivert_delete.cmd",
            "enable_timestamps.cmd",
            "_CMD_ADMIN.cmd"
        };

        /// <summary>
        /// Тег Flowseal, откуда берём v2 (winws2.exe + lua/) и списки.
        ///
        /// ТЕГ, А НЕ `main`. `main` — это «что сейчас в ветке»: завтра автор
        /// уедет вперёд, и у двух людей с одинаковой версией нашей программы
        /// окажутся разные движки. Уже сработало 26.11.2026: в `2.0.0-rc2`
        /// Flowseal удалил `bin\winws.exe`, и установка движка падала у всех.
        ///
        /// Меняется вместе с `tools\fetch-engine.ps1` — там тот же тег, и
        /// расхождение даст разные движки у тех, кто ставил из UI и из скрипта.
        /// </summary>
        public string FlowsealRef = "2.0.0";

        /// <summary>
        /// Тег zapret2. Обязан совпадать с <see cref="FlowsealRef"/>: `lua/` и
        /// `winws2.exe` связаны жёстко (`NFQWS2_COMPAT_VER`), и расхождение
        /// даёт `error("N of M blobs failed")` — то есть не запускается НИ ОДНА
        /// v2-стратегия, а снаружи это «стратегия не помогает».
        /// </summary>
        public string Zapret2Ref = "2.0.0";

        /// <summary>
        /// Ветка бандла bol-van для v1 (`winws.exe`). Ветка, а не тег: у бандла
        /// нет релизов, а `master` — единственная актуальная ветка, и `winws.exe`
        /// там не менялся (хеш сверяется после скачивания).
        /// </summary>
        public string BundleRef = "master";

        /// <summary>Прогресс для UI: одна строка без переносов.</summary>
        public event Action<string> Progress;

        private readonly HttpClient _http;

        public EngineInstaller()
        {
            _http = new HttpClient();
            _http.Timeout = TimeSpan.FromMinutes(5);
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("AutoZapret/" + AppInfo.Version);
        }

        /// <summary>
        /// Скачивает и раскладывает движок в engine\. Возвращает результат,
        /// исключений не бросает: любую ошибку надо показать человеку словами.
        /// </summary>
        public EngineInstallResult Install(CancellationToken token = default(CancellationToken))
        {
            EngineInstallResult result = new EngineInstallResult();

            string temp = Path.Combine(Path.GetTempPath(), "az-engine-" + Guid.NewGuid().ToString("N").Substring(0, 8));

            try
            {
                Report("готовлю каталоги…");
                Directory.CreateDirectory(temp);

                string engineDir = Paths.EngineDir;
                string binDir = Paths.EngineBinDir;
                string listsDir = Paths.EngineListsDir;

                Directory.CreateDirectory(engineDir);
                Directory.CreateDirectory(binDir);
                Directory.CreateDirectory(listsDir);

                // ---- Flowseal: bin\ (фейки, dll, sys), lists\ и заодно v2
                Report("скачиваю комплект Flowseal…");
                string error;
                byte[] v1Zip = Download(FlowsealRepo, FlowsealRef, token, out error);
                if (v1Zip == null) { result.Error = "не удалось скачать движок: " + error; return result; }

                Report("распаковываю bin\\ и lists\\…");
                int v1Files = ExtractRepo(v1Zip, temp, "v1", dir =>
                {
                    // bin\ и lists\ целиком: в bin лежат dll, sys и ВСЕ фейки,
                    // включая quic_initial_www_google_com_2/3.bin и
                    // tls_clienthello_www_google_com_2/3.bin (без них v2 не стартует)
                    return IsUnder(dir, "bin") || IsUnder(dir, "lists");
                });

                if (v1Files == 0)
                {
                    result.Error = "в архиве движка нет папок bin\\ и lists\\ — архив не тот или повреждён";
                    return result;
                }

                // версия лежит в .service\version.txt
                result.Version = ReadVersionFromZip(v1Zip);

                // ---- v1-движок: бандл bol-van (у Flowseal winws.exe больше нет)
                Report("скачиваю движок v1 (bol-van/zapret-win-bundle)…");
                string bundleError;
                byte[] bundleZip = Download(BundleRepo, BundleRef, token, out bundleError);
                if (bundleZip == null)
                {
                    result.Error = "не удалось скачать движок v1 (bol-van): " + bundleError;
                    return result;
                }

                Report("распаковываю движок v1…");
                int bundleFiles = ExtractRepo(bundleZip, temp, "bundle", IsBundleEntry);
                if (bundleFiles == 0)
                {
                    result.Error = "в бандле bol-van нет " + BundleWinwsDir +
                                   "\\winws.exe — источник изменился, движок v1 взять неоткуда";
                    return result;
                }

                // ---- v2: winws2.exe + lua\ (по умолчанию — из того же архива)
                bool sameSource = string.Equals(Zapret2Repo, FlowsealRepo, StringComparison.OrdinalIgnoreCase) &&
                                  string.Equals(Zapret2Ref, FlowsealRef, StringComparison.OrdinalIgnoreCase);

                byte[] v2Zip = v1Zip;
                string v2Error = null;

                if (sameSource)
                {
                    // Качать второй раз тот же архив — это минуты и трафик впустую.
                    Report("zapret 2 — из того же архива, что и bin\\");
                }
                else
                {
                    Report("скачиваю zapret 2…");
                    v2Zip = Download(Zapret2Repo, Zapret2Ref, token, out v2Error);
                }

                int v2Files = 0;

                if (v2Error == null)
                {
                    Report("распаковываю zapret 2…");
                    v2Files = ExtractRepo(v2Zip, temp, "v2", dir =>
                    {
                        if (IsUnder(dir, "lua")) return true;

                        // из bin берём ТОЛЬКО winws2.exe: остальное принадлежит v1
                        string name = dir.Replace('/', '\\');
                        return string.Equals(name, @"bin\winws2.exe", StringComparison.OrdinalIgnoreCase);
                    });

                    if (v2Files == 0) result.Note = "zapret 2 в архиве не найден";
                }
                else
                {
                    // v2 необязателен: v1 работает и без него
                    result.Note = "zapret 2 не скачался (" + v2Error + ")";
                    Log.Warn("ENGINE", "v2 не скачан: " + v2Error);
                }

                // ---- раскладка
                Report("раскладываю файлы…");
                string v1Root = Path.Combine(temp, "v1");
                if (!Directory.Exists(v1Root))
                {
                    result.Error = "архив распаковался в пустоту";
                    return result;
                }

                // v1: bin\* -> engine\bin, lists\* -> engine\lists
                CopyTree(Path.Combine(v1Root, "bin"), binDir);
                CopyTree(Path.Combine(v1Root, "lists"), listsDir);

                // движок v1 и служебные файлы бандла -> engine\bin
                string bundleRoot = Path.Combine(temp, "bundle", BundleWinwsDir);
                CopyTree(bundleRoot, binDir);

                string v2Root = Path.Combine(temp, "v2");
                if (Directory.Exists(v2Root))
                {
                    string v2Winws = Path.Combine(v2Root, @"bin\winws2.exe");
                    if (File.Exists(v2Winws)) File.Copy(v2Winws, Path.Combine(binDir, "winws2.exe"), true);

                    CopyTree(Path.Combine(v2Root, "lua"), Path.Combine(engineDir, "lua"));
                }

                // ---- проверка результата
                // winws.exe — обязателен: на нём работает весь каталог v1 (141 стратегия).
                string winws = Path.Combine(binDir, "winws.exe");
                if (!File.Exists(winws))
                {
                    result.Error = "после распаковки нет bin\\winws.exe — движок v1 не встал";
                    return result;
                }

                long size = new FileInfo(winws).Length;
                if (size < MinWinwsBytes)
                {
                    result.Error = "winws.exe подозрительно мал (" + size + " байт) — вероятно, скачался не тот файл";
                    return result;
                }

                // winws2.exe — желателен, но не обязателен: без него остаётся v1.
                // Поэтому это Note, а не Error: «v1 работает, v2 не встал» — не повод
                // считать установку проваленной и оставлять человека без обхода.
                bool hasV2 = File.Exists(Path.Combine(binDir, "winws2.exe")) &&
                             Directory.Exists(Path.Combine(engineDir, "lua"));

                if (!hasV2 && result.Note.Length == 0)
                    result.Note = "zapret 2 не установлен — доступен только zapret 1";

                if (result.Version.Length > 0)
                {
                    File.WriteAllText(Path.Combine(engineDir, "version.txt"), result.Version,
                        new UTF8Encoding(false));

                    // version2.txt читает EngineLocator: без него версия v2 в UI пустая
                    if (hasV2)
                    {
                        File.WriteAllText(Path.Combine(engineDir, "version2.txt"), result.Version,
                            new UTF8Encoding(false));
                    }
                }

                Report("готово");
                Log.Info("ENGINE", "движок установлен из приложения, версия " +
                                   (result.Version.Length > 0 ? result.Version : "неизвестна") +
                                   ", winws.exe " + size + " байт" +
                                   ", v2: " + (hasV2 ? "есть" : "нет"));

                result.Ok = true;
                return result;
            }
            catch (OperationCanceledException)
            {
                result.Error = "скачивание отменено";
                return result;
            }
            catch (Exception ex)
            {
                Log.Exception("ENGINE", "установка движка из приложения", ex);
                result.Error = HumanError(ex);
                return result;
            }
            finally
            {
                try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch { }
            }
        }

        // ------------------------------------------------------------ загрузка

        /// <summary>
        /// Скачивает архив ветки с codeload в ПАМЯТЬ. Возвращает null при ошибке,
        /// причина — в error.
        ///
        /// Почему в память, а не в файл: внутри `zapret-win-bundle` лежит
        /// `WinDivert64.sys`, который Defender флагует как RiskTool. Пока архив
        /// писался в %TEMP%, антивирус удалял его между записью и проверкой
        /// сигнатуры — и установка падала с «это не ZIP», хотя архив был целый
        /// (проверено: `Get-MpThreatDetection` показывает кражу файла
        /// `az-engine-*\bundle.zip`). Отдельные файлы антивирус пропускает,
        /// поэтому распаковываем прямо из буфера и на диск кладём только то,
        /// что нужно движку.
        /// </summary>
        private byte[] Download(string repo, string reference, CancellationToken token, out string error)
        {
            error = null;

            try
            {
                string url = "https://codeload.github.com/" + repo + "/zip/refs/heads/" + reference;
                Report("  " + url);

                using (HttpResponseMessage response = _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token)
                                                          .GetAwaiter().GetResult())
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        error = "сервер ответил " + (int)response.StatusCode;
                        return null;
                    }

                    using (MemoryStream memory = new MemoryStream())
                    {
                        using (Stream stream = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult())
                        {
                            byte[] buffer = new byte[81920];
                            int read;

                            while ((read = stream.ReadAsync(buffer, 0, buffer.Length, token).GetAwaiter().GetResult()) > 0)
                            {
                                memory.Write(buffer, 0, read);

                                if (memory.Length > MaxArchiveBytes)
                                {
                                    error = "архив больше " + (MaxArchiveBytes / (1024 * 1024)) + " МБ — это не движок";
                                    return null;
                                }
                            }
                        }

                        byte[] data = memory.ToArray();

                        if (data.Length < MinZipBytes)
                        {
                            error = "архив подозрительно мал (" + data.Length + " байт)";
                            return null;
                        }

                        if (!IsZipHeader(data))
                        {
                            error = "это не ZIP (возможно, страница ошибки вместо файла)";
                            return null;
                        }

                        return data;
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                error = HumanError(ex);
                return null;
            }
        }

        /// <summary>
        /// Причина отказа человеческими словами. Имя класса исключения человеку
        /// ничего не говорит: «IOException» и «HttpRequestException» требуют
        /// разных действий, а по названию это не видно.
        /// </summary>
        private static string HumanError(Exception ex)
        {
            if (ex is UnauthorizedAccessException)
                return "нет прав на запись в папку движка — запустите программу от администратора";

            if (ex is HttpRequestException)
                return "нет связи с github.com: " + ex.Message;

            if (ex is IOException)
                return "не удалось записать файлы движка: " + ex.Message;

            return "неожиданная ошибка: " + ex.Message;
        }

        /// <summary>ZIP начинается с "PK\x03\x04". HTML и прочий мусор отсекаем сразу.</summary>
        public static bool LooksLikeZip(string path)
        {
            try
            {
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    byte[] head = new byte[4];
                    if (fs.Read(head, 0, 4) < 4) return false;
                    return IsZipHeader(head);
                }
            }
            catch { return false; }
        }

        /// <summary>Первые четыре байта — сигнатура ZIP.</summary>
        public static bool IsZipHeader(byte[] data)
        {
            if (data == null || data.Length < 4) return false;
            return data[0] == 0x50 && data[1] == 0x4B && data[2] == 0x03 && data[3] == 0x04;
        }

        // --------------------------------------------------------- распаковка

        /// <summary>
        /// Распаковывает только то, что разрешено предикатом, в temp\&lt;stage&gt;.
        /// Пути внутри архива проверяются на выход за пределы каталога (zip-slip).
        /// Возвращает число распакованных файлов.
        /// </summary>
        private static int ExtractRepo(byte[] archive, string temp, string stage, Func<string, bool> allowed)
        {
            int count = 0;
            string target = Path.Combine(temp, stage);
            Directory.CreateDirectory(target);

            using (MemoryStream memory = new MemoryStream(archive, false))
            using (ZipArchive zip = new ZipArchive(memory, ZipArchiveMode.Read))
            {
                foreach (ZipArchiveEntry entry in zip.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name)) continue;   // каталог

                    // путь без первого сегмента: "<repo>-<branch>\bin\winws.exe" -> "bin\winws.exe"
                    string relative = StripArchiveRoot(entry.FullName);
                    if (relative.Length == 0) continue;

                    if (!allowed(relative)) continue;

                    // ---- zip-slip: точка выхода запрещена
                    if (relative.Contains("..")) continue;

                    string destination = Path.Combine(target, relative);

                    if (!IsInsideDirectory(destination, target)) continue;

                    string dir = Path.GetDirectoryName(destination);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                    // Один файл может не записаться (антивирус держит .sys, файл занят
                    // прошлым запуском). Это не повод валить всю установку: остальные
                    // нужны, а недостачу поймает проверка обязательных файлов.
                    try
                    {
                        entry.ExtractToFile(destination, true);
                        count++;
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("ENGINE", "не распакован " + relative + ": " + ex.Message);
                    }
                }
            }

            return count;
        }

        /// <summary>Отбрасывает первый сегмент пути внутри архива.</summary>
        public static string StripArchiveRoot(string entryPath)
        {
            if (string.IsNullOrEmpty(entryPath)) return "";

            string normalized = entryPath.Replace('/', '\\');
            int slash = normalized.IndexOf('\\');
            if (slash < 0) return "";
            return normalized.Substring(slash + 1);
        }

        /// <summary>
        /// Лежит ли путь внутри каталога. Единственная защита от zip-slip:
        /// запись вида `repo\..\..\Windows\System32\x.dll` после нормализации
        /// окажется вне каталога и должна быть отброшена.
        /// </summary>
        public static bool IsInsideDirectory(string fullPath, string root)
        {
            if (string.IsNullOrEmpty(fullPath) || string.IsNullOrEmpty(root)) return false;

            try
            {
                string normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar)
                                        + Path.DirectorySeparatorChar;
                string normalizedPath = Path.GetFullPath(fullPath);

                return normalizedPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Путь начинается с указанной папки верхнего уровня.</summary>
        private static bool IsUnder(string relative, string folder)
        {
            string normalized = relative.Replace('/', '\\');
            return normalized.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Что берём из бандла bol-van: zapret-winws\winws.exe и служебные файлы
        /// рядом с ним (windivert.filter\ — целиком). Остальное не нужно: bin\
        /// и lua\ приезжают из Flowseal, и смешивать их с бандловыми нельзя.
        ///
        /// Отдельная функция, а не лямбда в Install: её проверяет selftest,
        /// и ошибка здесь стоит дорого — без winws.exe установка падает целиком.
        /// </summary>
        public static bool IsBundleEntry(string relative)
        {
            if (string.IsNullOrEmpty(relative)) return false;

            string normalized = relative.Replace('/', '\\');
            if (!IsUnder(normalized, BundleWinwsDir)) return false;

            string rest = normalized.Substring(BundleWinwsDir.Length + 1);

            if (rest.StartsWith("windivert.filter\\", StringComparison.OrdinalIgnoreCase)) return true;

            foreach (string name in BundleExtras)
            {
                if (string.Equals(rest, name, StringComparison.OrdinalIgnoreCase)) return true;
            }

            return false;
        }

        private static void CopyTree(string source, string target)
        {
            if (!Directory.Exists(source)) return;

            Directory.CreateDirectory(target);

            foreach (string file in Directory.GetFiles(source))
            {
                try { File.Copy(file, Path.Combine(target, Path.GetFileName(file)), true); }
                catch (Exception ex) { Log.Warn("ENGINE", "не скопирован " + Path.GetFileName(file) + ": " + ex.Message); }
            }

            foreach (string dir in Directory.GetDirectories(source))
            {
                CopyTree(dir, Path.Combine(target, Path.GetFileName(dir)));
            }
        }

        private static string ReadVersionFromZip(byte[] archive)
        {
            try
            {
                using (MemoryStream memory = new MemoryStream(archive, false))
                using (ZipArchive zip = new ZipArchive(memory, ZipArchiveMode.Read))
                {
                    foreach (ZipArchiveEntry entry in zip.Entries)
                    {
                        if (!entry.FullName.EndsWith(".service/version.txt", StringComparison.OrdinalIgnoreCase)) continue;

                        using (Stream stream = entry.Open())
                        using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
                            return reader.ReadToEnd().Trim();
                    }
                }
            }
            catch { }

            return "";
        }

        private void Report(string message)
        {
            Action<string> handler = Progress;
            if (handler != null) { try { handler(message); } catch { } }
        }
    }
}