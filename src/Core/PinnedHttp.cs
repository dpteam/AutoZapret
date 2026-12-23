using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AutoZapret.Core
{
    /// <summary>
    /// Результат загрузки через <see cref="PinnedHttp"/>.
    /// </summary>
    public sealed class PinnedResult
    {
        /// <summary>true — ответ получен и это 2xx.</summary>
        public bool Ok;

        /// <summary>HTTP-код ответа. 0 — ответа не было вовсе.</summary>
        public int Status;

        /// <summary>Текст ответа; null при ошибке.</summary>
        public string Body;

        /// <summary>Причина словами; null при успехе.</summary>
        public string Error;

        /// <summary>
        /// Каким путём получен ответ:
        /// «напрямую», «через DoH (140.82.121.5)», «зеркало cdn.jsdelivr.net».
        /// Заполняется и при отказе, если соединение всё-таки состоялось
        /// (например, сервер ответил 404) — это доказывает, что мы дошли до него.
        /// </summary>
        public string Via;

        /// <summary>
        /// Тело ответа БАЙТАМИ.
        ///
        /// internal, потому что публичный Body — это текст, а текст для
        /// zip-архива обновления необратимо портится при перекодировке
        /// (невалидные последовательности заменяются на U+FFFD). Архив
        /// пишется из этих байтов, а SHA-256 считается уже по файлу на диске.
        /// </summary>
        internal byte[] Raw;
    }

    /// <summary>
    /// Загрузка по HTTPS, устойчивая к подмене DNS.
    ///
    /// ЗАЧЕМ
    ///   Провайдер подменяет не только DNS для сайтов, но и ответ для служебных
    ///   доменов обновлений. Замерено 01.12.2026: системный DNS на линии отдавал
    ///   для `api.github.com` адрес 31.58.216.201 (RIPE: vpslayer, NL) — чёрную
    ///   дыру, которая не отвечает вовсе. Тот же адрес выдавался и для
    ///   `web.archive.org`, то есть это один перехватчик на разные домены.
    ///   Через DoH тот же домен разрешался в 4.225.11.201 / 140.82.121.5,
    ///   и по этим адресам сервер отвечал нормально.
    ///
    ///   Значит хост жив, ломают только DNS. Достаточно разрешить имя через DoH
    ///   и подключиться к настоящему адресу.
    ///
    /// КАК
    ///   Подменяется ровно адрес сокета — через SocketsHttpHandler.ConnectCallback.
    ///   Имя из URL остаётся настоящим, поэтому:
    ///     * SNI уходит то, что нужно серверу;
    ///     * заголовок Host — настоящий;
    ///     * проверка сертификата штатная и НЕ отключается.
    ///
    ///   Собирать TLS руками нельзя: любая такая реализация рано или поздно
    ///   теряет проверку цепочки, и подмена сертификата перестаёт быть видна.
    ///   Здесь TLS делает сам .NET, мы трогаем только `socket.Connect`.
    ///
    /// ЗЕРКАЛА
    ///   Если ни прямой путь, ни прибитый адрес не дали ответа, для файлов из
    ///   репозитория пробуется jsDelivr — он отдаёт те же байты из своего кэша.
    ///   Для релизов и API зеркал нет (jsDelivr их не умеет), и это честно
    ///   возвращается пустым списком, а не выдуманной ссылкой.
    /// </summary>
    public static class PinnedHttp
    {
        /// <summary>
        /// Только https. Причина не в моде: по http содержимое обновления
        /// (код и правила обхода) подменяется любым узлом в пути, а подписи у
        /// нас нет — только SHA-256 из того же канала, что и сам архив.
        /// </summary>
        private static readonly string[] AllowedSchemes = { Uri.UriSchemeHttps };

        /// <summary>
        /// GitHub API без User-Agent отвечает 403, поэтому он обязателен.
        /// Версию берём из AppInfo: у неё своя реализация на Windows и на Linux.
        /// </summary>
        private static string UserAgent
        {
            get
            {
                string version = AppInfo.Version;
                if (string.IsNullOrEmpty(version)) version = "0.0.0";
                return "AutoZapret/" + version;
            }
        }

        // ------------------------------------------------------------ публичное

        /// <summary>
        /// Обычный GET штатным разрешением имени. Ошибка сети -> Ok=false с текстом.
        /// </summary>
        public static PinnedResult Get(string url, int timeoutMs = 12000, int maxBytes = 8 * 1024 * 1024)
        {
            return Get(url, timeoutMs, maxBytes, null);
        }

        /// <summary>
        /// То же, но с дополнительными заголовками.
        ///
        /// internal, а не public: единственный потребитель — SelfUpdater, который
        /// передаёт `Authorization: Bearer …` при наличии GH_TOKEN. Без токена
        /// GitHub API даёт 60 запросов в час на адрес, и это ограничение
        /// остаётся на месте — способ доставки байтов не должен его менять.
        /// </summary>
        internal static PinnedResult Get(string url, int timeoutMs, int maxBytes,
                                         IDictionary<string, string> headers)
        {
            PinnedResult result = new PinnedResult();

            Uri uri;
            if (!TryParse(url, result, out uri)) return result;

            SocketsHttpHandler handler = new SocketsHttpHandler
            {
                // Бюджет на соединение короче общего: см. ConnectBudget.
                ConnectTimeout = TimeSpan.FromMilliseconds(ConnectBudget(timeoutMs)),
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 5
            };

            return Send(uri, handler, timeoutMs, ConnectBudget(timeoutMs), maxBytes, headers,
                        delegate { return "напрямую"; });
        }

        /// <summary>
        /// Сколько ждём установления TCP-соединения.
        ///
        /// Короче общего таймаута намеренно: живой адрес отвечает за секунды,
        /// а «чёрная дыра» из подменённого DNS не отвечает вовсе. Ждать её
        /// полный таймаут бессмысленно — дальше всё равно пойдёт прибитый
        /// адрес. Чтение тела при этом получает полный timeoutMs, поэтому
        /// медленная загрузка большого списка не обрывается.
        /// </summary>
        private static int ConnectBudget(int timeoutMs)
        {
            return Math.Min(timeoutMs, 4000);
        }

        /// <summary>
        /// GET с прибитым адресом: имя разрешается через DoH, а сокет открывается
        /// к полученному IP. SNI, Host и проверка сертификата — штатные.
        ///
        /// Отказы различаются словами, потому что чинятся они по-разному:
        ///   * «DoH не ответил» — сравнивать не с чем, дело в самом DoH;
        ///   * «ни один адрес из DoH не ответил» — адрес известен, но не пускает.
        /// </summary>
        public static PinnedResult GetPinned(string url, int timeoutMs = 12000, int maxBytes = 8 * 1024 * 1024)
        {
            return GetPinned(url, timeoutMs, maxBytes, null);
        }

        /// <summary>То же с дополнительными заголовками (см. internal Get).</summary>
        internal static PinnedResult GetPinned(string url, int timeoutMs, int maxBytes,
                                               IDictionary<string, string> headers)
        {
            PinnedResult result = new PinnedResult();

            Uri uri;
            if (!TryParse(url, result, out uri)) return result;

            PinState state = new PinState { Host = uri.Host, TimeoutMs = timeoutMs };
            state.Addresses = Doh.Resolve(uri.Host, timeoutMs);

            if (state.Addresses.Count == 0)
            {
                result.Error = "DoH не ответил для " + uri.Host +
                               " — сравнить адрес не с чем (системному DNS не доверяем)";
                return result;
            }

            SocketsHttpHandler handler = new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromMilliseconds(timeoutMs),
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 5,

                // Прокси отключаем намеренно: он разрешил бы имя сам и ушёл бы
                // мимо ConnectCallback — то есть мимо прибитого адреса. Смысл
                // этого пути именно в том, чтобы соединиться с конкретным IP.
                UseProxy = false,

                ConnectCallback = (context, token) => ConnectPinned(context, token, state)
            };

            return Send(uri, handler, timeoutMs, ConnectBudget(timeoutMs), maxBytes, headers,
                        delegate { return ViaPinned(state); });
        }

        /// <summary>
        /// Get -> GetPinned -> зеркала. Это то, что надо звать снаружи.
        ///
        /// Порядок именно такой: на нормальной сети первый шаг отвечает сразу,
        /// и мы не платим за DoH ни миллисекунды. На сети с подменой первый
        /// шаг честно упирается в таймаут, второй уходит на настоящий адрес,
        /// а зеркало остаётся последней попыткой.
        /// </summary>
        public static PinnedResult GetWithFallback(string url, int timeoutMs = 12000, int maxBytes = 8 * 1024 * 1024)
        {
            return GetWithFallback(url, timeoutMs, maxBytes, null);
        }

        /// <summary>То же с дополнительными заголовками (см. internal Get).</summary>
        internal static PinnedResult GetWithFallback(string url, int timeoutMs, int maxBytes,
                                                     IDictionary<string, string> headers)
        {
            PinnedResult direct = Get(url, timeoutMs, maxBytes, headers);
            if (direct.Ok) return direct;

            PinnedResult pinned = GetPinned(url, timeoutMs, maxBytes, headers);
            if (pinned.Ok) return pinned;

            List<string> mirrors = Mirrors(url);

            // Каждую попытку запоминаем отдельно: итоговый текст должен
            // называть, что именно пробовали, иначе человек читает «нет сети»
            // и идёт искать сеть, которой у него, возможно, и нет вины.
            List<string> attempts = new List<string>();
            attempts.Add("напрямую: " + Short(direct.Error));
            attempts.Add("прибитый адрес (DoH): " + Short(pinned.Error));

            foreach (string mirror in mirrors)
            {
                // Зеркало — ДРУГОЙ хост (cdn.jsdelivr.net), поэтому начинаем с
                // прямого пути: если он разрешается нормально, мы не платим за
                // лишний DoH-запрос. Прибитый адрес остаётся вторым — на линии,
                // где подменяют всё подряд, он и здесь нужен.
                PinnedResult viaMirror = Get(mirror, timeoutMs, maxBytes, headers);
                if (!viaMirror.Ok) viaMirror = GetPinned(mirror, timeoutMs, maxBytes, headers);

                if (viaMirror.Ok)
                {
                    viaMirror.Via = "зеркало " + new Uri(mirror).Host;
                    return viaMirror;
                }

                attempts.Add("зеркало " + new Uri(mirror).Host + ": " + Short(viaMirror.Error));
            }

            PinnedResult failed = new PinnedResult();
            failed.Status = pinned.Status != 0 ? pinned.Status : direct.Status;

            // Via сохраняем, если прибитый путь всё-таки дошёл до сервера:
            // «через DoH (140.82.121.6), но HTTP 404» — это утверждение
            // «адрес настоящий, дело в самом URL», и оно не должно теряться.
            failed.Via = pinned.Status != 0 ? pinned.Via : direct.Via;

            failed.Error = string.Join("; ", attempts.ToArray());
            return failed;
        }

        /// <summary>
        /// Зеркала для адреса. Пустой список — зеркал нет.
        ///
        /// Единственное правило, проверенное фактом: файл из репозитория на
        /// raw.githubusercontent.com отдаётся jsDelivr по пути /gh/owner/repo@ref/path
        /// (https://cdn.jsdelivr.net/gh/Flowseal/tg-ws-proxy@main/.github/cfproxy-domains.txt
        /// -> 200, 288 байт, 0.18 с). Релизы и API jsDelivr не умеет вовсе,
        /// поэтому для них пусто, а не «примерно похожая» ссылка.
        /// </summary>
        public static List<string> Mirrors(string url)
        {
            List<string> result = new List<string>();

            Uri uri;
            if (!Uri.TryCreate((url ?? "").Trim(), UriKind.Absolute, out uri)) return result;
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return result;

            string host = uri.Host.ToLowerInvariant();

            // У API зеркал нет.
            if (host == "api.github.com") return result;

            // Релизы — это объект в отдельном хранилище за редиректом;
            // jsDelivr отдаёт только файлы из дерева репозитория.
            if (host == "github.com" &&
                uri.AbsolutePath.IndexOf("/releases/download/", StringComparison.OrdinalIgnoreCase) >= 0)
                return result;

            if (host != "raw.githubusercontent.com") return result;

            string[] parts = uri.AbsolutePath.TrimStart('/').Split('/');

            // owner / repo / ref / хотя бы один сегмент пути.
            //
            // Ветка с косой чертой (`feature/x`) здесь неотличима от каталога,
            // и зеркало получило бы неверный ref. Все наши источники живут на
            // `main`, поэтому разбор не усложняем — но и не делаем вид, что
            // поддерживаем такой случай.
            if (parts.Length < 4) return result;

            string owner = parts[0];
            string repo = parts[1];
            string reference = parts[2];

            if (owner.Length == 0 || repo.Length == 0 || reference.Length == 0) return result;

            string path = string.Join("/", parts, 3, parts.Length - 3);
            if (path.Length == 0) return result;

            // Query сохраняем: CfProxyPool добавляет к адресу nonce, чтобы
            // Cloudflare не отдал старый список из кэша. Без него зеркало
            // вернёт то же, что и вчера, и «обновление» ничего не изменит.
            string mirror = "https://cdn.jsdelivr.net/gh/" + owner + "/" + repo + "@" + reference + "/" + path;
            if (uri.Query.Length > 0) mirror += uri.Query;

            result.Add(mirror);
            return result;
        }

        // -------------------------------------------------------------- отправка

        /// <summary>
        /// Отправка запроса. Внутри Task.Run: в пуле потоков нет
        /// SynchronizationContext, поэтому ожидание результата не может
        /// заклинить UI-поток, откуда эти загрузки тоже запускаются.
        /// </summary>
        private static PinnedResult Send(Uri uri, SocketsHttpHandler handler, int timeoutMs,
                                         int connectMs, int maxBytes,
                                         IDictionary<string, string> headers, Func<string> via)
        {
            return Task.Run(() => SendCore(uri, handler, timeoutMs, connectMs, maxBytes, headers, via))
                       .GetAwaiter().GetResult();
        }

        private static async Task<PinnedResult> SendCore(Uri uri, SocketsHttpHandler handler,
                                                         int timeoutMs, int connectMs, int maxBytes,
                                                         IDictionary<string, string> headers, Func<string> via)
        {
            PinnedResult result = new PinnedResult();

            try
            {
                using (HttpClient http = new HttpClient(handler, true))
                {
                    http.Timeout = TimeSpan.FromMilliseconds(timeoutMs);
                    http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);

                    if (headers != null)
                    {
                        foreach (KeyValuePair<string, string> header in headers)
                            http.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value);
                    }

                    using var budget = new CancellationTokenSource(timeoutMs);
                    using (HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, uri))
                    using (HttpResponseMessage response = await http
                               .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token)
                               .ConfigureAwait(false))
                    {
                        result.Status = (int)response.StatusCode;
                        result.Via = via();

                        if (result.Status < 200 || result.Status > 299)
                        {
                            // Ответ получен — соединение и TLS состоялись.
                            // Это не «сеть не работает», и текст должен
                            // говорить именно это, а не отправлять искать сеть.
                            result.Error = "HTTP " + result.Status + " от " + uri.Host;
                            return result;
                        }

                        byte[] body = await ReadLimited(response, maxBytes, result, budget.Token).ConfigureAwait(false);
                        if (body == null) return result;

                        result.Raw = body;
                        if (!uri.AbsolutePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) result.Body = DecodeText(body);
                        result.Ok = true;
                        return result;
                    }
                }
            }
            catch (PinnedConnectException ex)
            {
                result.Error = ex.Message;
                result.Via = via();
                return result;
            }
            catch (HttpRequestException ex)
            {
                PinnedConnectException pinned = FindException<PinnedConnectException>(ex);
                if (pinned != null)
                {
                    result.Error = pinned.Message;
                }
                else
                {
                    AuthenticationException auth = FindException<AuthenticationException>(ex);
                    if (auth != null)
                    {
                        // Сертификат не сошёлся — это признак подмены, а не
                        // «сайт недоступен». Формулировка важна: человек должен
                        // понять, что его не пустили, а не что у него нет сети.
                        result.Error = "сертификат не сошёлся — вероятна подмена (" + Short(auth.Message) + ")";
                    }
                    else
                    {
                        result.Error = Describe(ex);
                    }
                }
                result.Via = via();
                return result;
            }
            catch (OperationCanceledException ex)
            {
                // Два разных таймаута, и путать их нельзя: «соединение не
                // установлено за 4 с» — это мёртвый адрес (часто подменённый
                // DNS), а «таймаут 12000 мс» — живой сервер, который не
                // ответил на запрос. Совет человеку в этих случаях разный.
                TimeoutException connect = FindException<TimeoutException>(ex);

                result.Error = connect != null
                    ? "соединение не установлено за " + connectMs + " мс — адрес не отвечает"
                    : "таймаут " + timeoutMs + " мс";

                result.Via = via();
                return result;
            }
            catch (Exception ex)
            {
                result.Error = Short(ex.Message);
                result.Via = via();
                return result;
            }
        }

        /// <summary>
        /// Декодирование текста с учётом BOM.
        ///
        /// Это НЕ украшение. Прежний код читал через StreamReader с
        /// detectEncodingFromByteOrderMarks: true, то есть BOM отбрасывался.
        /// Encoding.UTF8.GetString его НЕ отбрасывает: первая строка файла
        /// начинается с U+FEFF, и для ipset это означает «первая подсеть
        /// невалидна» — строка молча выпадает из списка обхода.
        ///
        /// UTF-16 тоже разбираем: hosts, отредактированный в Блокноте как
        /// «Юникод», приходит именно так, и без этого он превратился бы в
        /// мусор из нулевых байтов.
        /// </summary>
        internal static string DecodeText(byte[] body)
        {
            if (body == null || body.Length == 0) return "";

            if (body.Length >= 3 && body[0] == 0xEF && body[1] == 0xBB && body[2] == 0xBF)
                return Encoding.UTF8.GetString(body, 3, body.Length - 3);

            if (body.Length >= 2 && body[0] == 0xFF && body[1] == 0xFE)
                return Encoding.Unicode.GetString(body, 2, body.Length - 2);

            if (body.Length >= 2 && body[0] == 0xFE && body[1] == 0xFF)
                return Encoding.BigEndianUnicode.GetString(body, 2, body.Length - 2);

            return Encoding.UTF8.GetString(body);
        }

        /// <summary>
        /// Чтение тела с потолком. Потолок нужен потому, что это загрузка из
        /// сети, где ответ может подменить кто угодно: без него «обновление
        /// списка» превращается в запись гигабайта на диск.
        /// </summary>
        private static async Task<byte[]> ReadLimited(HttpResponseMessage response, int maxBytes, PinnedResult result, CancellationToken token)
        {
            try
            {
                using (Stream stream = response.Content.ReadAsStream())
                {
                    MemoryStream buffer = new MemoryStream();
                    byte[] chunk = new byte[16384];

                    int read;
                    while ((read = await stream.ReadAsync(chunk.AsMemory(), token).ConfigureAwait(false)) > 0)
                    {
                        if (buffer.Length + read > maxBytes)
                        {
                            result.Error = "ответ больше " + (maxBytes / 1024) + " КБ — не доверяю";
                            return null;
                        }

                        buffer.Write(chunk, 0, read);
                    }

                    return buffer.ToArray();
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                result.Error = "чтение ответа: " + Short(ex.Message);
                return null;
            }
        }

        // ------------------------------------------------------- прибитый сокет

        /// <summary>Состояние одного прибитого запроса.</summary>
        private sealed class PinState
        {
            /// <summary>Имя из исходного URL (для него адреса уже получены).</summary>
            public string Host;

            /// <summary>Адреса исходного имени, полученные через DoH.</summary>
            public List<IPAddress> Addresses;

            public int TimeoutMs;

            /// <summary>К какому адресу реально подключились. null — не подключились.</summary>
            public string UsedIp;
        }

        /// <summary>
        /// Подключение к адресу из DoH вместо системного DNS.
        ///
        /// context.DnsEndPoint.Host — настоящее имя из URL; его мы НЕ трогаем,
        /// поэтому SNI и проверка сертификата остаются штатными.
        /// </summary>
        private static async ValueTask<Stream> ConnectPinned(SocketsHttpConnectionContext context,
                                                             CancellationToken token, PinState state)
        {
            string host = context.DnsEndPoint.Host;
            int port = context.DnsEndPoint.Port;

            List<IPAddress> addresses;

            if (string.Equals(host, state.Host, StringComparison.OrdinalIgnoreCase))
            {
                addresses = state.Addresses;
            }
            else
            {
                // Редирект на другое имя (например, github.com -> objects.githubusercontent.com).
                // Адрес для него тоже берём из DoH, а не из системного DNS.
                addresses = Doh.Resolve(host, state.TimeoutMs);
            }

            if (addresses == null || addresses.Count == 0)
                throw new PinnedConnectException("DoH не ответил для " + host);

            List<IPAddress> ordered = OrderByFamily(addresses);

            // Бюджет на один адрес. Без него первый адрес-чёрная-дыра съедает
            // весь таймаут, и до второго (рабочего) дело не доходит вовсе.
            int budget = Math.Max(1500, state.TimeoutMs / Math.Max(1, ordered.Count));
            if (budget > 5000) budget = 5000;

            List<string> tried = new List<string>();

            foreach (IPAddress address in ordered)
            {
                tried.Add(address.ToString());

                Socket socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                socket.NoDelay = true;

                try
                {
                    using (CancellationTokenSource attempt = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        attempt.CancelAfter(budget);
                        await socket.ConnectAsync(new IPEndPoint(address, port), attempt.Token)
                                    .ConfigureAwait(false);
                    }

                    state.UsedIp = address.ToString();
                    return new NetworkStream(socket, true);
                }
                catch (OperationCanceledException)
                {
                    socket.Dispose();

                    // Отмена снаружи — это наш общий таймаут, его не глотаем.
                    if (token.IsCancellationRequested) throw;

                    // Иначе молчал конкретный адрес — пробуем следующий.
                }
                catch (Exception)
                {
                    socket.Dispose();
                }
            }

            throw new PinnedConnectException(
                "ни один адрес из DoH не ответил (" + string.Join(", ", tried.ToArray()) + ")");
        }

        /// <summary>IPv4 первыми: IPv6 у части провайдеров есть только на бумаге.</summary>
        private static List<IPAddress> OrderByFamily(List<IPAddress> addresses)
        {
            List<IPAddress> ordered = new List<IPAddress>(addresses.Count);

            foreach (IPAddress address in addresses)
                if (address.AddressFamily == AddressFamily.InterNetwork) ordered.Add(address);

            foreach (IPAddress address in addresses)
                if (address.AddressFamily != AddressFamily.InterNetwork) ordered.Add(address);

            return ordered;
        }

        private static string ViaPinned(PinState state)
        {
            string ip = state.UsedIp;
            if (string.IsNullOrEmpty(ip)) ip = state.Addresses.Count > 0 ? state.Addresses[0].ToString() : "?";
            return "через DoH (" + ip + ")";
        }

        // ---------------------------------------------------------------- утилиты

        private static bool TryParse(string url, PinnedResult result, out Uri uri)
        {
            uri = null;

            if (string.IsNullOrWhiteSpace(url))
            {
                result.Error = "пустой адрес";
                return false;
            }

            Uri parsed;
            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out parsed))
            {
                result.Error = "адрес не разобран: " + Short(url);
                return false;
            }

            bool allowed = false;
            foreach (string scheme in AllowedSchemes)
                if (string.Equals(parsed.Scheme, scheme, StringComparison.OrdinalIgnoreCase)) allowed = true;

            if (!allowed)
            {
                result.Error = "только https (получено " + parsed.Scheme + "://) — загрузки по http не делаем";
                return false;
            }

            uri = parsed;
            return true;
        }

        private static string Describe(Exception ex)
        {
            SocketException socket = FindException<SocketException>(ex);

            if (socket != null)
            {
                switch (socket.SocketErrorCode)
                {
                    case SocketError.HostNotFound:
                    case SocketError.NoData:
                        return "имя не разрешилось (DNS)";
                    case SocketError.ConnectionRefused:
                        return "отказ в соединении";
                    case SocketError.TimedOut:
                        return "таймаут соединения";
                    case SocketError.NetworkUnreachable:
                    case SocketError.HostUnreachable:
                        return "сеть недоступна";
                    default:
                        return "сеть: " + socket.SocketErrorCode;
                }
            }

            if (FindException<IOException>(ex) != null && FindException<SocketException>(ex) == null)
                return "соединение оборвалось";

            return Short(ex.Message);
        }

        private static T FindException<T>(Exception ex) where T : Exception
        {
            int guard = 0;

            while (ex != null && guard++ < 12)
            {
                T typed = ex as T;
                if (typed != null) return typed;
                ex = ex.InnerException;
            }

            return null;
        }

        private static string Short(string text)
        {
            if (string.IsNullOrEmpty(text)) return "без подробностей";
            if (text.Length <= 160) return text;
            return text.Substring(0, 157) + "…";
        }

        /// <summary>Отказ именно на этапе прибитого подключения.</summary>
        private sealed class PinnedConnectException : Exception
        {
            public PinnedConnectException(string message) : base(message) { }
        }
    }
}
