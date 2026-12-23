using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using AutoZapret.App;
using AutoZapret.Core;

namespace AutoZapret.Update
{
    /// <summary>Проверяет релиз, подготавливает пакет и передаёт замену отдельному процессу.</summary>
    public sealed class SelfUpdater
    {
        public const string Owner = "dpteam";
        public const string Repo = "AutoZapret";

        private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(1);

        private static readonly object CacheGate = new object();
        private static readonly Dictionary<string, (DateTime At, UpdateCheck Result)> Cache = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Последняя причина отказа загрузки. Живёт отдельным полем, потому что
        /// GetJson отдаёт null и по «нет сети», и по «сервер ответил 404» —
        /// а человеку нужны разные советы.
        /// </summary>
        private string LastError;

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
            lock (CacheGate)
            {
                if (!force && Cache.TryGetValue(Channel, out var cached) && DateTime.UtcNow - cached.At < CacheTtl)
                    return cached.Result;
            }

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
                tag = TryApiList();
                if (tag == null && !IsBeta) tag = TryApi();
            }

            if (tag == null)
            {
                // Текст ошибки обязан назвать, ЧТО пробовали. Иначе «нет сети»
                // отправляет человека проверять кабель, хотя сеть есть, а
                // адрес ему подменили, и мы уже пробовали и прибитый адрес,
                // и зеркало.
                check.Message = "не удалось проверить: " +
                                (string.IsNullOrEmpty(LastError) ? "нет сети или репозиторий недоступен" : LastError);
                return check;
            }

            check.Ok = true;
            check.LatestVersion = tag;
            check.Prerelease = UpdateCheck.IsPrerelease(tag);
            check.Url = "https://github.com/" + Owner + "/" + Repo + "/releases/tag/v" + tag;
            check.Message = check.HasUpdate
                ? "доступна версия " + tag + " (сейчас " + AppInfo.Version + ")"
                : "установлена последняя версия";

            lock (CacheGate) Cache[Channel] = (DateTime.UtcNow, check);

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
        /// Список релизов доступен и когда все выпуски 0.x помечены prerelease.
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

                    string tag = SanitizeTag(Json.GetString(release, "tag_name", ""), IsBeta);
                    if (tag == null) continue;

                    if (best == null || UpdateCheck.CompareReleases(tag, best) > 0) best = tag;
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
        private string GetJson(string url)
        {
            Dictionary<string, string> headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            headers["Accept"] = url.EndsWith(".atom", StringComparison.Ordinal) ? "application/atom+xml" : "application/vnd.github+json";

            // Публичные релизы доступны анонимно. Не передаём окружение разработчика в запросы обновления.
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

                    if (best == null || UpdateCheck.CompareReleases(tag, best) > 0) best = tag;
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
            if (string.IsNullOrWhiteSpace(tag)) return null;
            Match m = Regex.Match(tag.Trim(), @"^[vV]?([0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6})(-(?:alpha|beta|pre|rc)(?:\.?[0-9]{1,6})?)?$",
                RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
            if (!m.Success || (!allowPrerelease && m.Groups[2].Success)) return null;
            return m.Groups[1].Value + m.Groups[2].Value;
        }

        /// <summary>Успех означает, что проверенный пакет передан заменщику.</summary>
        public string Install(string version, Func<bool> stopEngine, System.Threading.CancellationToken token)
        {
            if (SanitizeTag(version, IsBeta) != version || string.IsNullOrEmpty(version) ||
                UpdateCheck.CompareReleases(version, AppInfo.Version) <= 0) return "Версия обновления не подходит.";
            if (!Paths.BaseDirWritable()) return "Нет прав на запись в каталог программы.";
            string work = Path.Combine(Paths.BaseDir, ".az-update-" + Guid.NewGuid().ToString("N"));
            bool stopped = false, launched = false;
            try
            {
                Directory.CreateDirectory(work);
                string archive = Path.Combine(work, "update.zip");
                Report("скачиваю " + version + "…");
                string error = DownloadFile(PortableZipUrl(version), archive);
                if (error != null) return error;
                token.ThrowIfCancellationRequested();
                Report("проверяю SHA-256 и содержимое архива…");
                error = VerifyArchive(archive, version, out string digest);
                if (error != null) return error;
                string preview = Path.Combine(work, "preview");
                PortableUpdate.Extract(archive, preview, version, token);
                Directory.Delete(preview, true);
                token.ThrowIfCancellationRequested();

                var service = ServiceManager.Query();
                if (service.StartPending || service.StopPending) return "Дождитесь завершения операции со службой.";
                if (service.Running && PortableUpdate.IsServiceFor(ServiceManager.ExePath))
                {
                    Report("останавливаю службу…");
                    var result = ServiceManager.Stop();
                    if (!result.Ok) return "Не удалось остановить службу: " + result.Message;
                    stopped = true;
                }
                Report("готовлю замену файлов…");
                if (!stopEngine()) return "Не удалось освободить файлы движка. Обновление отменено.";
                token.ThrowIfCancellationRequested();
                PortableUpdate.Launch(work, version, digest, stopped);
                launched = true;
                return null;
            }
            catch (Exception ex)
            {
                Log.Exception("UPD", "установка приложения", ex);
                return ex is InvalidDataException ? ex.Message : "Сбой подготовки обновления: " + ex.GetType().Name;
            }
            finally
            {
                if (!launched)
                {
                    if (stopped)
                    {
                        var restored = ServiceManager.Start();
                        if (!restored.Ok) Report("Не удалось вернуть службу: " + restored.Message);
                    }
                    try { Directory.Delete(work, true); } catch { }
                }
            }
        }

        /// <summary>
        /// Скачивает checksums.txt релиза и сверяет хеш архива.
        /// Возвращает null при успехе или текстовую причину отказа.
        /// </summary>
        private string VerifyArchive(string archive, string version, out string digest)
        {
            digest = null;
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

            digest = result.Actual;
            Log.Info("UPD", "SHA-256 архива совпал: " + result.Actual.Substring(0, 16) + "…");
            return null;
        }

        private static string DownloadFile(string url, string target)
        {
            // Архив и контрольные суммы — байты, а не текст: пишем Raw,
            // иначе перекодировка в UTF-8 испортит zip и SHA-256 не сойдётся
            // (и виноватой будет «подмена архива»).
            bool archive = url.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
            PinnedResult result = PinnedHttp.GetWithFallback(url, archive ? 90000 : 15000, archive ? 128 * 1024 * 1024 : 256 * 1024);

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
