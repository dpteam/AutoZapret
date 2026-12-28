using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using AutoZapret.Core;

namespace AutoZapret.Proxy
{
    /// <summary>
    /// Публичный пул доменов-прослоек Cloudflare (CfProxy).
    ///
    /// ЗАЧЕМ
    ///   Провайдер режет адреса Telegram (149.154.167.x), а Cloudflare — нет.
    ///   Публичный пул — это чужие Cloudflare Worker'ы, которые принимают
    ///   WebSocket и перекидывают его в Telegram. Пока Telegram недоступен
    ///   напрямую, этот путь работает, потому что адрес назначения другой.
    ///
    /// МЕХАНИКА (проверена вживую 26.11.2026)
    ///   Подключаемся НЕ к базовому домену, а к поддомену с номером DC:
    ///
    ///     kws2.pclead.co.uk:443  → TLS (сертификат *.pclead.co.uk, Let's Encrypt)
    ///                            → GET /apiws с Upgrade: websocket
    ///                            → HTTP/1.1 101 Switching Protocols (152 мс)
    ///
    ///   Воркер понимает, куда пересылать, по имени хоста (`kws2.` = DC 2),
    ///   поэтому query-параметры вида `?host=…&amp;port=…` НЕ нужны — это другой
    ///   протокол, чем у нашего собственного релея.
    ///
    ///   Сам базовый домен A-записи не имеет (проверено: NOERROR без A,
    ///   NS и SOA на месте) — и это не поломка: записи есть только у
    ///   `kws{dc}.`-поддоменов. Проверять надо именно поддомен.
    ///
    /// ОБФУСКАЦИЯ СПИСКА
    ///   Домены в списке замаскированы: `virkgj.com` означает `pclead.co.uk`.
    ///   Правило: если строка кончается на `.com`, каждая латинская буква
    ///   префикса сдвигается назад на число букв в префиксе, суффикс `.co.uk`.
    ///
    /// ПРИВАТНОСТЬ
    ///   Трафик идёт через чужой воркер. Содержимое зашифровано TLS до
    ///   Telegram, но владелец воркера видит, к какому DC вы идёте, сколько
    ///   передаёте и когда. Поэтому это резерв, а не основной путь, и он
    ///   отключается настройкой.
    /// </summary>
    public static class CfProxyPool
    {
        /// <summary>Откуда берём список. Тот же адрес, что в оригинале.</summary>
        public const string ListUrl =
            "https://raw.githubusercontent.com/Flowseal/tg-ws-proxy/main/.github/cfproxy-domains.txt";

        /// <summary>Сколько живёт скачанный список.</summary>
        public const int FetchTtlSec = 1800;

        /// <summary>Карантин домена после отказа.</summary>
        public const int CooldownSec = 30;

        /// <summary>Сколько доменов пробуем за одно соединение.</summary>
        public const int MaxPerPass = 3;

        /// <summary>
        /// Таймаут одной попытки. В оригинале ступенчатый (3, 3, 5, 5, 10 с);
        /// здесь проще: пул — резерв, и ждать его дольше нельзя.
        /// </summary>
        public const int ProbeTimeoutMs = 4000;

        /// <summary>Минимум доменов, чтобы считать список осмысленным.</summary>
        private const int MinValidDomains = 3;

        /// <summary>
        /// Встроенный резерв: три домена на самый первый запуск, когда ни
        /// сети до GitHub, ни кэша на диске ещё нет.
        ///
        /// Берём из того же списка, что и оригинал. Они замаскированы так же,
        /// поэтому проходят через Decode.
        /// </summary>
        private static readonly string[] FallbackEncoded =
        {
            "virkgj.com",
            "vmmzovy.com",
            "mkuosckvso.com"
        };

        // ---------------------------------------------------------------- состояние

        private static readonly object Gate = new object();

        private static List<string> _domains = new List<string>();
        private static DateTime _fetchedAt = DateTime.MinValue;

        /// <summary>
        /// Свои домены из настроек. Пробуются ПЕРЕД публичным пулом и живут
        /// отдельно от `_domains`: публичный список скачивается и заменяется
        /// целиком, а свой домен не должен исчезать вместе с обновлением.
        /// </summary>
        private static List<string> _ownDomains = new List<string>();

        private static readonly Dictionary<string, DateTime> Cooldowns =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Домен отвечал — помним, чтобы пробовать его первым.</summary>
        private static readonly Dictionary<string, DateTime> Verified =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Сколько доменов сейчас считаются рабочими.</summary>
        public static int WorkingCount
        {
            get { lock (Gate) return Verified.Count; }
        }

        /// <summary>Строка для журнала и интерфейса.</summary>
        public static string StatusText()
        {
            lock (Gate)
            {
                Prune();

                if (_domains.Count == 0)
                    return _ownDomains.Count > 0
                        ? "своих доменов " + _ownDomains.Count + ", публичный список не загружен"
                        : "список не загружен";

                string text = "доменов " + _domains.Count + ", рабочих " + Verified.Count;

                // Свои домены — отдельным числом: иначе человек, вписавший
                // свой домен, не видит его в статусе вовсе и решает, что
                // настройка не применилась.
                if (_ownDomains.Count > 0) text = "своих " + _ownDomains.Count + ", " + text;

                return text;
            }
        }

        /// <summary>Сколько доменов загружено. 0 — список не получен.</summary>
        public static int Count
        {
            get { lock (Gate) return _domains.Count; }
        }

        /// <summary>Свои домены (нормализованные), в порядке попыток.</summary>
        public static List<string> OwnDomains
        {
            get { lock (Gate) return new List<string>(_ownDomains); }
        }

        /// <summary>
        /// Задать свои домены CfProxy. Вызывается из AppHost при старте и
        /// после сохранения настроек.
        ///
        /// Нормализуем здесь, а не у вызывающего: домены приходят из разных
        /// мест, и «в настройках нормально, а в DNS уходит мусор» — ровно тот
        /// класс ошибок, который потом ищут в панели Cloudflare.
        ///
        /// Пустой список — законное значение: остаётся публичный пул.
        /// </summary>
        public static void SetOwnDomains(IEnumerable<string> domains)
        {
            List<string> normalized = Settings.NormalizeDomains(domains);

            lock (Gate)
            {
                if (SameDomains(_ownDomains, normalized)) return;
                _ownDomains = normalized;
            }

            // Не секрет: имя домена человек сам только что вписал.
            Log.Info("PROXY", "CfProxy: своих доменов " + normalized.Count);
        }

        /// <summary>Списки совпадают по порядку и содержимому (без лишних записей в журнал).</summary>
        private static bool SameDomains(List<string> a, List<string> b)
        {
            if (a == null || b == null || a.Count != b.Count) return false;

            for (int i = 0; i < a.Count; i++)
                if (!string.Equals(a[i], b[i], StringComparison.Ordinal)) return false;

            return true;
        }

        // ---------------------------------------------------------------- декодирование

        /// <summary>
        /// Декодирует строку из списка. Пустая строка — строка не домен.
        /// </summary>
        public static string Decode(string raw)
        {
            string s = (raw ?? "").Trim().ToLowerInvariant();

            if (s.Length == 0 || s.StartsWith("#", StringComparison.Ordinal)) return "";

            if (!s.EndsWith(".com", StringComparison.Ordinal)) return s;

            string prefix = s.Substring(0, s.Length - 4);

            int letters = 0;
            foreach (char c in prefix)
                if (c >= 'a' && c <= 'z') letters++;

            if (letters == 0) return s;

            StringBuilder result = new StringBuilder(prefix.Length + 6);

            foreach (char c in prefix)
            {
                if (c >= 'a' && c <= 'z')
                {
                    // сдвиг назад по кругу: +26*N перед % гарантирует
                    // положительный результат для любой буквы
                    int shifted = ((c - 'a' - letters) % 26 + 26) % 26;
                    result.Append((char)('a' + shifted));
                }
                else
                {
                    result.Append(c);
                }
            }

            result.Append(".co.uk");
            return result.ToString();
        }

        /// <summary>Разбирает текст списка: декодирует, отбрасывает мусор и дубли.</summary>
        public static List<string> Parse(string text)
        {
            List<string> result = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string line in (text ?? "").Split('\n'))
            {
                string domain = Decode(line);

                if (domain.Length == 0) continue;
                if (domain.IndexOf('.') <= 0) continue;
                if (domain.IndexOf(' ') >= 0) continue;
                if (!seen.Add(domain)) continue;

                result.Add(domain);
            }

            return result;
        }

        /// <summary>
        /// Имя хоста для подключения к DC через прослойку.
        ///
        /// Именно поддомен с номером DC: воркер определяет по нему адрес
        /// назначения. `kws2.pclead.co.uk` — это «DC 2 через pclead.co.uk».
        /// </summary>
        public static string HostFor(int dc, string baseDomain)
        {
            if (string.IsNullOrEmpty(baseDomain)) return "";

            // DC 203 ходит через WS-DC 2 — та же особенность, что и в DcTable.
            if (dc == 203) dc = 2;

            baseDomain = baseDomain.Trim().TrimEnd('.');

            // Свой шаблон с номером DC: `kws{dc}.example.com` или `proxy-{dc}.example.com`.
            // Прототип поддерживал это отдельным CloudflareDomain; у нас всё
            // в одном списке своих доменов, поэтому просто заменяем плейсхолдер.
            if (baseDomain.IndexOf("{dc}", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                string dcText = dc.ToString(System.Globalization.CultureInfo.InvariantCulture);
                baseDomain = System.Text.RegularExpressions.Regex.Replace(
                    baseDomain, "\\{dc\\}", dcText, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                return baseDomain;
            }

            return "kws" + dc + "." + baseDomain;
        }

        // ---------------------------------------------------------------- загрузка

        private static string CachePath
        {
            get { return Path.Combine(Paths.StateDir, "cfproxy-domains.cache"); }
        }

        /// <summary>
        /// Список для работы — МГНОВЕННО, без сети.
        ///
        /// Порядок: память → кэш на диске → встроенный резерв. Сеть не
        /// трогаем никогда: этот метод вызывается в пути подключения, и
        /// блокирующая загрузка (до 10 секунд) означала бы, что Telegram
        /// висит на «соединение…» ровно из-за нашего же резерва.
        ///
        /// Свежий список подтягивается отдельно, в фоне (RefreshInBackground).
        /// </summary>
        public static void EnsureLoaded()
        {
            lock (Gate)
            {
                if (_domains.Count > 0) return;
            }

            List<string> loaded = LoadCache();

            if (loaded.Count == 0) loaded = Fallback();

            lock (Gate)
            {
                if (_domains.Count == 0)
                {
                    _domains = loaded;

                    // fetched_at не ставим: значит «список ещё не обновлялся»,
                    // и фоновое обновление сработает при первой возможности.
                    _fetchedAt = DateTime.MinValue;
                }
            }

            if (loaded.Count > 0)
                Log.Info("PROXY", "CfProxy: доменов для работы " + loaded.Count +
                                  (loaded.Count == Fallback().Count ? " (встроенный резерв)" : " (из кэша)"));
        }

        /// <summary>Встроенный резерв, декодированный.</summary>
        private static List<string> Fallback()
        {
            List<string> result = new List<string>();

            foreach (string raw in FallbackEncoded)
            {
                string domain = Decode(raw);
                if (domain.Length > 0) result.Add(domain);
            }

            return result;
        }

        /// <summary>
        /// Обновить список синхронно. Только для ручной проверки: человек
        /// нажал кнопку и ждёт результат, а не «список не загружен».
        ///
        /// В пути подключения этот метод НЕ вызывать — там EnsureLoaded.
        /// </summary>
        public static void RefreshNow()
        {
            lock (Gate)
            {
                if (_refreshing) return;
                _refreshing = true;
            }

            try
            {
                List<string> fetched = FetchRemote();

                if (fetched.Count > 0)
                {
                    lock (Gate)
                    {
                        _domains = fetched;
                        _fetchedAt = DateTime.UtcNow;
                        Cooldowns.Clear();
                    }

                    Log.Info("PROXY", "CfProxy: список обновлён вручную, доменов " + fetched.Count);
                }
                else
                {
                    lock (Gate) { _fetchedAt = DateTime.UtcNow; }
                }
            }
            finally
            {
                lock (Gate) { _refreshing = false; }
            }
        }

        /// <summary>
        /// Обновить список из сети В ФОНЕ. Не блокирует вызывающего.
        ///
        /// Зачем фон: прокси нужен в сети, где GitHub может быть недоступен
        /// или медленен. Если ждать загрузку в пути подключения, каждое
        /// первое соединение платит таймаут — и это ровно та сеть, где прокси
        /// важнее всего.
        ///
        /// Одновременно идёт не больше одного обновления: иначе десять
        /// соединений запустят десять загрузок одного и того же файла.
        /// </summary>
        public static void RefreshInBackground(bool force)
        {
            lock (Gate)
            {
                if (_refreshing) return;

                bool fresh = _fetchedAt != DateTime.MinValue &&
                             (DateTime.UtcNow - _fetchedAt).TotalSeconds < FetchTtlSec;

                if (fresh && !force) return;

                _refreshing = true;
            }

            System.Threading.Thread thread = new System.Threading.Thread(delegate()
            {
                try
                {
                    List<string> fetched = FetchRemote();

                    if (fetched.Count > 0)
                    {
                        lock (Gate)
                        {
                            _domains = fetched;
                            _fetchedAt = DateTime.UtcNow;

                            // Список сменился — старые пометки о доменах,
                            // которых больше нет, только мешают.
                            Cooldowns.Clear();
                        }

                        Log.Info("PROXY", "CfProxy: список обновлён, доменов " + fetched.Count);
                    }
                    else
                    {
                        // Не сбрасываем fetched_at: иначе следующее соединение
                        // снова полезет в сеть и снова будет ждать.
                        lock (Gate) { _fetchedAt = DateTime.UtcNow; }

                        Log.Debug("PROXY", "CfProxy: обновление не удалось, работаю с тем, что есть");
                    }
                }
                catch (Exception ex)
                {
                    Log.Debug("PROXY", "CfProxy: фоновое обновление: " + ex.Message);
                }
                finally
                {
                    lock (Gate) { _refreshing = false; }
                }
            });

            thread.IsBackground = true;
            thread.Name = "cfproxy-refresh";
            thread.Start();
        }

        private static bool _refreshing;

        private static List<string> FetchRemote()
        {
            try
            {
                // PinnedHttp, а не HttpClient: на линии с подменой DNS системный
                // резолв может указать в чужой адрес, и «список не получен»
                // означало бы не «GitHub недоступен», а «нам подменили ответ».
                //
                // ВАЖНО: этот метод вызывается ТОЛЬКО из RefreshInBackground
                // (фоновый поток) и из RefreshNow (человек нажал кнопку).
                // EnsureLoaded — путь подключения Telegram — сеть не трогает
                // вовсе, и правка этого не меняет.
                //
                // Nonce в адресе: Cloudflare кэширует по URL, и без него можно
                // получить старый список из кэша CDN. Mirrors() переносит query
                // в зеркало, поэтому nonce работает и там.
                string url = ListUrl + "?" + Guid.NewGuid().ToString("N").Substring(0, 8);

                PinnedResult result = PinnedHttp.GetWithFallback(url, 10000, 1024 * 1024);

                if (!result.Ok)
                {
                    Log.Debug("PROXY", "CfProxy: список из сети не получен (" + result.Error + ")");
                    return new List<string>();
                }

                string text = result.Body;
                List<string> domains = Parse(text);

                if (domains.Count < MinValidDomains)
                {
                    Log.Warn("PROXY", "CfProxy: в списке всего " + domains.Count +
                                      " доменов — не доверяю");
                    return new List<string>();
                }

                Log.Debug("PROXY", "CfProxy: список получен " + result.Via);
                SaveCache(text);
                return domains;
            }
            catch (Exception ex)
            {
                Log.Debug("PROXY", "CfProxy: список из сети не получен (" + ex.Message + ")");
                return new List<string>();
            }
        }

        private static void SaveCache(string text)
        {
            try
            {
                Directory.CreateDirectory(Paths.StateDir);
                AtomicFile.WriteAllText(CachePath, text);
            }
            catch (Exception ex)
            {
                Log.Debug("PROXY", "CfProxy: кэш не записан (" + ex.Message + ")");
            }
        }

        private static List<string> LoadCache()
        {
            try
            {
                string text = AtomicFile.ReadAllTextOrNull(CachePath);
                if (text == null) return new List<string>();

                List<string> domains = Parse(text);

                if (domains.Count > 0)
                    Log.Info("PROXY", "CfProxy: список из кэша, доменов " + domains.Count);

                return domains;
            }
            catch
            {
                return new List<string>();
            }
        }

        // ---------------------------------------------------------------- выбор

        /// <summary>
        /// Домены для очередной попытки: проверенные первыми, затем остальные.
        /// Карантинные пропускаем.
        ///
        /// Пустой список — нормальный ответ: значит пробовать нечего прямо
        /// сейчас, и вызывающий скажет это честно, а не будет ждать таймаутов.
        /// </summary>
        public static List<string> Routes(int dc, int limit, bool isMedia = false)
        {
            List<string> own;
            List<string> snapshot;

            lock (Gate)
            {
                own = new List<string>(_ownDomains);
                snapshot = new List<string>(_domains);
            }

            // Пусто и там, и там — пробовать нечего прямо сейчас.
            //
            // Но «пусто» больше не значит «пул мёртв»: свои домены живут
            // отдельно от скачанного списка, поэтому человек со своим доменом
            // работает даже тогда, когда публичный список не получен вовсе.
            if (own.Count == 0 && snapshot.Count == 0) return new List<string>();

            List<string> result = new List<string>();
            DateTime now = DateTime.UtcNow;

            HashSet<string> ownSet = new HashSet<string>(own, StringComparer.OrdinalIgnoreCase);
            List<string> ownHosts = new List<string>();

            lock (Gate)
            {
                Prune();

                // 1) Свои домены — ВСЕГДА первыми.
                //
                // Смысл своего домена именно в том, чтобы не ходить через
                // чужой воркер. В общем списке публичный домен, уже помеченный
                // рабочим, выигрывал бы у своего по одному факту «отвечал
                // раньше» — и человек платил бы за домен, продолжая ходить
                // через чужой воркер. Карантин уважаем: отказавший свой домен
                // не должен съедать весь проход.
                foreach (string domain in own)
                {
                    string host = HostFor(dc, domain);
                    if (IsHostCoolingLocked(dc, isMedia, domain, host, now)) continue;

                    result.Add(host);
                    ownHosts.Add(host);
                }

                // 2) Проверенные рабочие — следующими: они уже отвечали.
                foreach (string domain in snapshot)
                {
                    // Свой домен мог оказаться и в публичном списке — второй
                    // раз в проход его не ставим, иначе одна и та же попытка
                    // займёт два места из трёх.
                    if (ownSet.Contains(domain)) continue;

                    string host = HostFor(dc, domain);
                    if (IsHostCoolingLocked(dc, isMedia, domain, host, now)) continue;

                    if (Verified.ContainsKey(domain))
                        result.Add(host);
                }

                // 3) Остальные — если ещё есть место в проходе.
                foreach (string domain in snapshot)
                {
                    if (limit > 0 && result.Count >= limit) break;
                    if (ownSet.Contains(domain)) continue;
                    if (Verified.ContainsKey(domain)) continue;

                    string host = HostFor(dc, domain);
                    if (IsHostCoolingLocked(dc, isMedia, domain, host, now)) continue;

                    result.Add(host);
                }
            }

            // Предпочтительный маршрут из прошлого запуска поднимаем первым
            // ВНУТРИ своей группы: свои домены остаются выше публичных.
            // Это делаем ДО обрезки по limit, иначе запомненный хост мог бы
            // не попасть в первые MaxPerPass.
            string preferred = ProxyRouteBook.GetPreferred(dc, isMedia);
            if (!string.IsNullOrEmpty(preferred) &&
                (preferred.StartsWith("front:", StringComparison.Ordinal) ||
                 preferred.StartsWith("front80:", StringComparison.Ordinal)))
            {
                string preferredHost = ProxyRouteBook.PreferredRouteHost(preferred);
                int index = result.FindIndex(h => string.Equals(h, preferredHost, StringComparison.OrdinalIgnoreCase));

                if (index > 0)
                {
                    bool preferredIsOwn = ownHosts.Exists(h =>
                        string.Equals(h, preferredHost, StringComparison.OrdinalIgnoreCase));

                    int groupStart = 0;

                    if (!preferredIsOwn)
                    {
                        while (groupStart < result.Count &&
                               ownHosts.Exists(h => string.Equals(h, result[groupStart], StringComparison.OrdinalIgnoreCase)))
                            groupStart++;
                    }

                    if (groupStart < index)
                    {
                        string host = result[index];
                        result.RemoveAt(index);
                        result.Insert(groupStart, host);
                    }
                }
            }

            if (limit > 0 && result.Count > limit) result = result.GetRange(0, limit);

            return result;
        }

        private static bool IsHostCoolingLocked(int dc, bool isMedia, string domain, string host, DateTime now)
        {
            DateTime until;
            if (Cooldowns.TryGetValue(domain, out until) && until > now) return true;

            return ProxyRouteBook.IsCooling(dc, isMedia, ProxyRouteBook.FrontRoute(host, 443)) ||
                   ProxyRouteBook.IsCooling(dc, isMedia, ProxyRouteBook.FrontRoute(host, 80));
        }

        /// <summary>Домен ответил — запоминаем и снимаем карантин.</summary>
        public static void MarkGood(string domain)
        {
            if (string.IsNullOrEmpty(domain)) return;

            lock (Gate)
            {
                Verified[domain] = DateTime.UtcNow;
                Cooldowns.Remove(domain);
            }
        }

        /// <summary>Домен ответил через конкретный маршрут (DC/медиа, хост и порт).</summary>
        public static void MarkGood(int dc, bool isMedia, string host, string baseDomain, int port)
        {
            if (string.IsNullOrEmpty(baseDomain)) baseDomain = host;
            MarkGood(baseDomain);

            PortPlan.Remember(port);

            string routeKey = ProxyRouteBook.FrontRoute(host, port);
            ProxyRouteBook.SetPreferred(dc, isMedia, routeKey);
            ProxyRouteBook.ClearCooldown(dc, isMedia, ProxyRouteBook.FrontRoute(host, 443));
            ProxyRouteBook.ClearCooldown(dc, isMedia, ProxyRouteBook.FrontRoute(host, 80));
        }

        /// <summary>Домен отказал — в карантин на 30 секунд.</summary>
        public static void MarkBad(string domain)
        {
            if (string.IsNullOrEmpty(domain)) return;

            lock (Gate)
            {
                Cooldowns[domain] = DateTime.UtcNow.AddSeconds(CooldownSec);
                Verified.Remove(domain);
            }
        }

        /// <summary>Домен отказал на конкретном маршруте: карантин ещё и в постоянной памяти.</summary>
        public static void MarkBad(int dc, bool isMedia, string host, string baseDomain)
        {
            if (string.IsNullOrEmpty(baseDomain)) baseDomain = host;
            MarkBad(baseDomain);

            string routeKey = ProxyRouteBook.FrontRoute(host, 443);
            ProxyRouteBook.SetCooldown(dc, isMedia, routeKey, CooldownSec);
            ProxyRouteBook.SetCooldown(dc, isMedia, ProxyRouteBook.FrontRoute(host, 80), CooldownSec);
            ProxyRouteBook.ClearPreferredIf(dc, isMedia, routeKey);
            ProxyRouteBook.ClearPreferredIf(dc, isMedia, ProxyRouteBook.FrontRoute(host, 80));
        }

        /// <summary>Забыть всё: смена сети, ручная проверка, остановка прокси.</summary>
        public static void Reset()
        {
            lock (Gate)
            {
                Cooldowns.Clear();
                Verified.Clear();
            }

            // Память о рабочем порте — свойство ПРОШЛОЙ сети: там резали 443,
            // здесь он может работать, и начинать с 80 без причины незачем.
            PortPlan.Reset();
        }

        /// <summary>
        /// Проверить весь список прямо сейчас.
        ///
        /// Проверяем НЕ TCP, а настоящий WS-апгрейд: домен может принимать
        /// соединение и не быть прослойкой (тогда апгрейд вернёт не 101).
        /// </summary>
        public static string VerifyAll(int dc, int timeoutMs)
        {
            EnsureLoaded();

            // Ручная проверка — единственное место, где загрузку ждём
            // синхронно: человек нажал кнопку и должен увидеть свежий
            // список, а не «список не загружен».
            RefreshNow();

            List<string> own;
            List<string> snapshot;

            lock (Gate)
            {
                own = new List<string>(_ownDomains);
                snapshot = new List<string>(_domains);
            }

            if (own.Count == 0 && snapshot.Count == 0) return "список не загружен";

            int aliveOwn = 0;
            int alivePublic = 0;

            // 443 отказал хотя бы раз в этом проходе — дальше начинаем с 80.
            // Иначе проверка 20 доменов стоила бы 20 × 4 с на заведомо
            // бесполезные попытки по заблокированному порту.
            bool httpsFailed = false;

            // Свои домены проверяем ПЕРВЫМИ и называем их отдельно.
            //
            // Без этого кнопка «проверить пул» отвечала «публичный пул
            // недоступен» человеку, у которого свой домен работает: он платил
            // за домен именно потому, что публичный недоступен, и получал
            // подтверждение поломки вместо подтверждения работы.
            foreach (string domain in own)
            {
                int port;

                if (ProbeWs(HostFor(dc, domain), timeoutMs, out port, httpsFailed))
                {
                    MarkGood(domain);
                    aliveOwn++;
                }
                else
                {
                    MarkBad(domain);
                    httpsFailed = true;
                }
            }

            foreach (string domain in snapshot)
            {
                int port;

                if (ProbeWs(HostFor(dc, domain), timeoutMs, out port, httpsFailed))
                {
                    MarkGood(domain);
                    alivePublic++;
                }
                else
                {
                    MarkBad(domain);
                    httpsFailed = true;
                }
            }

            Log.Info("PROXY", "CfProxy: проверено своих " + own.Count + ", рабочих " + aliveOwn +
                              "; публичных " + snapshot.Count + ", рабочих " + alivePublic);

            if (own.Count > 0)
            {
                string text = "свои домены: рабочих " + aliveOwn + " из " + own.Count;

                if (snapshot.Count > 0)
                    text += ", публичный пул: " + alivePublic + " из " + snapshot.Count;

                return text;
            }

            return alivePublic == 0
                ? "публичный пул недоступен: проверено " + snapshot.Count + ", ни один не ответил"
                : "публичный пул: рабочих " + alivePublic + " из " + snapshot.Count;
        }

        /// <summary>
        /// Проверка: WS-апгрейд на /apiws. true — домен действительно прослойка
        /// и пускает.
        ///
        /// Портов два, и это не «на всякий случай». Замер 30.11.2026: на 443
        /// тот же домен отдаёт таймаут (8016 мс), а на 80 — 101 Switching
        /// Protocols за 97 мс. Проверка только по 443 объявляла рабочий домен
        /// мёртвым, и человек видел «пул недоступен» при живом резерве.
        ///
        /// На 443 сертификат проверяем как у релея (валидная цепочка, имя
        /// любое): это сертификат Cloudflare для домена прослойки, а не
        /// Telegram. На 80 TLS нет вовсе, проверять нечего.
        /// </summary>
        public static bool ProbeWs(string host, int timeoutMs)
        {
            int port;
            return ProbeWs(host, timeoutMs, out port, false);
        }

        /// <summary>
        /// То же, но сообщает порт, который ответил (0 — не ответил никто).
        /// `httpsFailed` — в этом проходе 443 уже отказал, начинаем с 80.
        /// </summary>
        public static bool ProbeWs(string host, int timeoutMs, out int port, bool httpsFailed)
        {
            port = 0;

            if (string.IsNullOrEmpty(host)) return false;

            foreach (int candidate in PortPlan.Attempts(
                         httpsFailed ? PortPlan.Plain : PortPlan.Remembered()))
            {
                if (!ProbeWsPort(host, candidate, timeoutMs)) continue;

                PortPlan.Remember(candidate);
                port = candidate;
                return true;
            }

            return false;
        }

        private static bool ProbeWsPort(string host, int port, int timeoutMs)
        {
            TcpClient client = null;

            try
            {
                client = new TcpClient();
                client.NoDelay = true;

                IAsyncResult ar = client.BeginConnect(host, port, null, null);

                if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) return false;

                client.EndConnect(ar);

                Stream stream = client.GetStream();

                // На 80 TLS не поднимаем: там его нет.
                if (PortPlan.UsesTls(port))
                {
                    System.Net.Security.SslStream ssl =
                        new System.Net.Security.SslStream(stream, false, GatewayCheck.ValidateRelay);

                    ssl.AuthenticateAsClient(host);
                    stream = ssl;
                }

                string error;
                WsClient ws = WsClient.Connect(stream, host, DcTable.WsPath, timeoutMs, out error);

                if (ws == null) return false;

                ws.Close();
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (client != null) { try { client.Close(); } catch { } }
            }
        }

        // ---------------------------------------------------------------- уборка

        private static void Prune()
        {
            DateTime now = DateTime.UtcNow;

            List<string> expired = new List<string>();

            foreach (KeyValuePair<string, DateTime> pair in Cooldowns)
                if (pair.Value <= now) expired.Add(pair.Key);

            foreach (string domain in expired) Cooldowns.Remove(domain);

            if (Cooldowns.Count > 256) Cooldowns.Clear();
        }
    }
}
