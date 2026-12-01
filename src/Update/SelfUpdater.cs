using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using AutoZapret.App;
using AutoZapret.Core;

namespace AutoZapret.Update
{
    /// <summary>
    /// Самообновление приложения.
    ///
    /// Заменять запущенный exe нельзя — Windows не даст. Поэтому схема такая:
    ///   1) скачать новый архив во временный каталог;
    ///   2) сгенерировать .bat, который ждёт завершения нашего PID,
    ///      копирует файлы и запускает новую версию;
    ///   3) запустить .bat отдельно (без окна) и выйти.
    ///
    /// GitHub API без токена даёт 60 запросов в час на IP, поэтому при 403
    /// переключаемся на Atom-ленту релизов — она без лимитов.
    /// </summary>
    public sealed class SelfUpdater
    {
        public const string Owner = "dpteam";
        public const string Repo = "AutoZapret";

        private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(1);

        private static DateTime _lastCheck = DateTime.MinValue;
        private static UpdateCheck _lastResult;

        /// <summary>
        /// Последняя причина отказа загрузки. Живёт отдельным полем, потому что
        /// GetJson отдаёт null и по «нет сети», и по «сервер ответил 404» —
        /// а человеку нужны разные советы.
        /// </summary>
        private static string LastError;

        /// <summary>Канал обновлений: `stable` или `beta`. Ставится из настроек перед Check().</summary>
        public string Channel = "stable";

        private bool IsBeta
        {
            get { return string.Equals(Channel, "beta", StringComparison.OrdinalIgnoreCase); }
        }

        public event Action<string> Progress;

        /// <summary>Проверяет наличие новой версии (с кэшем на час).</summary>
        public UpdateCheck Check(bool force = false)
        {
            if (!force && _lastResult != null && DateTime.UtcNow - _lastCheck < CacheTtl
                && !string.Equals(_lastResult.Channel, Channel, StringComparison.OrdinalIgnoreCase))
            {
                // канал сменился — кэш от другого канала не годится
                force = true;
            }

            if (!force && _lastResult != null && DateTime.UtcNow - _lastCheck < CacheTtl)
                return _lastResult;

            UpdateCheck check = new UpdateCheck { CurrentVersion = AppInfo.Version, Channel = Channel };

            Report("проверяю обновления приложения… (" + Channel + ")");

            string tag = null;

            LastError = null;

            // 1) Atom-лента — ПЕРВОЙ, а не резервом.
            //
            // Замерено 01.12.2026 на линии, где api.github.com подменён:
            //   releases.atom через github.com  -> 200 за 0.57 с (14 КБ)
            //   api.github.com/releases/latest  -> таймаут 12 с, ответа нет
            //
            // Системный DNS отдаёт для api.github.com адрес 31.58.216.201
            // (RIPE: vpslayer, NL) — чёрную дыру, которая не отвечает вовсе.
            // Тот же адрес выдан и для web.archive.org, то есть это один
            // перехватчик на разные домены, а не geo-DNS.
            //
            // Раньше API стоял первым, и на такой сети КАЖДАЯ проверка
            // обновлений начиналась с 10 секунд ожидания в пустоту, а потом
            // всё равно уходила в ленту. Теперь наоборот: лента живёт на
            // github.com (140.82.121.x, резолвится верно), не имеет лимита
            // запросов и отдаёт пре-релизы — а нам нужны именно они, пока
            // версия 0.x.
            tag = TryAtom();

            // 2) GitHub API — резерв. Он точнее (отдаёт `tag_name` и флаг
            // `prerelease` без разбора HTML), но зависит от лимита 60/час и
            // от того, что домен не подменён.
            if (tag == null)
            {
                Report("лента релизов недоступна, пробую API…");
                tag = IsBeta ? TryApiList() : TryApi();
            }

            if (tag == null)
            {
                // Текст ошибки обязан назвать, ЧТО пробовали. Иначе «нет сети»
                // отправляет человека проверять кабель, хотя сеть есть, а
                // адрес ему подменили, и мы уже пробовали и прибитый адрес,
                // и зеркало.
                check.Message = "не удалось проверить: " +
                                (string.IsNullOrEmpty(LastError) ? "нет сети или репозиторий недоступен" : LastError);
                _lastResult = check;
                _lastCheck = DateTime.UtcNow;
                return check;
            }

            check.Ok = true;
            check.LatestVersion = tag;
            check.Prerelease = UpdateCheck.IsPrerelease(tag);
            check.Url = "https://github.com/" + Owner + "/" + Repo + "/releases/latest";
            check.Message = check.HasUpdate
                ? "доступна версия " + tag + " (сейчас " + AppInfo.Version + ")"
                : "установлена последняя версия";

            _lastResult = check;
            _lastCheck = DateTime.UtcNow;

            Log.Info("UPD", "приложение: " + check.Message);
            return check;
        }

        private string TryApi()
        {
            try
            {
                string url = "https://api.github.com/repos/" + Owner + "/" + Repo + "/releases/latest";

                string json = GetJson(url);
                if (json == null) return null;

                Dictionary<string, object> root = Json.ParseObjectSafe(json);
                if (root == null) return null;

                string tag = Json.GetString(root, "tag_name", "");
                return SanitizeTag(tag, false);
            }
            catch (Exception ex)
            {
                Log.Debug("UPD", "API: " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// Канал beta: списком релизов, включая пре-релизы.
        /// `/releases/latest` пре-релизы не отдаёт вообще, поэтому нужен отдельный путь.
        /// Берём не «первый в списке» (порядок — по дате создания, а не по версии),
        /// а максимальную версию.
        /// </summary>
        private string TryApiList()
        {
            try
            {
                string url = "https://api.github.com/repos/" + Owner + "/" + Repo + "/releases?per_page=30";

                string json = GetJson(url);
                if (json == null) return null;

                object parsed = Json.ParseSafe(json);
                List<object> items = parsed as List<object>;
                if (items == null) return null;

                string best = null;

                foreach (object item in items)
                {
                    Dictionary<string, object> release = item as Dictionary<string, object>;
                    if (release == null) continue;

                    if (Json.GetBool(release, "draft", false)) continue;

                    string tag = SanitizeTag(Json.GetString(release, "tag_name", ""), true);
                    if (tag == null) continue;

                    if (best == null || UpdateCheck.CompareVersions(tag, best) > 0) best = tag;
                }

                return best;
            }
            catch (Exception ex)
            {
                Log.Debug("UPD", "список релизов: " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// GET JSON/текст. null при ошибке.
        ///
        /// Транспорт — PinnedHttp: сначала обычное соединение, затем адрес из
        /// DoH, затем зеркало. Причина в замере 01.12.2026: системный DNS
        /// отдавал для api.github.com чужой адрес 31.58.216.201, который не
        /// отвечает вовсе, а через DoH то же имя разрешалось в настоящий
        /// 140.82.121.5. Раньше это выглядело как «нет сети».
        /// </summary>
        private static string GetJson(string url)
        {
            Dictionary<string, string> headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            headers["Accept"] = "application/vnd.github+json";

            // Токен поднимает лимит GitHub API с 60 запросов в час до 5000.
            // Он нужен только разработчику; обычный пользователь идёт без него,
            // и путь доставки от этого не меняется.
            string token = Environment.GetEnvironmentVariable("GH_TOKEN");
            if (string.IsNullOrEmpty(token)) token = Environment.GetEnvironmentVariable("GITHUB_TOKEN");
            if (!string.IsNullOrEmpty(token)) headers["Authorization"] = "Bearer " + token;

            PinnedResult result = PinnedHttp.GetWithFallback(url, 12000, 8 * 1024 * 1024, headers);

            if (!result.Ok)
            {
                // Причины накапливаем, а не перезаписываем: сначала отвалилась
                // лента, потом API — человеку нужно видеть обе, иначе «не
                // удалось проверить» скрывает, что прибитый адрес и зеркало
                // уже пробовали.
                LastError = LastError == null ? result.Error : LastError + "; " + result.Error;
                Log.Debug("UPD", "GET " + url + " -> " + result.Error);
                return null;
            }

            return result.Body;
        }

        private string TryAtom()
        {
            try
            {
                string url = "https://github.com/" + Owner + "/" + Repo + "/releases.atom";

                string xml = GetJson(url);
                if (xml == null) return null;

                // в ленте несколько <entry>; берём максимальную версию, а не первую:
                // порядок в Atom — по дате, а не по номеру
                string best = null;

                // Группа версии — без слеша и до самого `</id>`.
                //
                // Прежний шаблон `/(v?[\d][^<]*)</id>` захватывал ещё и номер
                // репозитория: `<id>tag:github.com,2008:Repository/1444877497/v0.3.2</id>`
                // давал `1444877497/v0.3.2`, SanitizeTag такое отбрасывал, и
                // запасной путь не срабатывал НИКОГДА — при недоступном API
                // проверка обновлений всегда отвечала «не удалось».
                foreach (Match match in Regex.Matches(xml, @"<id>tag:github\.com[^<]*?/(v?[0-9][0-9A-Za-z.\-]*)</id>"))
                {
                    string tag = SanitizeTag(match.Groups[1].Value, IsBeta);
                    if (tag == null) continue;

                    if (best == null || UpdateCheck.CompareVersions(tag, best) > 0) best = tag;
                }

                return best;
            }
            catch (Exception ex)
            {
                Log.Debug("UPD", "atom: " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// Отбраковывает форки, пре-релизы и мусорные теги.
        /// Иначе «v1.2.3-custom-fork» станет «обновлением».
        ///
        /// allowPrerelease = true только для канала beta: там `-betaN` и `-rcN`
        /// допустимы, но `<мусор>` после дефиса — всё равно нет.
        ///
        /// Публичный, потому что это единственный барьер между «обновиться»
        /// и «поставить чужую сборку»; его проверяет selftest.
        /// </summary>
        public static string SanitizeTag(string tag, bool allowPrerelease)
        {
            if (string.IsNullOrEmpty(tag)) return null;

            string value = tag.Trim();

            if (value.IndexOf("fork", StringComparison.OrdinalIgnoreCase) >= 0) return null;
            if (value.IndexOf("custom", StringComparison.OrdinalIgnoreCase) >= 0) return null;

            string digits = value.TrimStart('v', 'V');
            if (digits.Length == 0) return null;
            if (!char.IsDigit(digits[0])) return null;

            int cut = digits.IndexOfAny(new[] { '-', '+' });

            if (cut < 0) return digits;             // обычный релиз

            if (!allowPrerelease) return null;      // стабильный канал пре-релизы не видит

            string suffix = digits.Substring(cut + 1).ToLowerInvariant();
            if (suffix.Length == 0) return null;

            // пускаем только осмысленные метки: beta / rc / alpha / pre
            bool known =
                suffix.StartsWith("beta", StringComparison.Ordinal) ||
                suffix.StartsWith("rc", StringComparison.Ordinal) ||
                suffix.StartsWith("alpha", StringComparison.Ordinal) ||
                suffix.StartsWith("pre", StringComparison.Ordinal);

            return known ? digits : null;
        }

        // ---------------------------------------------------------------- install

        /// <summary>
        /// Скачивает и применяет обновление. Возвращает null при успехе.
        /// После успеха приложение должно выйти — заменщик сам запустит новую версию.
        /// </summary>
        public string Install(string version, string zipUrl)
        {
            try
            {
                string temp = Path.Combine(Path.GetTempPath(), "az-app-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                Directory.CreateDirectory(temp);

                string archive = Path.Combine(temp, "update.zip");

                Report("скачиваю " + version + "…");
                string downloadError = DownloadFile(zipUrl, archive);
                if (downloadError != null) return downloadError;

                long size = new FileInfo(archive).Length;
                if (size < 100 * 1024)
                    return "архив подозрительно мал (" + size + " байт)";

                // ---- проверка целостности. ОБЯЗАТЕЛЬНА, без «нет хеша — пропускаем»:
                //      иначе достаточно не отдать checksums.txt, и защиты нет.
                Report("проверяю SHA-256…");
                string integrityError = VerifyArchive(archive, version);
                if (integrityError != null) return integrityError;

                Report("распаковываю…");
                string extract = Path.Combine(temp, "new");
                Directory.CreateDirectory(extract);

                string unzipError = ExtractZip(archive, extract);
                if (unzipError != null) return unzipError;

                if (!File.Exists(Path.Combine(extract, "AutoZapret.exe")))
                    return "в архиве нет AutoZapret.exe";

                // ---- служба держит наш exe
                //
                // Если служба работает, то AutoZapret.exe занят ЕЁ процессом
                // (--service), и xcopy не сможет его перезаписать. Хуже того,
                // при падении служба перезапускается сама и будет драться с
                // заменщиком за файл. Поэтому останавливаем её ДО замены и
                // поднимаем после — это и есть «обновление при службе».
                Report("проверяю службу…");
                bool serviceWasRunning = StopServiceForUpdate();

                Report("готовлю замену…");
                string batPath = WriteReplacer(temp, extract, serviceWasRunning);
                if (batPath == null)
                {
                    if (serviceWasRunning) StartServiceAfterUpdate();
                    return "не удалось создать скрипт замены";
                }

                Report("перезапускаюсь…");
                Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c \"" + batPath + "\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                });

                Log.Info("UPD", "обновление до " + version + " запущено, выходим");
                return null;
            }
            catch (Exception ex)
            {
                Log.Exception("UPD", "установка приложения", ex);
                return ex.Message;
            }
        }

        /// <summary>
        /// Остановить службу перед заменой файлов. true — она работала и её
        /// надо вернуть после обновления.
        ///
        /// Не через ServiceManager напрямую: там проверка прав, а обновление
        /// может идти и без админа (тогда службы точно нет). Ошибку глушим —
        /// если службу остановить не удалось, обновление всё равно попробуем,
        /// но предупредим: файл может оказаться занят.
        /// </summary>
        private static bool StopServiceForUpdate()
        {
            try
            {
                ServiceStatus status = ServiceManager.Query();

                if (!status.Installed || (!status.Running && !status.StartPending))
                    return false;

                Log.Info("UPD", "служба работает — останавливаю её на время обновления");

                ServiceResult result = ServiceManager.Stop();

                if (!result.Ok)
                {
                    Log.Warn("UPD", "служба не остановилась: " + result.Message +
                                    " — замена файлов может не пройти");
                }

                return true;
            }
            catch (Exception ex)
            {
                Log.Warn("UPD", "проверка службы: " + ex.Message);
                return false;
            }
        }

        /// <summary>Вернуть службу после неудачной подготовки обновления.</summary>
        private static void StartServiceAfterUpdate()
        {
            try
            {
                ServiceResult result = ServiceManager.Start();

                if (!result.Ok)
                    Log.Warn("UPD", "служба не поднялась обратно: " + result.Message);
            }
            catch (Exception ex)
            {
                Log.Warn("UPD", "запуск службы: " + ex.Message);
            }
        }

        /// <summary>
        /// Скрипт-заменщик. Ждёт нашего PID, потом копирует.
        /// Без ожидания Windows не даст перезаписать запущенный exe.
        /// </summary>
        private static string WriteReplacer(string tempDir, string extractDir, bool restartService = false)
        {
            try
            {
                string targetDir = Paths.BaseDir.TrimEnd('\\');
                int pid = Process.GetCurrentProcess().Id;
                string exePath = Application_ExecutablePath();

                string batPath = Path.Combine(tempDir, "replace.bat");

                StringBuilder bat = new StringBuilder();
                bat.AppendLine("@echo off");
                bat.AppendLine("chcp 65001 >nul");
                bat.AppendLine("setlocal");
                bat.AppendLine("title AutoZapret update");
                bat.AppendLine();
                bat.AppendLine("rem ждём, пока наш процесс завершится");
                bat.AppendLine(":wait");
                bat.AppendLine("tasklist /FI \"PID eq " + pid + "\" 2>nul | find \"" + pid + "\" >nul");
                bat.AppendLine("if not errorlevel 1 (");
                bat.AppendLine("  ping -n 2 127.0.0.1 >nul");
                bat.AppendLine("  goto wait");
                bat.AppendLine(")");
                bat.AppendLine();
                bat.AppendLine("rem на всякий случай гасим движок");
                bat.AppendLine("taskkill /IM winws.exe /F >nul 2>&1");
                bat.AppendLine("taskkill /IM winws2.exe /F >nul 2>&1");
                bat.AppendLine("ping -n 2 127.0.0.1 >nul");
                bat.AppendLine();

                // Служба запускает ТОТ ЖЕ exe, который мы сейчас заменяем.
                // Если её не остановить, xcopy упрётся в занятый файл, а
                // восстановление после «падения» начнёт драться с нами за
                // этот же файл — обновление будет циклически ломаться.
                if (restartService)
                {
                    bat.AppendLine("rem служба держала обновляемый exe — останавливаем");
                    bat.AppendLine("sc stop \"" + ServiceManager.Name + "\" >nul 2>&1");
                    bat.AppendLine("ping -n 4 127.0.0.1 >nul");
                }

                bat.AppendLine("rem копируем поверх");
                bat.AppendLine("xcopy \"" + extractDir + "\\*\" \"" + targetDir + "\\\" /E /Y /I /Q >nul");
                bat.AppendLine();

                if (restartService)
                {
                    bat.AppendLine("rem возвращаем службу — она уже на новой версии");
                    bat.AppendLine("sc start \"" + ServiceManager.Name + "\" >nul 2>&1");
                    bat.AppendLine("ping -n 2 127.0.0.1 >nul");
                }

                bat.AppendLine("rem запускаем новую версию");
                bat.AppendLine("start \"\" \"" + exePath + "\"");
                bat.AppendLine();
                bat.AppendLine("rem убираем за собой");
                bat.AppendLine("del \"%~f0\"");

                File.WriteAllText(batPath, bat.ToString(), new UTF8Encoding(false));
                return batPath;
            }
            catch (Exception ex)
            {
                Log.Error("UPD", "скрипт замены: " + ex.Message);
                return null;
            }
        }

        private static string Application_ExecutablePath()
        {
            try { return System.Windows.Forms.Application.ExecutablePath; }
            catch { return Process.GetCurrentProcess().MainModule.FileName; }
        }

        /// <summary>
        /// Скачивает checksums.txt релиза и сверяет хеш архива.
        /// Возвращает null при успехе или текстовую причину отказа.
        /// </summary>
        private string VerifyArchive(string archive, string version)
        {
            string checksumsPath = Path.Combine(Path.GetDirectoryName(archive), "checksums.txt");

            string downloadError = DownloadFile(ChecksumsUrl(version), checksumsPath);
            if (downloadError != null)
            {
                Log.Warn("UPD", "checksums.txt недоступен: " + downloadError);
                return "не удалось скачать контрольные суммы релиза — обновление отменено";
            }

            Dictionary<string, string> map;

            try
            {
                map = Checksums.Parse(File.ReadAllText(checksumsPath, Encoding.UTF8));
            }
            catch (Exception ex)
            {
                Log.Warn("UPD", "checksums.txt не разобран: " + ex.Message);
                return "файл контрольных сумм повреждён — обновление отменено";
            }

            if (map.Count == 0)
                return "в контрольных суммах нет ни одной записи — обновление отменено";

            ChecksumResult result = Checksums.Verify(archive, map, PortableZipName);

            if (!result.Ok)
            {
                Log.Error("UPD", "проверка SHA-256 не прошла: " + result.Text());
                return "проверка целостности не прошла: " + result.Text();
            }

            Log.Info("UPD", "SHA-256 архива совпал: " + result.Actual.Substring(0, 16) + "…");
            return null;
        }

        private static string DownloadFile(string url, string target)
        {
            // Архив и контрольные суммы — байты, а не текст: пишем Raw,
            // иначе перекодировка в UTF-8 испортит zip и SHA-256 не сойдётся
            // (и виноватой будет «подмена архива»).
            PinnedResult result = PinnedHttp.GetWithFallback(url, 30000, 64 * 1024 * 1024);

            if (!result.Ok)
                return "скачивание: " + result.Error;

            try
            {
                File.WriteAllBytes(target, result.Raw);
                return null;
            }
            catch (Exception ex)
            {
                return "запись файла: " + ex.Message;
            }
        }

        private static string ExtractZip(string archive, string target)
        {
            try
            {
                using (System.IO.Compression.ZipArchive zip =
                       System.IO.Compression.ZipFile.OpenRead(archive))
                {
                    foreach (System.IO.Compression.ZipArchiveEntry entry in zip.Entries)
                    {
                        if (string.IsNullOrEmpty(entry.Name)) continue;   // это каталог

                        string dest = Path.Combine(target, entry.FullName.Replace('/', '\\'));
                        string dir = Path.GetDirectoryName(dest);
                        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

                        try { entry.ExtractToFile(dest, true); }
                        catch (Exception ex) { Log.Warn("UPD", "распаковка " + entry.Name + ": " + ex.Message); }
                    }
                }

                return null;
            }
            catch (Exception ex)
            {
                return "распаковка: " + ex.Message;
            }
        }

        /// <summary>
        /// Ссылка на portable-архив релиза. Имя фиксировано в release.yml.
        /// </summary>
        public static string PortableZipUrl(string version)
        {
            return "https://github.com/" + Owner + "/" + Repo + "/releases/download/v" + version +
                   "/AutoZapret-portable.zip";
        }

        /// <summary>Имя архива в релизе. Нужно, чтобы найти его хеш в checksums.txt.</summary>
        public const string PortableZipName = "AutoZapret-portable.zip";

        /// <summary>Ссылка на файл контрольных сумм релиза.</summary>
        public static string ChecksumsUrl(string version)
        {
            return "https://github.com/" + Owner + "/" + Repo + "/releases/download/v" + version +
                   "/checksums.txt";
        }

        private void Report(string message)
        {
            Action<string> handler = Progress;
            if (handler != null) { try { handler(message); } catch { } }
        }
    }
}
