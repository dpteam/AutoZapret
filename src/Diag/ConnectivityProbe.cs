using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AutoZapret.Core;

namespace AutoZapret.Diag
{
    public sealed class ProbeTarget
    {
        public string Name = "";
        public string Url = "";
        public bool Critical;   // без него результат считается провальным

        /// <summary>
        /// Каким движком лечится: "zapret" или "proxy".
        /// Telegram по HTTPS не пробивается ни одной desync-стратегией —
        /// ему нужен WS-прокси. Без этого разделения он портит рейтинг:
        /// все стратегии выглядят как «4/5», хотя пробивают всё, что могут.
        /// </summary>
        public string Engine = "zapret";

        public ProbeTarget(string name, string url, bool critical = false, string engine = "zapret")
        {
            Name = name;
            Url = url;
            Critical = critical;
            Engine = engine;
        }
    }

    /// <summary>
    /// Вердикт по HTTP-ответу.
    ///
    /// Раньше правило было одно — «2xx–4xx = сервер ответил» — и оно врало в двух
    /// местах. `451 Unavailable For Legal Reasons` попадал в «успех», хотя это
    /// блокировка по требованию закона: провайдер отдал заглушку, и обход тут ни
    /// при чём. А редирект на чужой домен выглядел как обычный `301`, хотя именно
    /// так провайдер уводит человека на свою страницу-заглушку.
    /// </summary>
    public enum HttpVerdict
    {
        Ok,               // сервер ответил по существу (в том числе 404 на корне CDN)
        Blocked,          // 451: доступ закрыт по требованию закона
        RedirectSuspect,  // 3xx на чужой домен: вероятна заглушка провайдера
        ServerError       // 5xx (или ответа не было вовсе): виноват не обход
    }

    public sealed class ProbeResult
    {
        public string Name = "";
        public bool Ok;
        public int Status;
        public int ElapsedMs;

        /// <summary>Сколько байт тела реально пришло (curl: %{size_download}).</summary>
        public long Size;

        /// <summary>
        /// Сервер ответил (заголовки и статус есть), но тело оборвалось.
        ///
        /// Отдельный признак, а не просто «не ok»: обрезка на 16–20 КБ — это
        /// подпись DPI, и по ней один адрес из двух дальше не проверяют, а
        /// человеку в отчёте нужно сказать «ответ обрезан», а не «нет ответа».
        /// </summary>
        public bool Truncated;

        /// <summary>Вердикт по HTTP-ответу: 451, редирект на чужой домен, 5xx.</summary>
        public HttpVerdict Verdict = HttpVerdict.Ok;

        /// <summary>
        /// Блокировка по требованию закона (HTTP 451).
        ///
        /// Отдельный признак, а не просто «не ok»: такая цель не лечится ни одной
        /// desync-стратегией, и человеку надо сказать «это закон, а не DPI»,
        /// иначе он будет перебирать стратегии до утра.
        /// </summary>
        public bool Blocked { get { return Verdict == HttpVerdict.Blocked; } }

        /// <summary>Редирект на чужой домен: похоже на подмену ответа провайдером.</summary>
        public bool RedirectSuspect { get { return Verdict == HttpVerdict.RedirectSuspect; } }

        /// <summary>Куда вёл подозрительный редирект (для отчёта).</summary>
        public string RedirectTo = "";

        /// <summary>Короткая причина отказа: «таймаут», «DNS», «TLS», «сброс».</summary>
        public string Error = "";

        public string ToLine()
        {
            if (Ok) return Name + ": ok " + Status + " " + ElapsedMs + "ms";
            return Name + ": FAIL " + (Error.Length > 0 ? Error : "status " + Status);
        }
    }

    public sealed class ProbeReport
    {
        public List<ProbeResult> Results = new List<ProbeResult>();
        public int OkCount;
        public int Total;
        public int AvgMs;

        public double SuccessRate { get { return Total == 0 ? 0 : (double)OkCount / Total; } }

        public bool AnyCriticalFailed
        {
            get
            {
                foreach (ProbeResult r in Results)
                    if (!r.Ok && r.Name.Length > 0) return true;
                return false;
            }
        }

        public string Summary()
        {
            return OkCount + "/" + Total + " (" + (int)(SuccessRate * 100) + "%) " + AvgMs + "ms";
        }

        /// <summary>
        /// Одной строкой: почему провалились. «0/4» без причины ничего не объясняет,
        /// а «0/4 — таймаут ×4» сразу говорит, что дело не в стратегии, а в сети/DNS.
        /// </summary>
        public string FailureSummary()
        {
            if (OkCount >= Total) return "";

            Dictionary<string, int> byReason = new Dictionary<string, int>(StringComparer.Ordinal);

            foreach (ProbeResult r in Results)
            {
                if (r.Ok) continue;

                // Обрезка группируется по причине, а не по числу байт: иначе
                // «ответ обрезан (16384 байт) ×1, ответ обрезан (17250 байт) ×1»
                // выглядит как две разные проблемы, хотя это одна и та же.
                string reason = r.Truncated
                    ? "ответ обрезан"
                    : (string.IsNullOrEmpty(r.Error) ? "нет ответа" : r.Error);

                int n;
                if (!byReason.TryGetValue(reason, out n)) n = 0;
                byReason[reason] = n + 1;
            }

            List<string> parts = new List<string>();
            foreach (KeyValuePair<string, int> kv in byReason)
                parts.Add(kv.Value > 1 ? kv.Key + " ×" + kv.Value : kv.Key);

            return string.Join(", ", parts.ToArray());
        }
    }

    /// <summary>
    /// Проверка доступности целей.
    ///
    /// Приоритет — curl.exe: он есть в Windows 10 1803+, умеет -4 (только IPv4)
    /// и не страдает от .NET-предпочтения IPv6, из-за которого Invoke-WebRequest
    /// падает там, где браузер открывает сайт.
    ///
    /// Важно: успех = код 2xx-4xx И дочитанное тело, И ответ пришёл по существу.
    /// 404 на корне CDN — это нормально (сервер ответил), а вот таймаут/000 — это
    /// блокировка. Обрезанный ответ (curl 18 при http_code 200) успехом НЕ считается:
    /// сервер ответил заголовками, но страница не догрузилась — снаружи это
    /// «перебор сказал 6/6, поставил — видео не играет».
    ///
    /// Отдельно не успех: `451` (блокировка по закону) и редирект на чужой домен
    /// (так провайдер уводит на страницу-заглушку). Правило — в чистой функции
    /// <see cref="JudgeHttp"/>.
    /// </summary>
    public sealed class ConnectivityProbe
    {
        private static readonly HttpClient Http = CreateClient();

        /// <summary>Цели по умолчанию: то, что чаще всего блокируют.</summary>
        public static List<ProbeTarget> DefaultTargets()
        {
            return new List<ProbeTarget>
            {
                new ProbeTarget("youtube",  "https://www.youtube.com", true),
                new ProbeTarget("ytimg",    "https://i.ytimg.com"),
                new ProbeTarget("discord",  "https://discord.com", true),
                new ProbeTarget("discord-cdn", "https://cdn.discordapp.com"),
                new ProbeTarget("discord-media", "https://media.discordapp.net"),
                new ProbeTarget("discord-ext-1", "https://images-ext-1.discordapp.net"),
                new ProbeTarget("discord-ext-2", "https://images-ext-2.discordapp.net"),
                new ProbeTarget("google",   "https://www.google.com"),
                new ProbeTarget("twitch",   "https://www.twitch.tv"),

                // Telegram по HTTPS не лечится desync: нужен WS-прокси (P6).
                // Держим отдельно, чтобы не портить рейтинг стратегий zapret.
                new ProbeTarget("telegram", "https://web.telegram.org", false, "proxy")
            };
        }

        /// <summary>Только цели, которые имеет смысл пробивать zapret'ом.</summary>
        public static List<ProbeTarget> ZapretTargets()
        {
            List<ProbeTarget> result = new List<ProbeTarget>();
            foreach (ProbeTarget t in DefaultTargets())
                if (t.Engine == "zapret") result.Add(t);
            return result;
        }

        public ProbeReport CheckAll(List<ProbeTarget> targets, int timeoutSec = 10, int parallel = 4,
                                    CancellationToken cancel = default(CancellationToken))
        {
            ProbeReport report = new ProbeReport();
            report.Total = targets.Count;

            object gate = new object();
            int done = 0;
            List<Task> tasks = new List<Task>();

            using (SemaphoreSlim limiter = new SemaphoreSlim(parallel))
            {
                foreach (ProbeTarget target in targets)
                {
                    ProbeTarget t = target;
                    tasks.Add(Task.Run(() =>
                    {
                        limiter.Wait();
                        try
                        {
                            // отмена до старта пробы: не тратим 10 секунд впустую
                            if (cancel.IsCancellationRequested) return;

                            ProbeResult r = CheckOne(t, timeoutSec);
                            lock (gate)
                            {
                                report.Results.Add(r);
                                if (r.Ok) report.OkCount++;
                                done++;
                            }
                        }
                        finally { limiter.Release(); }
                    }));
                }
                Task.WaitAll(tasks.ToArray());
            }

            int sum = 0, n = 0;
            foreach (ProbeResult r in report.Results)
                if (r.Ok) { sum += r.ElapsedMs; n++; }
            report.AvgMs = n == 0 ? 0 : sum / n;

            return report;
        }

        public ProbeResult CheckOne(ProbeTarget target, int timeoutSec = 10)
        {
            ProbeResult result = new ProbeResult { Name = target.Name };

            if (HasCurl()) return CheckWithCurl(target, timeoutSec);
            return CheckWithHttp(target, timeoutSec);
        }

        // ------------------------------------------------------------------ curl

        /// <summary>
        /// Имя исполняемого файла curl на этой платформе.
        ///
        /// На Windows — `curl.exe`, на Linux — `curl`. Захардкоженный `curl.exe`
        /// на Linux не находится никогда, и проверка молча уходила в HttpClient:
        /// без `--resolve` (то есть без проверки конкретного адреса) и с именами
        /// исключений вместо причин.
        /// </summary>
        private static string CurlExe
        {
            get { return OperatingSystem.IsWindows() ? "curl.exe" : "curl"; }
        }

        private static bool? _hasCurl;

        /// <summary>
        /// Есть ли curl. Проверяем запуском, а не `where`:
        ///
        ///   * `where` — команда Windows, на Linux её нет, и проверка всегда
        ///     отвечала «нет», хотя curl есть в любом Debian;
        ///   * результат кешируется: при переборе 141 стратегии по 7 целей это
        ///     987 запусков, и каждый лишний процесс — это время впустую.
        /// </summary>
        private static bool HasCurl()
        {
            if (_hasCurl.HasValue) return _hasCurl.Value;

            bool found = false;

            try
            {
                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = CurlExe,
                    Arguments = "--version",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using (Process p = Process.Start(psi))
                {
                    if (p != null)
                    {
                        p.WaitForExit(3000);
                        found = p.HasExited && p.ExitCode == 0;
                    }
                }
            }
            catch { found = false; }

            _hasCurl = found;
            return found;
        }

        private static ProbeResult CheckWithCurl(ProbeTarget target, int timeoutSec)
        {
            string host = SafeHost(target.Url);

            List<IPAddress> addresses = new List<IPAddress>();

            if (host.Length > 0)
            {
                try { addresses = Resolver.Resolve(host).Addresses; }
                catch { }
            }

            // Без адресов (нет DoH и нет системного DNS) — пусть curl решает сам
            if (addresses.Count == 0) return Name(RunCurl(target.Url, host, null, timeoutSec), target.Name);

            ProbeResult first = null;

            // Google/Discord отдают по 8 адресов, и часть может быть зарезана по IP.
            // Проверяем до двух: «TLS» значит, что пакеты дошли и DPI ответил —
            // второй адрес ничего не изменит, а два таймаута подряд стоят времени.
            int tried = 0;

            foreach (IPAddress ip in addresses)
            {
                if (tried++ >= 2) break;

                ProbeResult r = Name(RunCurl(target.Url, host, ip, timeoutSec), target.Name);

                if (r.Ok) return r;
                if (first == null) first = r;

                // Обрезка — тоже подпись DPI: пакеты дошли, обход не сработал.
                // Второй адрес ничего не изменит, а два таймаута подряд стоят времени.
                bool dpi = r.Truncated ||
                           r.Error == "TLS" || r.Error == "сброс" ||
                           r.Error == "сертификат" || r.Error == "пустой ответ";

                if (dpi) return r;
            }

            return first;
        }

        /// <summary>
        /// Имя цели обязательно: по нему базовая линия и подбор понимают, что
        /// именно заблокировано. Без него в baseline.json попадали пустые строки
        /// и «заблокировано: , , , , ,» — а подбор терял список целей.
        /// </summary>
        private static ProbeResult Name(ProbeResult result, string name)
        {
            if (result != null) result.Name = name;
            return result;
        }

        private static string SafeHost(string url)
        {
            try { return new Uri(url).Host; }
            catch { return ""; }
        }

        /// <summary>Один прогон curl: адрес прибит через --resolve, если он известен.</summary>
        private static ProbeResult RunCurl(string url, string host, IPAddress ip, int timeoutSec)
        {
            ProbeResult result = new ProbeResult { Name = "" };
            Stopwatch sw = Stopwatch.StartNew();

            try
            {
                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = CurlExe,
                    // -4: только IPv4. Без этого на машинах с «мёртвым» IPv6
                    // все проверки падают, хотя браузер открывает сайт.
                    // errormsg + код возврата: «none соединения» не говорит ничего,
                    // а «DNS» / «таймаут» / «TLS» сразу ведут к причине.
                    // --resolve + --noproxy: адрес берём из DoH, а не из системного
                    // DNS (его могут подменять), и не идём в случайный прокси из
                    // переменных окружения. Проверяем DPI, а не чужую заглушку.
                    Arguments = CurlArguments(url, host, ip, timeoutSec),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using (Process p = Process.Start(psi))
                {
                    string stdout = p.StandardOutput.ReadToEnd();
                    p.StandardError.ReadToEnd();
                    p.WaitForExit(timeoutSec * 1000 + 2000);

                    sw.Stop();
                    result.ElapsedMs = (int)sw.ElapsedMilliseconds;

                    // Порядок полей задаётся в CurlArguments: код|время|байты|редирект|ошибка.
                    string[] parts = stdout.Trim().Split('|');
                    int status = 0;
                    long size = 0;

                    if (parts.Length > 0) int.TryParse(parts[0], out status);
                    if (parts.Length > 2)
                        long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out size);

                    result.Status = status;
                    result.Size = size;

                    // redirect_url — куда вёл бы редирект (curl его не выполняет без -L).
                    // По нему видно заглушку провайдера: 301 на чужой домен — это не
                    // «сервер ответил», а подмена ответа.
                    string location = parts.Length > 3 ? parts[3].Trim() : "";

                    // errormsg — последнее поле, поэтому склеиваем остаток:
                    // сообщение curl само может содержать '|'.
                    string detail = parts.Length > 4
                        ? string.Join("|", parts, 4, parts.Length - 4).Trim()
                        : "";

                    int exit = SafeExitCode(p);

                    // 18 = CURLE_PARTIAL_FILE: заголовки пришли (http_code 200),
                    // а тело оборвалось. Раньше читался только http_code, и такая
                    // стратегия считалась рабочей — перебор говорил «6/6»,
                    // а у человека не грузилось видео.
                    result.Truncated = IsTruncated(exit, status, size);

                    result.Verdict = JudgeHttp(status, location, host);
                    result.RedirectTo = result.RedirectSuspect ? LocationHost(location) : "";

                    // Успех — только если сходится всё: тело дочитано и по ответу
                    // нет признаков блокировки (451 / заглушка на чужом домене).
                    result.Ok = IsSuccess(exit, status, size) && result.Verdict == HttpVerdict.Ok;

                    if (!result.Ok)
                    {
                        if (result.Truncated)
                            result.Error = TruncationText(size);
                        else if (result.Verdict == HttpVerdict.Blocked)
                            result.Error = BlockedText();
                        else if (result.Verdict == HttpVerdict.RedirectSuspect)
                            result.Error = RedirectSuspectText(result.RedirectTo);
                        else if (status == 0)
                            result.Error = CurlReason(exit, detail);
                        else
                            result.Error = "HTTP " + status;
                    }

                    return result;
                }
            }
            catch (Exception ex)
            {
                sw.Stop();
                result.ElapsedMs = (int)sw.ElapsedMilliseconds;
                result.Ok = false;
                result.Error = ex.Message;
                return result;
            }
        }

        /// <summary>
        /// Аргументы curl. Адрес берём из нашего резолвера (DoH), а не из системного
        /// DNS: если провайдер подменяет DNS, curl придёт на заглушку и «0/4»
        /// будет означать подмену, а не сломанный обход. `--resolve` подставляет
        /// адрес, оставляя правильный SNI и Host.
        /// </summary>
        private static string CurlArguments(string url, string host, IPAddress ip, int timeoutSec)
        {
            // size_download нужен, чтобы отличить «тело оборвалось» (curl 18)
            // от «сервер ответил пустым телом» и назвать реальное число байт.
            // redirect_url — куда вёл бы редирект: по нему ловится заглушка
            // провайдера (301 на чужой домен). Порядок полей разбирается в
            // RunCurl по индексам — менять его можно только вместе с разбором.
            string common = "-4 -s -o NUL --noproxy \"*\" --max-time " + timeoutSec +
                            " -w \"%{http_code}|%{time_total}|%{size_download}|%{redirect_url}|%{errormsg}\"";

            if (!string.IsNullOrEmpty(host) && ip != null)
                return common + " --resolve \"" + host + ":443:" + ip + "\" \"" + url + "\"";

            return common + " \"" + url + "\"";
        }

        /// <summary>
        /// Код возврата curl после WaitForExit. В net48 нет свойства ExitCode
        /// до завершения процесса, поэтому берём безопасно.
        /// </summary>
        private static int SafeExitCode(Process p)
        {
            try { return p.HasExited ? p.ExitCode : -1; }
            catch { return -1; }
        }

        /// <summary>
        /// Причина отказа по коду возврата curl. Разница принципиальна:
        /// «DNS» значит «стратегия тут вообще ни при чём», а «TLS» — что пакеты
        /// дошли и обход не сработал. Раньше оба случая выглядели как
        /// «нет соединения», и разобраться было невозможно.
        /// </summary>
        private static string CurlReason(int exitCode, string detail)
        {
            switch (exitCode)
            {
                case 6: return "DNS";
                case 7: return "нет подключения";
                case 18: return "ответ обрезан";
                case 28: return "таймаут";
                case 35: return "TLS";
                case 52: return "пустой ответ";
                case 55: return "отправка";
                case 56: return "сброс";
                case 60: return "сертификат";
                case 92: return "HTTP/2";
            }

            if (!string.IsNullOrEmpty(detail)) return detail;
            return exitCode < 0 ? "нет ответа" : "curl " + exitCode;
        }

        /// <summary>
        /// Ответ обрезан? Чистая функция — её проверяет selftest на
        /// подготовленных числах, а не на живой сети (сегодня она может
        /// не обрезать, и тогда проверка ничего не докажет).
        ///
        /// curl с кодом 18 (CURLE_PARTIAL_FILE) означает: заголовки дошли
        /// (http_code при этом печатается 200), а тело оборвалось. Раньше
        /// читался только http_code, и такая стратегия объявлялась рабочей.
        ///
        /// Смотрим именно на код возврата, а не на размер: `204 No Content`
        /// и ответ на `HEAD` дают size_download = 0 законно, и «ноль байт»
        /// обрезкой не является. status в решении участвует только чтобы не
        /// переименовать в «обрезку» случай, когда заголовков не было вовсе:
        /// там причина из CurlReason точнее.
        /// </summary>
        public static bool IsTruncated(int exitCode, int status, long size)
        {
            if (exitCode != CurlPartialFile) return false;
            return status > 0;
        }

        /// <summary>
        /// Успех пробы: сервер ответил кодом 2xx-4xx, тело дочитано, и в ответе
        /// нет признаков блокировки.
        ///
        /// Чистая функция, потому что именно здесь и жила ошибка «обрезанный
        /// ответ = успех». Перебор стратегий и подбор фейка смотрят только на
        /// <see cref="ProbeResult.Ok"/>, поэтому правило обязано быть одно и
        /// проверяться без сети.
        /// </summary>
        public static bool IsSuccess(int exitCode, int status, long size)
        {
            if (IsTruncated(exitCode, status, size)) return false;

            // 451 — не «сервер ответил», а «доступ закрыт по требованию закона»:
            // провайдер отдал заглушку, и desync-стратегия тут ничего не меняет.
            // Раньше он попадал в общий диапазон 2xx-4xx и считался успехом.
            if (status == HttpStatusLegalBlock) return false;

            return status >= 200 && status < 500;
        }

        /// <summary>HTTP 451 Unavailable For Legal Reasons.</summary>
        public const int HttpStatusLegalBlock = 451;

        /// <summary>
        /// Вердикт по HTTP-ответу. Чистая функция: проверяется в selftest на
        /// подготовленных числах, а не на живой сети — сегодня провайдер может
        /// ничего не подменять, и тест «прошёл» бы, ничего не проверив.
        ///
        /// Решает два случая, которые раньше выглядели как успех:
        ///   * 451 — блокировка по закону, обход не поможет;
        ///   * 3xx на чужой домен — заглушка провайдера под видом редиректа.
        /// </summary>
        /// <param name="status">HTTP-код ответа (0 — ответа не было).</param>
        /// <param name="location">Значение Location / %{redirect_url}; может быть пустым.</param>
        /// <param name="targetHost">Хост цели, к которой шли (без порта).</param>
        public static HttpVerdict JudgeHttp(int status, string location, string targetHost)
        {
            // Нет ответа вовсе — это не HTTP-вердикт: причину называет код
            // возврата curl («таймаут», «DNS», «TLS»), и подменять её на «5xx»
            // значит врать о том, что именно случилось.
            if (status <= 0) return HttpVerdict.ServerError;

            if (status == HttpStatusLegalBlock) return HttpVerdict.Blocked;

            // 5xx — сломан сервер или посредник; успехом пробы это не было и раньше.
            if (status >= 500) return HttpVerdict.ServerError;

            // 1xx — не финальный ответ, судить не о чем.
            if (status < 200) return HttpVerdict.ServerError;

            // 304 — не переход, а «не изменилось»: Location там не про редирект.
            if (status >= 300 && status < 400 && status != 304)
            {
                string host = LocationHost(location);

                // Редирект без Location проверять нечем — сервер ответил, и всё.
                if (host.Length == 0) return HttpVerdict.Ok;

                return IsSameSite(targetHost, host) ? HttpVerdict.Ok : HttpVerdict.RedirectSuspect;
            }

            // 2xx и прочие 4xx (404 на корне CDN) — сервер ответил по существу.
            return HttpVerdict.Ok;
        }

        /// <summary>
        /// Один ли это сайт: тот же домен, его поддомен или сосед по базовому
        /// домену (`api.example.com` → `www.example.com`).
        ///
        /// Сравнение идёт по границе метки — `EndsWith(".example.com")`, а не
        /// `Contains`. `example.com.evil.com` содержит `example.com`, но это
        /// чужой домен, и `Contains` пропустил бы ровно ту подмену, ради
        /// которой проверка и делается.
        /// </summary>
        public static bool IsSameSite(string targetHost, string locationHost)
        {
            string a = NormalizeHost(targetHost);
            string b = NormalizeHost(locationHost);

            // Сравнивать нечего — считаем своим: тревога на пустом месте хуже,
            // чем пропущенная подозрительная цель.
            if (a.Length == 0 || b.Length == 0) return true;
            if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;

            // b — поддомен цели (example.com → www.example.com).
            if (b.EndsWith("." + a, StringComparison.OrdinalIgnoreCase)) return true;

            // Цель — поддомен b (api.example.com → example.com).
            if (a.EndsWith("." + b, StringComparison.OrdinalIgnoreCase)) return true;

            // Соседи по базовому домену (api.example.com → www.example.com):
            // поддомен одного сайта — это не «чужой домен». Полный список
            // публичных суффиксов (co.uk, com.br) здесь не нужен: для вопроса
            // «свой или чужой» хватает двух последних меток, а ошибка в сторону
            // «свой» не рождает ложную тревогу.
            string[] la = a.Split('.');
            string[] lb = b.Split('.');

            if (la.Length >= 2 && lb.Length >= 2)
            {
                string sa = la[la.Length - 2] + "." + la[la.Length - 1];
                string sb = lb[lb.Length - 2] + "." + lb[lb.Length - 1];
                if (string.Equals(sa, sb, StringComparison.OrdinalIgnoreCase)) return true;
            }

            return false;
        }

        /// <summary>
        /// Хост из значения Location: абсолютный адрес, схема-относительный
        /// (`//host/path`) или обычный путь (`/login` — своего хоста нет, значит свой).
        ///
        /// Пустая строка означает «хоста нет» и для 3xx читается как «проверять
        /// нечего». Строка, не похожая на имя хоста, тоже даёт пустую: старый curl
        /// (до 7.75) не знает `%{redirect_url}` и печатает вместо значения сам
        /// шаблон — приняв его за домен, мы объявили бы подмену там, где её нет.
        /// </summary>
        public static string LocationHost(string location)
        {
            if (string.IsNullOrEmpty(location)) return "";

            string value = location.Trim();
            if (value.Length == 0) return "";

            if (value[0] == '/')
            {
                // "//host/path" — схема-относительный адрес, хост есть.
                if (value.Length > 1 && value[1] == '/') return HostPart(value.Substring(2));
                return "";
            }

            int scheme = value.IndexOf("://", StringComparison.Ordinal);
            if (scheme > 0) value = value.Substring(scheme + 3);

            return HostPart(value);
        }

        /// <summary>Хост из строки вида `host:port/path?query` (без схемы).</summary>
        private static string HostPart(string value)
        {
            int cut = value.IndexOfAny(new[] { '/', '?', '#' });
            string host = cut >= 0 ? value.Substring(0, cut) : value;

            int at = host.LastIndexOf('@');            // user:pass@host
            if (at >= 0) host = host.Substring(at + 1);

            if (host.StartsWith("[", StringComparison.Ordinal))   // [::1]:443
            {
                int close = host.IndexOf(']');
                if (close > 0) host = host.Substring(1, close - 1);
            }
            else
            {
                int colon = host.IndexOf(':');
                if (colon >= 0) host = host.Substring(0, colon);  // порт — не часть домена
            }

            host = NormalizeHost(host);
            return LooksLikeHost(host) ? host : "";
        }

        /// <summary>Приводит имя хоста к сравнимому виду: без точки в конце, в нижнем регистре.</summary>
        private static string NormalizeHost(string host)
        {
            if (string.IsNullOrEmpty(host)) return "";
            return host.Trim().TrimEnd('.').ToLowerInvariant();
        }

        /// <summary>Похоже ли на имя хоста (а не на шаблон curl или мусор).</summary>
        private static bool LooksLikeHost(string host)
        {
            if (host.Length == 0) return false;

            foreach (char c in host)
            {
                bool ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') ||
                          c == '-' || c == '.' || c == '_';
                if (!ok) return false;
            }

            return host[0] != '.' && host[host.Length - 1] != '.';
        }

        /// <summary>Причина отказа словами для 451.</summary>
        public static string BlockedText()
        {
            return "блокировка по требованию закона (HTTP 451)";
        }

        /// <summary>Причина отказа словами для редиректа на чужой домен.</summary>
        public static string RedirectSuspectText(string host)
        {
            const string head = "перенаправление на чужой домен (возможна заглушка провайдера)";
            return string.IsNullOrEmpty(host) ? head : head + ": " + host;
        }

        /// <summary>
        /// Причина обрезки словами, с числом реально полученных байт.
        /// Чистая — проверяется в selftest вместе с <see cref="IsTruncated"/>.
        /// </summary>
        public static string TruncationText(long size)
        {
            return "ответ обрезан (получено " + size.ToString(CultureInfo.InvariantCulture) + " байт)";
        }

        /// <summary>Код возврата curl: передача оборвалась на середине тела.</summary>
        private const int CurlPartialFile = 18;

        // ----------------------------------------------------------------- http

        private static ProbeResult CheckWithHttp(ProbeTarget target, int timeoutSec)
        {
            ProbeResult result = new ProbeResult { Name = target.Name };
            Stopwatch sw = Stopwatch.StartNew();

            try
            {
                using (CancellationTokenSource cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSec)))
                {
                    using (HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, target.Url))
                    using (HttpResponseMessage response = Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).GetAwaiter().GetResult())
                    {
                        result.Status = (int)response.StatusCode;

                        // Куда сервер зовёт редиректом. HttpClient настроен НЕ ходить
                        // по редиректам: заглушка провайдера — это именно 301/302 на
                        // чужой домен, и если её проглотить, снаружи будет «200, всё
                        // хорошо» на странице «доступ ограничен».
                        string location = LocationOf(response, target.Url);

                        // Тело дочитываем целиком, хотя содержимое нам не нужно.
                        // С ResponseHeadersRead обрыв на 16–20 КБ не виден вовсе:
                        // заголовки уже пришли, статус 200 — и проба объявляет
                        // успех. Это та же ложь, что и с curl без кода возврата.
                        long size = 0;
                        bool cut = false;

                        try
                        {
                            using (Stream body = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult())
                                cut = !ReadBody(body, BodyLimitBytes, cts.Token, out size);
                        }
                        catch (IOException) { cut = true; }
                        catch (HttpRequestException) { cut = true; }

                        sw.Stop();
                        result.ElapsedMs = (int)sw.ElapsedMilliseconds;
                        result.Size = size;

                        // Правило то же, что и у curl: обрыв посреди тела —
                        // это «ответ обрезан», а не успех. Кода 18 здесь нет,
                        // его роль играет пойманный обрыв чтения, поэтому
                        // подставляем тот же код в общую чистую функцию.
                        result.Truncated = IsTruncated(cut ? CurlPartialFile : 0, result.Status, size);

                        result.Verdict = JudgeHttp(result.Status, location, SafeHost(target.Url));
                        result.RedirectTo = result.RedirectSuspect ? LocationHost(location) : "";

                        result.Ok = IsSuccess(cut ? CurlPartialFile : 0, result.Status, size) &&
                                    result.Verdict == HttpVerdict.Ok;

                        if (!result.Ok)
                        {
                            if (result.Truncated)
                                result.Error = TruncationText(size);
                            else if (result.Verdict == HttpVerdict.Blocked)
                                result.Error = BlockedText();
                            else if (result.Verdict == HttpVerdict.RedirectSuspect)
                                result.Error = RedirectSuspectText(result.RedirectTo);
                            else
                                result.Error = "HTTP " + result.Status;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                sw.Stop();
                result.ElapsedMs = (int)sw.ElapsedMilliseconds;
                result.Ok = false;
                result.Error = HumanError(ex);
            }

            return result;
        }

        /// <summary>
        /// Сколько тела вообще дочитываем в запасном пути. Обрезка случается
        /// на 16–20 КБ, то есть задолго до предела: он нужен лишь чтобы проба
        /// не качала гигабайт, если curl недоступен и цель — большая раздача.
        /// </summary>
        private const long BodyLimitBytes = 8L * 1024 * 1024;

        /// <summary>
        /// Абсолютный адрес из заголовка Location, сведённый к виду, который
        /// понимает <see cref="LocationHost"/>: относительный Location
        /// (`/login`) склеиваем с адресом запроса, иначе хоста в нём нет.
        /// </summary>
        private static string LocationOf(HttpResponseMessage response, string requestUrl)
        {
            try
            {
                Uri location = response.Headers.Location;
                if (location == null) return "";
                if (location.IsAbsoluteUri) return location.ToString();

                Uri baseUri;
                if (!Uri.TryCreate(requestUrl, UriKind.Absolute, out baseUri)) return "";
                return new Uri(baseUri, location).ToString();
            }
            catch { return ""; }
        }

        /// <summary>
        /// Дочитывает тело, считая байты. false — передача оборвалась на
        /// середине (это и есть обрезка), true — тело прочитано до конца или
        /// упёрлось в предел.
        /// </summary>
        private static bool ReadBody(Stream body, long limit, CancellationToken token, out long bytes)
        {
            bytes = 0;
            byte[] buffer = new byte[16 * 1024];

            try
            {
                while (true)
                {
                    int read = body.ReadAsync(buffer, 0, buffer.Length, token).GetAwaiter().GetResult();
                    if (read <= 0) return true;

                    bytes += read;
                    if (bytes >= limit) return true;
                }
            }
            catch (IOException) { return false; }
            catch (ObjectDisposedException) { return false; }
        }

        /// <summary>
        /// Причина человеческими словами вместо имени класса исключения.
        ///
        /// «TaskCanceledException» в интерфейсе не объясняет ничего: человек
        /// видит строку из мира .NET и не понимает, ждать ему, менять
        /// стратегию или идти к провайдеру. Таймаут, отказ в соединении и
        /// молчащий DNS — разные причины с разными выводами.
        /// </summary>
        private static string HumanError(Exception ex)
        {
            Exception inner = ex;
            while (inner.InnerException != null) inner = inner.InnerException;

            if (inner is TaskCanceledException || inner is OperationCanceledException) return "таймаут";

            SocketException socket = inner as SocketException;

            if (socket != null)
            {
                switch (socket.SocketErrorCode)
                {
                    case SocketError.HostNotFound:
                    case SocketError.NoData:
                        return "DNS не отвечает";
                    case SocketError.ConnectionRefused:
                        return "отказ в соединении";
                    case SocketError.TimedOut:
                        return "таймаут";
                    case SocketError.NetworkUnreachable:
                    case SocketError.HostUnreachable:
                        return "сеть недоступна";
                    default:
                        return "нет соединения";
                }
            }

            string message = inner.Message ?? "";
            if (message.Length > 60) message = message.Substring(0, 60);

            return message.Length > 0 ? message : inner.GetType().Name;
        }

        private static HttpClient CreateClient()
        {
            try
            {
                // Явно IPv4-предпочтение недоступно через HttpClientHandler в net48,
                // поэтому просто короткий таймаут.
                //
                // Редиректы НЕ следуем сами: заглушка провайдера — это 301/302 на
                // чужой домен, и если дать HttpClient её проглотить, проба увидит
                // «200, всё хорошо» на странице «доступ ограничен». Location
                // разбирает JudgeHttp — там же и решение, свой это домен или чужой.
                HttpClientHandler handler = new HttpClientHandler
                {
                    AllowAutoRedirect = false,
                    AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                    UseProxy = false
                };
                HttpClient client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
                client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Safari/537.36");
                return client;
            }
            catch
            {
                return new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            }
        }
    }
}
