using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Threading;
using AutoZapret.Core;

namespace AutoZapret.Proxy
{
    public enum ProxyState
    {
        Stopped,
        Starting,
        Running,
        Stopping,
        Error
    }

    public sealed class ProxyStats
    {
        public int Active;
        public long TotalConnections;
        public long BytesUp;
        public long BytesDown;
        public long Failed;
        public DateTime StartedAt;

        /// <summary>
        /// Почему отклоняли handshake, по причинам.
        ///
        /// Считать причины, а не только «отказов N», — единственный способ
        /// отличить «клиент пришёл со старым секретом» от «на порт ломится
        /// что-то постороннее». Обе ситуации выглядят одинаково: соединение
        /// есть, дальше тишина.
        /// </summary>
        public int RejectSecret;
        public int RejectTls;
        public int RejectHttp;
        public int RejectGarbage;

        /// <summary>Последняя причина отказа — для подсказки в интерфейсе.</summary>
        public string LastReject = "";

        public int Rejected { get { return RejectSecret + RejectTls + RejectHttp + RejectGarbage; } }

        /// <summary>Короткая подсказка человеку: что именно не так с клиентом.</summary>
        public string RejectHint()
        {
            if (RejectTls > 0 && RejectTls >= RejectSecret)
                return "Telegram стучится с Fake-TLS секретом (ee). Наш прокси работает с dd — " +
                       "скопируйте ссылку из этой карточки и добавьте прокси заново";

            if (RejectHttp > 0 && RejectHttp >= RejectSecret)
                return "на порт прокси пришёл HTTP-запрос, а не Telegram. Проверьте, " +
                       "не указан ли этот порт как HTTP-прокси в браузере или системе";

            if (RejectSecret > 0)
                return "Telegram стучится, но секрет не совпадает — ссылка в Telegram устарела. " +
                       "Скопируйте её из этой карточки и добавьте прокси заново";

            return "";
        }
    }

    /// <summary>
    /// MTProto-over-WebSocket прокси.
    ///
    /// Схема:
    ///   клиент (Telegram) --> [наш TCP] --> obfuscated2 --> WS --> kws*.web.telegram.org
    ///
    /// Почему WS, а не прямой TCP: Telegram Desktop умеет ходить через WS-эндпоинты
    /// web.telegram.org, которые DPI обычно не трогает (это «обычный» HTTPS-трафик
    /// на порт 443 с валидным сертификатом).
    ///
    /// Реализация в один поток на соединение: при 20-50 соединениях это проще и
    /// безопаснее, чем общий event loop с блокировками.
    /// </summary>
    public sealed class TgProxyServer : IDisposable
    {
        private const int BufferSize = 256 * 1024;
        private const int ConnectTimeoutMs = 8000;
        private const int ReadTimeoutMs = 120000;
        private const int RelaySilenceTimeoutMs = 10000;

        private readonly object _gate = new object();
        private readonly List<TcpListener> _listeners = new List<TcpListener>();
        private readonly List<Thread> _threads = new List<Thread>();
        private readonly HashSet<TcpClient> _clients = new HashSet<TcpClient>();

        private volatile bool _running;
        private byte[] _secret;
        private string _host;
        private int _port;
        private volatile string _relay = "";
        private volatile bool _cfProxy = true;

        /// <summary>
        /// Пул прогретых WS-соединений. null — выключен настройкой.
        ///
        /// Поле volatile: его читают потоки сессий без замка (в пути
        /// подключения замок брать нельзя — под ним живёт всё состояние
        /// прокси), а Stop() обнуляет его на ходу.
        /// </summary>
        private volatile WsPool _pool;

        /// <summary>Один раз сообщили, что ключ выведен из 17-байтного секрета.</summary>
        private static bool _loggedExtendedSecret;

        /// <summary>
        /// Домены пула CfProxy, про путь к которым уже написали в журнал.
        /// Писать на каждое соединение нельзя: при живом Telegram это строка
        /// на каждую сессию, и нужная («через порт 80 (без TLS)») тонет в шуме.
        /// </summary>
        private static readonly object _cfRouteLogGate = new object();
        private static readonly HashSet<string> _cfRouteLogged =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Локальный SOCKS5 обхода («127.0.0.1:1080»). Пусто — ходим напрямую.
        ///
        /// Нужно на Android: там обход это локальный SOCKS5, а не перехват
        /// всей системы. Без этого наши соединения к Telegram и к CfProxy
        /// уходят МИМО обхода — и на телефоне не работают, хотя на ПК с
        /// winws работают. Проверено: с телефона TCP:443 до Cloudflare не
        /// проходит вообще, с ПК (где запущен winws2) — проходит.
        /// </summary>
        private volatile string _upstreamSocks = "";
        private ProxyState _state = ProxyState.Stopped;
        private string _lastError;

        public ProxyStats Stats { get; } = new ProxyStats();

        public event Action<ProxyState, string> StateChanged;

        public ProxyState State { get { lock (_gate) return _state; } }
        public string LastError { get { lock (_gate) return _lastError; } }
        public int Port { get { return _port; } }
        public bool IsRunning { get { return _running; } }

        // ------------------------------------------------------------------ start

        /// <summary>Запустить. Возвращает null при успехе, иначе текст ошибки.</summary>
        public string Start(string host, int port, string secretHex, string relay = null, bool cfProxy = true,
                            string upstreamSocks = null, bool warmPool = true,
                            int warmPoolSize = WsPool.DefaultSize)
        {
            lock (_gate)
            {
                if (_state == ProxyState.Running || _state == ProxyState.Starting)
                    return "Прокси уже запущен";
            }

            _cfProxy = cfProxy;
            _upstreamSocks = (upstreamSocks ?? "").Trim();

            byte[] secret = ParseSecret(secretHex);
            if (secret == null) return "Секрет должен быть 32 hex-символа (16 байт)";

            IPAddress address;
            if (!IPAddress.TryParse(string.IsNullOrEmpty(host) ? "127.0.0.1" : host, out address))
                return "Неверный адрес прослушивания: " + host;

            SetState(ProxyState.Starting, null);

            try
            {
                TcpListener listener = new TcpListener(address, port);
                listener.Start();

                lock (_gate)
                {
                    _secret = secret;
                    _host = address.ToString();
                    _port = port;
                    _relay = (relay ?? "").Trim();
                    _running = true;
                    Stats.StartedAt = DateTime.Now;
                    _listeners.Add(listener);
                }

                Thread accept = new Thread(() => AcceptLoop(listener))
                {
                    IsBackground = true,
                    Name = "proxy-accept-" + port
                };
                accept.Start();

                lock (_gate) _threads.Add(accept);

                // Пул прогретых соединений создаём только после того, как порт
                // занят: если bind не удался, греть нечего. Поток стартует
                // здесь, но до первого клиента ничего не открывает — до
                // handshake неизвестно, какой DC ему нужен.
                if (warmPool)
                {
                    WsPool pool = new WsPool(CreatePooledConnection, warmPoolSize);
                    pool.Warmup();

                    _pool = pool;

                    Log.Info("PROXY", "пул прогретых WS: до " + pool.Size +
                                      " на направление, TTL " + pool.TtlSec + " с");
                }
                else
                {
                    _pool = null;
                    Log.Info("PROXY", "пул прогретых WS выключен: каждое соединение платит два TLS");
                }

                SetState(ProxyState.Running, null);
                Log.Info("PROXY", "слушаю " + _host + ":" + _port);
                return null;
            }
            catch (SocketException ex)
            {
                string message = ExplainBindError(ex);
                Log.Error("PROXY", message);
                SetState(ProxyState.Error, message);
                return message;
            }
            catch (Exception ex)
            {
                Log.Exception("PROXY", "запуск", ex);
                SetState(ProxyState.Error, ex.Message);
                return ex.Message;
            }
        }

        /// <summary>Понятное объяснение ошибки bind — иначе пользователь видит «10048».</summary>
        private static string ExplainBindError(SocketException ex)
        {
            switch (ex.SocketErrorCode)
            {
                case SocketError.AddressAlreadyInUse:
                    return "Порт уже занят. Закройте tg-ws-proxy/другой прокси или смените порт.";
                case SocketError.AccessDenied:
                    return "Доступ запрещён: порт занят системой, антивирусом или нужны права.";
                case SocketError.AddressNotAvailable:
                    return "Такого адреса нет на этом компьютере.";
                default:
                    return "Не удалось занять порт: " + ex.SocketErrorCode;
            }
        }

        // ------------------------------------------------------------------- stop

        public void Stop()
        {
            lock (_gate)
            {
                if (_state == ProxyState.Stopped) return;
                _state = ProxyState.Stopping;
                _running = false;
            }
            RaiseState(ProxyState.Stopping, null);

            Log.Info("PROXY", "остановка");

            // Пул гасим ПЕРВЫМ.
            //
            // Иначе фоновый прогрев успеет поднять соединение уже после
            // остановки, и оно переживёт выключение прокси: снаружи это
            // «выключил, а сокеты к Telegram остались». Stop() будит поток,
            // закрывает всё, что лежало, и не ждёт сетевых таймаутов.
            WsPool pool = _pool;
            _pool = null;

            if (pool != null)
            {
                try { pool.Stop(); } catch { }
                try { pool.Dispose(); } catch { }
            }

            // Память о маршрутах сбрасываем вместе с остановкой: сеть могла
            // смениться, а «запомненный рабочий домен» — свойство прошлой сети.
            UpstreamRoutes.Reset();

            lock (_gate)
            {
                foreach (TcpListener listener in _listeners)
                {
                    try { listener.Stop(); } catch { }
                }
                _listeners.Clear();

                foreach (TcpClient client in _clients)
                {
                    try { client.Close(); } catch { }
                }
                _clients.Clear();
            }

            // Даём потокам завершиться, но не ждём вечно.
            //
            // Бюджет ОБЩИЙ, а не на каждый поток. Раньше здесь стоял
            // `Join(1500)` в цикле, и время росло линейно: два живых сеанса
            // Telegram — 3 секунды, пять — 7.5. `Stop()` вызывается с главного
            // потока (`ZapretVpnService.StopTunnel`), поэтому это было прямое
            // «окно не отвечает»: ANR наступает через 5 секунд, а замер на
            // телефоне показал 3.02 с тишины уже на двух сеансах.
            //
            // Сокеты уже закрыты строкой выше, поэтому потоки проснутся и
            // выйдут сами. Ждать дольше — значит держать UI мёртвым ради
            // аккуратности, которую никто не заметит.
            List<Thread> threads;
            lock (_gate) threads = new List<Thread>(_threads);

            Stopwatch stopBudget = Stopwatch.StartNew();

            foreach (Thread thread in threads)
            {
                int left = TotalStopBudgetMs - (int)stopBudget.ElapsedMilliseconds;

                if (left <= 0) break;

                try { thread.Join(left); } catch { }
            }

            lock (_gate) _threads.Clear();

            lock (_gate)
            {
                Stats.Active = 0;
            }

            SetState(ProxyState.Stopped, null);
            Log.Info("PROXY", "остановлен");
        }

        // ----------------------------------------------------------------- accept

        /// <summary>Сколько раз подряд пересоздаём слушающий сокет, прежде чем сдаться.</summary>
        private const int RebuildAttempts = 5;

        /// <summary>
        /// Общий бюджет на ожидание потоков при `Stop()`, миллисекунды.
        ///
        /// Общий, а не на поток: `Stop()` вызывается с главного потока Android,
        /// и ANR наступает через 5 с. Полторы секунды на все потоки — уже
        /// половина бюджета, дальше ждать нельзя ни при каких обстоятельствах.
        /// Сокеты к этому моменту закрыты, потоки выйдут сами.
        /// </summary>
        private const int TotalStopBudgetMs = 1500;

        /// <summary>
        /// Пауза между попытками занять порт заново. Не «на всякий случай»:
        /// после закрытия сокета порт освобождается не мгновенно, и bind
        /// сразу после Stop() может ответить «уже занят» — тому же самому.
        /// </summary>
        private const int RebuildDelayMs = 1000;

        /// <summary>
        /// Стоит ли ещё раз пересоздавать слушающий сокет.
        ///
        /// Чистая функция, чтобы правило проверялось без сокетов и без
        /// запуска прокси: «прокси остановлен» — не повод пересоздавать,
        /// а бесконечные пересоздания (файрвол режет всё подряд) обязаны
        /// когда-то закончиться, иначе цикл крутится вечно и молча.
        /// </summary>
        public static bool ShouldRetry(bool running, int attempts)
        {
            return running && attempts < RebuildAttempts;
        }

        private void AcceptLoop(TcpListener listener)
        {
            // Пересозданий ПОДРЯД без единого успешного Accept. Сбрасывается,
            // как только соединение принято: живой сокет — доказательство,
            // что причина была разовой, а не «сеть отрезана навсегда».
            int rebuilds = 0;

            while (_running)
            {
                TcpClient client = null;

                try
                {
                    client = listener.AcceptTcpClient();

                    rebuilds = 0;
                }
                catch (SocketException ex)
                {
                    // Stop() закрывает listener — это штатный выход, и
                    // пересоздавать нечего: прокси выключают.
                    if (!_running) return;

                    // Оборванное соединение (клиент ушёл между SYN и accept)
                    // listener НЕ убивает. Пересоздавать из-за него нельзя:
                    // при переподключении Telegram такие обрывы идут пачками,
                    // и мы бы рвали рабочий сокет по десять раз в секунду.
                    if (IsTransientAccept(ex)) continue;

                    listener = RecoverListener(listener, ex.Message, ref rebuilds);
                    if (listener == null) return;
                    continue;
                }
                catch (Exception ex)
                {
                    // Сюда приходит ObjectDisposedException, когда сокет закрыл
                    // кто-то ДРУГОЙ (антивирус, файрвол, чужой dispose).
                    //
                    // Раньше цикл здесь просто выходил. Комментарий «Stop()
                    // закрывает listener» был честным, но описывал только один
                    // случай из двух: при внешней смерти сокета `_running`
                    // оставался true, а принимать было уже некому. Снаружи это
                    // «прокси включён», Telegram висит на «соединение…», в
                    // журнале тишина.
                    if (!_running) return;

                    listener = RecoverListener(listener, ex.Message, ref rebuilds);
                    if (listener == null) return;
                    continue;
                }

                if (client == null) continue;

                TcpClient captured = client;
                Thread worker = new Thread(() => HandleClient(captured))
                {
                    IsBackground = true,
                    Name = "proxy-session"
                };
                worker.Start();

                lock (_gate) _threads.Add(worker);
            }
        }

        /// <summary>
        /// Ошибка приёма, после которой слушающий сокет остаётся живым.
        ///
        /// Клиент вправе оборвать соединение между SYN и accept — Windows
        /// сообщает об этом исключением, но сам listener при этом в порядке.
        /// Считать такую ошибку смертью сокета значит пересоздавать рабочий
        /// listener на каждом переподключении клиента.
        /// </summary>
        private static bool IsTransientAccept(SocketException ex)
        {
            switch (ex.SocketErrorCode)
            {
                case SocketError.ConnectionAborted:
                case SocketError.ConnectionReset:
                case SocketError.Interrupted:
                case SocketError.WouldBlock:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Слушающий сокет умер не от Stop() — поднять его заново на том же
        /// порту. null — поднять не удалось, прокси переведён в Error.
        /// </summary>
        private TcpListener RecoverListener(TcpListener dead, string reason, ref int rebuilds)
        {
            if (!ShouldRetry(_running, rebuilds))
            {
                FailAccept("не удалось пересоздать слушающий сокет: " + reason);
                return null;
            }

            rebuilds++;

            Log.Warn("PROXY", "слушающий сокет умер — пересоздаю: " + reason);

            string host;
            int port;

            lock (_gate)
            {
                host = _host;
                port = _port;
            }

            string error;
            TcpListener fresh = RebuildListener(dead, host, port, out error);

            if (fresh != null) return fresh;

            // Порт так и не отдался — его успел занять кто-то другой.
            // Оставлять `_running = true` нельзя: «включён» при мёртвом
            // сокете это ровно та ложь, из-за которой человек ищет причину
            // в стратегии, а не в прокси.
            FailAccept("не удалось пересоздать слушающий сокет: " + error);
            return null;
        }

        /// <summary>
        /// Закрыть мёртвый сокет и занять тот же порт заново.
        ///
        /// Попыток несколько и с паузой: порт освобождается не мгновенно, и
        /// сразу после Stop() bind может ответить «уже занят» — тому же
        /// самому сокету, который мы только что закрыли.
        /// </summary>
        private TcpListener RebuildListener(TcpListener dead, string host, int port, out string error)
        {
            error = "";

            try { dead.Stop(); } catch { }

            lock (_gate) _listeners.Remove(dead);

            IPAddress address;

            if (!IPAddress.TryParse(string.IsNullOrEmpty(host) ? "127.0.0.1" : host, out address))
                address = IPAddress.Loopback;

            for (int attempt = 1; attempt <= RebuildAttempts; attempt++)
            {
                // Пока ждали, прокси могли остановить — тогда порт занимать
                // не нужно вовсе.
                if (!_running)
                {
                    error = "прокси остановлен";
                    return null;
                }

                TcpListener fresh = null;
                bool stoppedMeanwhile = false;

                try
                {
                    fresh = new TcpListener(address, port);
                    fresh.Start();

                    lock (_gate)
                    {
                        // Между Start() и этим замком Stop() мог успеть всё
                        // закрыть и очистить список. Тогда новый сокет никто
                        // не остановит, и он останется висеть после «выключено».
                        if (_running) _listeners.Add(fresh);
                        else stoppedMeanwhile = true;
                    }

                    if (stoppedMeanwhile)
                    {
                        try { fresh.Stop(); } catch { }

                        error = "прокси остановлен";
                        return null;
                    }

                    return fresh;
                }
                catch (SocketException ex)
                {
                    if (fresh != null) { try { fresh.Stop(); } catch { } }

                    error = ExplainBindError(ex);
                }
                catch (Exception ex)
                {
                    if (fresh != null) { try { fresh.Stop(); } catch { } }

                    error = ex.Message;
                }

                if (attempt < RebuildAttempts) WaitWhileRunning(RebuildDelayMs);
            }

            error = error + " (попыток: " + RebuildAttempts + ")";
            return null;
        }

        /// <summary>
        /// Подождать, но не «спать»: если прокси остановили, ждать остаток
        /// паузы незачем — Stop() не должен упираться в наш Sleep.
        /// </summary>
        private void WaitWhileRunning(int milliseconds)
        {
            DateTime until = DateTime.UtcNow.AddMilliseconds(milliseconds);

            while (_running && DateTime.UtcNow < until)
                Thread.Sleep(50);
        }

        /// <summary>
        /// Сдаться: слушающего сокета нет, прокси больше не принимает.
        /// Состояние обязано это сказать — иначе интерфейс показывает
        /// «включён», а Telegram не подключается ни к чему.
        /// </summary>
        private void FailAccept(string message)
        {
            bool owned;

            lock (_gate)
            {
                // Если прокси уже остановили, это не наша авария: человек
                // нажал «выключить» и должен увидеть «выключен», а не ошибку.
                owned = _running;
                _running = false;
            }

            if (!owned) return;

            Log.Error("PROXY", message);
            SetState(ProxyState.Error, message);
        }

        // ---------------------------------------------------------------- session

        private void HandleClient(TcpClient client)
        {
            lock (_gate)
            {
                _clients.Add(client);
                Stats.Active++;
                Stats.TotalConnections++;
            }

            WsClient ws = null;
            TcpClient upstreamTcp = null;
            SslStream upstreamTls = null;

            try
            {
                client.NoDelay = true;
                client.ReceiveTimeout = ReadTimeoutMs;
                client.SendTimeout = ReadTimeoutMs;
                try { client.ReceiveBufferSize = BufferSize; client.SendBufferSize = BufferSize; } catch { }

                NetworkStream stream = client.GetStream();

                // 1) читаем 64-байтовый init
                byte[] init = ReadExact(stream, MtProtoHandshake.HandshakeLen);
                if (init == null)
                {
                    Log.Debug("PROXY", "клиент закрылся до handshake");
                    return;
                }

                // 2) расшифровываем
                byte[] secret;
                lock (_gate) secret = _secret;

                HandshakeResult hs = MtProtoHandshake.Decode(init, secret);
                if (!hs.Ok)
                {
                    // Считаем ПРИЧИНУ, а не только «отказ»: «не тот секрет»
                    // и «клиент на ee-секрете» лечатся совершенно по-разному,
                    // а в логе выглядят одинаково.
                    lock (_gate)
                    {
                        Stats.Failed++;
                        Stats.LastReject = hs.Error;

                        switch (hs.Reject)
                        {
                            case HandshakeReject.Tls: Stats.RejectTls++; break;
                            case HandshakeReject.Http: Stats.RejectHttp++; break;
                            case HandshakeReject.Secret: Stats.RejectSecret++; break;
                            default: Stats.RejectGarbage++; break;
                        }
                    }

                    WarnThrottled("handshake:" + hs.Reject, "handshake отклонён: " + hs.Error);

                    // Дренаж: не рвать сразу, иначе клиент получит RST и не покажет ошибку.
                    Drain(stream);
                    return;
                }

                Log.Debug("PROXY", "DC " + hs.Dc + (hs.IsMedia ? " (media)" : "") +
                                   ", " + MtProtoHandshake.TagName(hs.Tag) +
                                   (hs.IsTestDc ? ", test" : ""));

                // Один раз сообщаем, каким секретом расшифровался init: 16 байт
                // (обычная схема) или 17 (dd-префикс вместе с ключом). Это
                // объясняет, почему ссылка «работает у одного клиента и не
                // работает у другого», и без такой строки такое поведение
                // выглядит как случайное.
                if (hs.EffectiveSecret != null && hs.EffectiveSecret.Length != secret.Length &&
                    !_loggedExtendedSecret)
                {
                    _loggedExtendedSecret = true;

                    Log.Info("PROXY", "ключ выведен из секрета с префиксом dd (17 байт) — " +
                                      "так делает Telegram в режиме random padding");
                }

                // 3) апстрим: сначала готовое из пула, при промахе — обычный путь
                //
                // Пул экономит ДВА полных TLS-рукопожатия (до релея и от релея
                // до Telegram). Для тестового DC его не используем: там другой
                // путь (/apiws_test), прогревать его незачем.
                string error = null;
                bool fromPool = false;

                if (!hs.IsTestDc && _pool != null)
                    fromPool = _pool.TryTake(hs.Dc, hs.IsMedia, out ws, out upstreamTcp, out upstreamTls);

                if (ws == null)
                {
                    fromPool = false;
                    ws = OpenUpstream(hs.Dc, hs.IsMedia, hs.IsTestDc,
                                      out upstreamTcp, out upstreamTls, out error);
                }

                if (ws == null)
                {
                    WarnThrottled("upstream:" + hs.Dc, "не удалось подключиться к Telegram: " + error);
                    lock (_gate) Stats.Failed++;
                    return;
                }

                // 4) отвечаем клиенту своим init (тот же 64-байтовый формат, но с нашим ключом)
                //
                // Тег берём КЛИЕНТСКИЙ: Telegram будет разбирать наш поток тем
                // же форматом длины, каким клиент размечен. Если объявить здесь
                // intermediate, а клиент пришёл с abridged, дальше handshake
                // ничего не работает.
                byte[] serverInit = MtProtoHandshake.GenerateRelayInit(hs.Dc, hs.IsMedia, hs.Tag);

                // Ключи направлений
                byte[] clientToProxyKey = hs.ClientKey;
                byte[] clientToProxyIv = hs.ClientIv;

                byte[] proxyToClientKey, proxyToClientIv;
                MtProtoHandshake.DeriveReverse(init, hs.EffectiveSecret ?? secret,
                                               out proxyToClientKey, out proxyToClientIv);

                // ВАЖНО: ключ к Telegram выводится из НАШЕГО init без secret,
                // и первые 64 байта keystream уже «съедены» самим init.
                byte[] relayKey, relayIv;
                MtProtoHandshake.DeriveRelay(serverInit, out relayKey, out relayIv);

                byte[] relayDownKey, relayDownIv;
                MtProtoHandshake.DeriveRelayReverse(serverInit, out relayDownKey, out relayDownIv);

                stream.Write(serverInit, 0, serverInit.Length);
                stream.Flush();

                // Наш init обязан уйти в туннель ПЕРВЫМ кадром.
                //
                // Это не протокол клиента, а протокол kws-точки Telegram: она
                // ждёт obfuscated2-заголовок как начало потока. Эталон делает
                // ровно это (`bridge.py:229` и `tg_ws_proxy.py:346` —
                // `await ws.send(relay_init)`).
                //
                // Без этого кадра Telegram получает данные без заголовка, не
                // может их разобрать и закрывает соединение. Снаружи: handshake
                // прошёл, «через публичный пул CfProxy» в журнале есть, а
                // клиент навсегда остаётся на «Соединение…».
                if (!ws.SendBinary(serverInit, ReadTimeoutMs))
                {
                    if (!fromPool)
                    {
                        Log.Warn("PROXY", "не удалось отправить init в туннель — соединение закрыто");
                        return;
                    }

                    // Прогретое соединение могло умереть, пока лежало: сервер
                    // закрывает простаивающие, и узнать об этом заранее нельзя.
                    //
                    // Это НЕ ошибка клиента и не повод ему отказывать: молча
                    // строим обычное и отправляем ТОТ ЖЕ init (ключи выведены
                    // из него, а не из соединения). Клиент увидит только чуть
                    // большую задержку — вместо «прокси сломался».
                    Log.Debug("PROXY", "прогретое соединение не приняло init — строю обычное");

                    CloseUpstream(ref ws, ref upstreamTcp, ref upstreamTls);

                    error = null;
                    ws = OpenUpstream(hs.Dc, hs.IsMedia, hs.IsTestDc,
                                      out upstreamTcp, out upstreamTls, out error);

                    if (ws == null || !ws.SendBinary(serverInit, ReadTimeoutMs))
                    {
                        WarnThrottled("upstream:" + hs.Dc,
                            "не удалось подключиться к Telegram: " +
                            (error ?? "туннель закрылся"));
                        lock (_gate) Stats.Failed++;
                        return;
                    }

                    fromPool = false;
                }

                // Пул знает, куда ходить: следующее соединение этого направления
                // должно найти готовое. Ставим ПОСЛЕ успеха — неудачный прогрев
                // не должен гонять перебор маршрутов вхолостую.
                if (_pool != null && !hs.IsTestDc)
                    _pool.Warmup(hs.Dc, hs.IsMedia);

                // 5) мост
                //
                // Здесь и живёт вся криптография MTProxy, и её нельзя пропустить:
                //   клиент -> прокси : расшифровать, зашифровать к Telegram
                //   Telegram -> прокси : расшифровать, зашифровать к клиенту
                //
                // Раньше мост пересылал байты как есть. Handshake проходил,
                // «через публичный пул CfProxy» писалось в журнал, а Telegram
                // навсегда оставался на «Соединение…»: сервер получал шифротекст
                // от клиента, зашифрованный ДРУГИМ ключом, и молчал.
                //
                // Пропуски keystream — не косметика:
                //   * от клиента: 64 байта (его init уже израсходовал их);
                //   * к Telegram: 64 байта (наш init тоже израсходовал);
                //   * к клиенту и от Telegram: НЕ пропускаем — там поток
                //     начинается с нуля.
                using (AesCtr cltDec = new AesCtr(clientToProxyKey, clientToProxyIv))
                using (AesCtr cltEnc = new AesCtr(proxyToClientKey, proxyToClientIv))
                using (AesCtr tgEnc = new AesCtr(relayKey, relayIv))
                using (AesCtr tgDec = new AesCtr(relayDownKey, relayDownIv))
                {
                    cltDec.Skip(MtProtoHandshake.HandshakeLen);
                    tgEnc.Skip(MtProtoHandshake.HandshakeLen);

                    Bridge(client, stream, ws, hs.Tag, cltDec, cltEnc, tgEnc, tgDec, hs.Dc);
                }
            }
            catch (Exception ex)
            {
                Log.Debug("PROXY", "сессия: " + ex.GetType().Name + ": " + ex.Message);
                lock (_gate) Stats.Failed++;
            }
            finally
            {
                if (ws != null) { try { ws.Close(); } catch { } }
                if (upstreamTls != null) { try { upstreamTls.Dispose(); } catch { } }
                if (upstreamTcp != null) { try { upstreamTcp.Close(); } catch { } }
                try { client.Close(); } catch { }

                lock (_gate)
                {
                    _clients.Remove(client);
                    if (Stats.Active > 0) Stats.Active--;
                }
            }
        }

        /// <summary>
        /// Подключение к Telegram: TCP -> TLS(SNI kwsN) -> WS-апгрейд.
        /// Пробуем домены по очереди: media сначала «-1», обычные — основной.
        /// </summary>
        private WsClient OpenUpstream(int dc, bool isMedia, bool isTest,
                                      out TcpClient tcp, out SslStream tls, out string error)
        {
            tcp = null;
            tls = null;
            error = null;

            // Пауза после того, как не сработало НИЧЕГО.
            //
            // Без неё каждое соединение клиента заново перебирает все домены
            // с таймаутами: Telegram висит на «соединение…», а мы честно
            // тратим 25 секунд, зная заранее, что не выйдет. Пауза растёт
            // вдвое за каждую неудачу, но ручная проверка её сбрасывает.
            //
            // К релею пауза НЕ относится: это другой транспорт и другой адрес.
            // Если релей настроен, сначала пробуем его, и только потом решаем,
            // стоит ли вообще трогать прямой путь.
            string downReason;
            int downLeft;

            List<string> domains = UpstreamRoutes.Order(dc, isMedia, DcTable.WsDomains(dc, isMedia));
            string path = DcTable.PathFor(isTest);

            // ---- сначала внешний релей, если он настроен
            //
            // В сетях, где `kws*.web.telegram.org` заблокирован по адресу,
            // прямой путь не работает вообще: перебор доменов — это перебор
            // имён, указывающих на тот же недоступный адрес. Релей меняет
            // адрес назначения, поэтому он всегда первый, а прямой путь
            // остаётся резервом (и работает там, где блокировки нет).
            string relay = _relay;

            // Для релея берём имена напрямую, без памяти о маршрутах: карантин
            // и удары относятся к ПРЯМОМУ пути. Релей — другой адрес, и чужие
            // отказы к нему отношения не имеют.
            List<string> relayDomains = DcTable.WsDomains(dc, isMedia);

            if (!string.IsNullOrEmpty(relay) && relayDomains.Count > 0)
            {
                string relayDomain = relayDomains[0];
                DateTime relayStarted = DateTime.UtcNow;

                // 443 уже отказал у одного релея — у следующего начинаем с 80.
                // Тот же принцип, что в пуле CfProxy: сеть режет порт, а не
                // конкретный домен, и платить таймаут за каждый адрес незачем.
                bool relayHttpsFailed = false;

                // Релеев может быть несколько (через запятую): один воркер
                // удалили или заблокировали — идём к следующему. Порядок — как
                // ввёл человек: он знает, какой у него основной.
                foreach (string relayItem in WsTunnel.SplitRelays(relay))
                {
                    if ((DateTime.UtcNow - relayStarted).TotalSeconds > RoutesBudgetSec) break;

                    string relayError = "";

                    // Портов два, и оба настоящие. 443 — нормальный путь (TLS до
                    // релея), 80 — запасной: замер 30.11.2026 показал, что до
                    // Cloudflare по 443 не проходит TCP вовсе (таймаут 8 с),
                    // а по 80 тот же адрес отвечает 101 за 100 мс. Порядок
                    // начинает с запомненного рабочего, по умолчанию с 443.
                    int[] relayPorts = PortPlan.Attempts(
                        relayHttpsFailed ? PortPlan.Plain : PortPlan.Remembered());

                    foreach (int relayPort in relayPorts)
                    {
                        if ((DateTime.UtcNow - relayStarted).TotalSeconds > RoutesBudgetSec) break;

                        TcpClient relayTcp = null;
                        string portError;

                        SslStream telegram = WsTunnel.Connect(relayItem, relayDomain, 443,
                            ConnectTimeoutMs * 2, out relayTcp, out portError, _upstreamSocks, relayPort);

                        if (telegram != null)
                        {
                            string wsError;
                            WsClient relayWs = WsClient.Connect(telegram, relayDomain, path, ConnectTimeoutMs, out wsError);

                            if (relayWs != null)
                            {
                                tcp = relayTcp;
                                tls = null;      // закрывается вместе с туннелем

                                PortPlan.Remember(relayPort);
                                UpstreamRoutes.Remember(dc, isMedia, relayDomain);

                                Log.Debug("PROXY", "через релей " + WsTunnel.Describe(relayItem) +
                                                   " (порт " + PortPlan.Describe(relayPort) + ") -> " +
                                                   relayDomain + path);
                                return relayWs;
                            }

                            try { telegram.Dispose(); } catch { }
                            portError = "апгрейд " + path + " не удался: " + wsError;
                        }

                        if (relayTcp != null) { try { relayTcp.Close(); } catch { } }

                        // Помечаем ТОЛЬКО 443, а не всё TLS-семейство. Смысл
                        // флага — «443 уже отказал, следующий домен начнём с 80».
                        // Если ставить его на любой TLS-порт, то отказ 2053
                        // уведёт следующий домен на 80 мимо рабочего 443 —
                        // это хуже, чем одна лишняя попытка (см. PortPlan.Attempts).
                        if (relayPort == PortPlan.Tls) relayHttpsFailed = true;

                        relayError = relayError.Length == 0
                            ? portError
                            : relayError + "; порт " + relayPort + ": " + portError;
                    }

                    // Не MarkDown: «релей не ответил» — это не «Telegram недоступен».
                    // Прямой путь может работать, и запрещать его из-за релея нельзя.
                    WarnThrottled("relay:" + WsTunnel.Describe(relayItem),
                        "релей " + WsTunnel.Describe(relayItem) + " не сработал: " + relayError);
                }
            }

            // ---- дальше обычный прямой путь (и его пауза)
            if (UpstreamRoutes.IsDown(out downReason, out downLeft))
            {
                error = downReason + " — повтор через " + downLeft + " с";
                return null;
            }

            DateTime started = DateTime.UtcNow;

            // Если ВСЕ домены отказали на TCP — это не «сеть моргнула»,
            // а блокировка на уровне адреса. Сообщение должно это называть:
            // иначе человек бесконечно жмёт «повторить», хотя повторять нечего.
            bool allConnectFailed = true;
            List<string> tried = new List<string>();

            // Адреса, до которых в ЭТОМ проходе не достучались.
            //
            // Зачем: `kws2.web.telegram.org` и `kws2-1.web.telegram.org` —
            // разные ИМЕНА, но один и тот же IP (проверено через DoH:
            // оба 149.154.167.99). Если адрес заблокирован, второй вариант
            // гарантированно упрётся в тот же таймаут, то есть мы платим
            // 8 секунд за заведомо бесполезную попытку на КАЖДОЕ соединение.
            //
            // Идея из refs/telegram_core.py (`dead_ips`): «если шлюз не
            // принимает даже TCP-соединение, другие имена на нём не пробуем».
            HashSet<string> deadIps = new HashSet<string>(StringComparer.Ordinal);

            foreach (string domain in domains)
            {
                // Общий бюджет на перебор: без него «соединение…» в Telegram
                // висит столько, сколько доменов × таймаут. 25 секунд — как в
                // эталоне, после этого честно говорим, что не вышло.
                if ((DateTime.UtcNow - started).TotalSeconds > RoutesBudgetSec)
                {
                    error = "перебор маршрутов занял больше " + RoutesBudgetSec + " с";
                    break;
                }

                TcpClient candidate = null;
                SslStream ssl = null;
                bool connectStage = true;

                tried.Add(domain);

                // Разрешаем имя САМИ, чтобы знать адрес.
                //
                // Раньше соединение шло по имени (`BeginConnect(domain, 443)`),
                // и система разрешала его внутри — мы не видели, к какому
                // адресу идём, и не могли отличить «второй домен» от «тот же
                // адрес ещё раз». Отсюда и двойной таймаут.
                IPAddress address = null;

                try
                {
                    foreach (IPAddress ip in System.Net.Dns.GetHostAddresses(domain))
                    {
                        if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                        address = ip;
                        break;
                    }
                }
                catch (Exception dnsEx)
                {
                    error = domain + ": DNS не ответил (" + dnsEx.Message + ")";
                    UpstreamRoutes.Fail(domain, true);
                    continue;
                }

                if (address == null)
                {
                    error = domain + ": нет IPv4-адреса";
                    UpstreamRoutes.Fail(domain, true);
                    continue;
                }

                string addressKey = address.ToString();

                // Этот адрес уже отказал в этом проходе — не тратим ещё один
                // таймаут. Говорим честно, что пропустили и почему.
                if (deadIps.Contains(addressKey))
                {
                    Log.Debug("PROXY", domain + " (" + addressKey + ") пропущен: адрес уже отказал");

                    // Пометку на домене НЕ ставим: домен сам по себе рабочий,
                    // просто его адрес недоступен. Иначе после снятия
                    // блокировки он остался бы в карантине.
                    error = domain + ": тот же адрес " + addressKey + ", что уже не ответил";
                    continue;
                }

                try
                {
                    // Через локальный SOCKS5 обхода, если он задан. На Android
                    // это единственный способ дойти до Cloudflare: системного
                    // перехвата там нет.
                    string connectError;

                    candidate = OpenTcp(address.ToString(), 443, ConnectTimeoutMs, out connectError);

                    if (candidate == null)
                    {
                        error = domain + ": " + connectError;
                        deadIps.Add(addressKey);
                        UpstreamRoutes.Fail(domain, true);
                        continue;
                    }

                    connectStage = false;
                    allConnectFailed = false;      // до TLS дошли: адрес доступен

                    // Строгая проверка сертификата, как и в WsTunnel.
                    // Раньше здесь стояло `delegate { return true; }`: любой
                    // сертификат принимался, и подмена DNS или локальный
                    // перехватчик давали «успешный» TLS, а потом
                    // «неизвестный proto tag». Человек искал причину в
                    // стратегии, хотя соединение ушло не в Telegram.
                    //
                    // Рукопожатие ограничено по времени: у SslStream своих
                    // таймаутов нет, и без этого «TCP прошёл, а TLS режут»
                    // стоило 18 963 мс на домен (замер 30.11.2026 на
                    // заблокированном 443) — весь бюджет перебора уходил на
                    // одну попытку.
                    ssl = new SslStream(candidate.GetStream(), false, GatewayCheck.ValidateTelegram);

                    System.Net.Sockets.NetworkStream rawTelegram = (System.Net.Sockets.NetworkStream)candidate.GetStream();
                    rawTelegram.ReadTimeout = ConnectTimeoutMs;
                    rawTelegram.WriteTimeout = ConnectTimeoutMs;

                    try
                    {
                        try
                        {
                            ssl.AuthenticateAsClient(domain);
                        }
                        finally
                        {
                            // см. комментарий в TryCfProxyPort: закрытый сокет
                            // не должен подменять причину отказа
                            try
                            {
                                rawTelegram.ReadTimeout = System.Threading.Timeout.Infinite;
                                rawTelegram.WriteTimeout = System.Threading.Timeout.Infinite;
                            }
                            catch { }
                        }
                    }
                    catch (Exception tlsEx)
                    {
                        string seen = "";

                        try
                        {
                            if (ssl.RemoteCertificate != null)
                                seen = GatewayCheck.Describe(ssl.RemoteCertificate);
                        }
                        catch { }

                        error = domain + ": " + (seen.Length > 0
                            ? "сертификат не от Telegram (есть: " + seen + ")"
                            : tlsEx.Message);

                        UpstreamRoutes.Fail(domain, false);

                        try { ssl.Dispose(); } catch { }
                        candidate.Close();
                        continue;
                    }

                    string wsError;
                    WsClient ws = WsClient.Connect(ssl, domain, path, ConnectTimeoutMs, out wsError);

                    if (ws == null)
                    {
                        error = domain + ": " + wsError;
                        UpstreamRoutes.Fail(domain, false);
                        try { ssl.Dispose(); } catch { }
                        candidate.Close();
                        continue;
                    }

                    tcp = candidate;
                    tls = ssl;

                    UpstreamRoutes.Remember(dc, isMedia, domain);

                    Log.Debug("PROXY", "подключён к " + domain + path);
                    return ws;
                }
                catch (Exception ex)
                {
                    error = domain + ": " + ex.GetType().Name;
                    UpstreamRoutes.Fail(domain, connectStage);

                    if (ssl != null) { try { ssl.Dispose(); } catch { } }
                    if (candidate != null) { try { candidate.Close(); } catch { } }
                }
            }

            // ---- публичный пул CfProxy, если прямой путь не выжил
            //
            // Порядок именно такой: свой релей → прямой → пул. Пул последний,
            // потому что трафик идёт через ЧУЖОЙ воркер: содержимое остаётся
            // зашифрованным, но владелец видит DC, объём и время.
            //
            // Пробуем только когда прямого пути нет вовсе. Если хоть один
            // шлюз Telegram ответил, а сломался TLS — это не наша блокировка,
            // и уводить трафик к чужим воркерам незачем.
            string poolError = "";

            if (_cfProxy && allConnectFailed)
            {
                WsClient pooled = TryCfProxy(dc, isMedia, path, out poolError);

                if (pooled != null)
                {
                    tcp = null;
                    tls = null;
                    return pooled;
                }

                Log.Warn("PROXY", "публичный пул CfProxy не сработал: " + poolError);
            }

            // Ни один адрес не пустил даже TCP.
            //
            // Это принципиально другой отказ, чем «сертификат не тот» или
            // «WS не поднялся»: тут блокировка на уровне IP, и повторять
            // бессмысленно. Говорим прямо, что нужно, — иначе человек
            // бесконечно жмёт «проверить» и делает вывод «прокси сломан».
            //
            // Если пул тоже пробовали и он отказал — называем ОБЕ причины.
            // Раньше общая строка затирала причину пула, и в журнале было
            // «нужен внешний релей», хотя релей уже пробовали и он не помог.
            if (allConnectFailed && tried.Count > 0)
            {
                error = "не отвечает ни один шлюз Telegram (" +
                        string.Join(", ", tried.ToArray()) + "): " +
                        "kws* блокируется на уровне адреса";

                if (poolError.Length > 0)
                    error += ". Публичный пул CfProxy тоже не помог: " + poolError;
                else
                    error += ". Нужен внешний релей: Cloudflare Worker или свой сервер";
            }

            // Не вышло ничего — уходим в паузу, чтобы следующие соединения
            // не платили полный перебор заведомо впустую.
            int pause = UpstreamRoutes.MarkDown(error ?? "нет доступных маршрутов");

            error = (error ?? "нет доступных маршрутов") +
                    " · следующая попытка через " + pause + " с";

            return null;
        }

        /// <summary>
        /// Поднять соединение для пула. Ничего не отправляет.
        ///
        /// Почему без relay_init: он зависит от ТЕГА клиента (abridged /
        /// intermediate / …), а тег до handshake неизвестен. Прогреваем ровно
        /// транспорт — TCP, TLS и WS-апгрейд, то есть те самые два рукопожатия,
        /// за которые клиент и платил.
        /// </summary>
        private WsPool.Entry CreatePooledConnection(int dc, bool isMedia)
        {
            // Остановку проверяем ДО подключения: иначе прогрев поднимет
            // соединение уже после Stop(), и сокет переживёт выключение прокси.
            if (!_running) return null;

            TcpClient tcp;
            SslStream tls;
            string error;

            WsClient ws = OpenUpstream(dc, isMedia, false, out tcp, out tls, out error);

            if (ws == null)
            {
                Log.Debug("PROXY", "пул WS: DC" + dc + (isMedia ? " (media)" : "") +
                                   " не прогрелся: " + (error ?? "нет маршрута"));
                return null;
            }

            return new WsPool.Entry
            {
                Ws = ws,
                Tcp = tcp,
                Tls = tls,
                Dc = dc,
                IsMedia = isMedia,
                CreatedUtc = DateTime.UtcNow
            };
        }

        /// <summary>Закрыть апстрим целиком: WS, TLS и сокет.</summary>
        private static void CloseUpstream(ref WsClient ws, ref TcpClient tcp, ref SslStream tls)
        {
            if (ws != null) { try { ws.Close(); } catch { } }
            if (tls != null) { try { tls.Dispose(); } catch { } }
            if (tcp != null) { try { tcp.Close(); } catch { } }

            ws = null;
            tcp = null;
            tls = null;
        }

        /// <summary>
        /// Попробовать публичный пул CfProxy: WS-апгрейд к
        /// `kws{dc}.«домен-прослойки»`.
        ///
        /// Отличия от своего релея, и оба важны:
        ///   * НЕТ query-параметров `?host=…&amp;port=…` — воркер понимает адрес
        ///     назначения по имени хоста (`kws2.` = DC 2);
        ///   * сертификат принадлежит домену прослойки, а не Telegram,
        ///     поэтому проверяется цепочка, а не имя. Требовать здесь
        ///     `telegram.org` — значит отвергнуть рабочий путь.
        ///
        /// Портов два: 443 (TLS) и 80 (без TLS). Замер 30.11.2026 на одном и
        /// том же адресе: `:443` — таймаут 8015 мс, `:80` — 101 Switching
        /// Protocols за 103 мс. Поэтому отказ на 443 сам по себе НЕ повод
        /// помечать домен плохим: он плохой, только если отказали оба порта.
        /// </summary>
        private WsClient TryCfProxy(int dc, bool isMedia, string path, out string error)
        {
            error = "";

            // Мгновенно, без сети: этот метод в пути подключения, и
            // блокирующая загрузка означала бы «соединение…» из-за нас же.
            CfProxyPool.EnsureLoaded();
            CfProxyPool.RefreshInBackground(false);

            List<string> hosts = CfProxyPool.Routes(dc, CfProxyPool.MaxPerPass);

            if (hosts.Count == 0)
            {
                error = "публичный пул CfProxy: нет доступных доменов";
                return null;
            }

            DateTime started = DateTime.UtcNow;
            string last = "";

            // 443 уже отказал в ЭТОМ проходе — значит сеть режет именно его,
            // и следующий домен начинаем с 80. Замер 30.11.2026: 443 отдаёт
            // таймаут на каждом домене, то есть без этого флага проход из трёх
            // доменов стоит 3 × 4 с на заведомо бесполезные попытки (первый
            // живой проход занял 19 с вместо 4).
            bool httpsFailedThisPass = false;

            foreach (string host in hosts)
            {
                if ((DateTime.UtcNow - started).TotalSeconds > RoutesBudgetSec) break;

                // Домен прослойки — часть хоста после первой точки.
                int dot = host.IndexOf('.');
                string baseDomain = dot > 0 ? host.Substring(dot + 1) : host;

                string hostError = "";

                int[] ports = PortPlan.Attempts(
                    httpsFailedThisPass ? PortPlan.Plain : PortPlan.Remembered());

                foreach (int port in ports)
                {
                    if ((DateTime.UtcNow - started).TotalSeconds > RoutesBudgetSec) break;

                    DateTime attemptStarted = DateTime.UtcNow;
                    WsClient ws = TryCfProxyPort(host, port, path, out hostError);
                    int attemptMs = (int)(DateTime.UtcNow - attemptStarted).TotalMilliseconds;

                    if (ws != null)
                    {
                        CfProxyPool.MarkGood(baseDomain);
                        PortPlan.Remember(port);

                        LogCfRoute(host, port);

                        return ws;
                    }

                    // Debug, а не Warn: при заблокированном 443 отказов будет
                    // по одному на домен, и в журнале они нужны ровно тогда,
                    // когда разбираются «почему пул не сработал и сколько это
                    // стоило секунд».
                    Log.Debug("PROXY", "CfProxy " + host + ":" + port + " не вышел за " + attemptMs +
                                       " мс: " + hostError);

                    if (port == PortPlan.Tls) httpsFailedThisPass = true;
                }

                last = hostError;

                // Оба порта отказали — только теперь карантин. Иначе один
                // недоступный 443 выбрасывал бы рабочий домен на 30 секунд,
                // и «пул не работает» было бы нашей же пометкой.
                CfProxyPool.MarkBad(baseDomain);
            }

            error = "публичный пул CfProxy не сработал (" +
                    (last.Length > 0 ? last : "все домены в карантине") + ")";

            return null;
        }

        /// <summary>
        /// Одна попытка к домену пула на одном порту: TCP → (TLS) → WS-апгрейд.
        /// null — не вышло, причина в `error`.
        ///
        /// Вынесено отдельным методом, чтобы вызывающий видел РЕЗУЛЬТАТ порта,
        /// а не разбирал `continue` внутри вложенного цикла: по нему решается,
        /// начинать ли следующий домен сразу с 80.
        /// </summary>
        private WsClient TryCfProxyPort(string host, int port, string path, out string error)
        {
            error = "";

            TcpClient client = null;
            SslStream ssl = null;

            try
            {
                string connectError;

                client = OpenTcp(host, port, CfProxyPool.ProbeTimeoutMs, out connectError);

                if (client == null)
                {
                    error = host + ":" + port + ": " + connectError;
                    return null;
                }

                NetworkStream raw = client.GetStream();
                Stream stream = raw;

                // На 80 TLS не поднимаем ВООБЩЕ: там его нет, и попытка
                // рукопожатия превратила бы рабочий путь в «апгрейд не
                // удался». Содержимое всё равно зашифровано MTProto, а
                // владелец воркера и так видит DC и объём — на 443 он
                // видел то же самое.
                if (PortPlan.UsesTls(port))
                {
                    ssl = new SslStream(stream, false, GatewayCheck.ValidateRelay);

                    // Рукопожатие ограничено ПО ВРЕМЕНИ, и это не мелочь.
                    //
                    // У SslStream своих таймаутов нет: он берёт их у сокета, а
                    // у NetworkStream по умолчанию их нет вовсе. TCP-таймаут в
                    // OpenTcp ограничивает только connect. Замер 30.11.2026 на
                    // заблокированном 443: попытка висела 18 963 мс и падала
                    // IOException, то есть четыре секунды таймаута не
                    // ограничивали ничего, и три домена стоили бы почти минуту.
                    //
                    // Ставим на время рукопожатия и сразу снимаем: дальше
                    // таймауты задаёт WsClient (ему нужны свои, до 120 с на
                    // ожидание данных от Telegram).
                    raw.ReadTimeout = CfProxyPool.ProbeTimeoutMs;
                    raw.WriteTimeout = CfProxyPool.ProbeTimeoutMs;

                    try
                    {
                        ssl.AuthenticateAsClient(host);
                    }
                    finally
                    {
                        // Снятие таймаутов — в try: если сокет уже закрыт
                        // (сервер оборвал на рукопожатии), присваивание бросит
                        // ObjectDisposedException и подменит настоящую причину
                        // отказа невнятной.
                        try
                        {
                            raw.ReadTimeout = System.Threading.Timeout.Infinite;
                            raw.WriteTimeout = System.Threading.Timeout.Infinite;
                        }
                        catch { }
                    }

                    stream = ssl;
                }

                string wsError;
                WsClient ws = WsClient.Connect(stream, host, path, ConnectTimeoutMs, out wsError);

                if (ws == null)
                {
                    error = host + ":" + port + ": " + wsError;

                    if (ssl != null) { try { ssl.Dispose(); } catch { } }
                    try { client.Close(); } catch { }
                    return null;
                }

                return ws;
            }
            catch (Exception ex)
            {
                error = host + ":" + port + ": " + ex.GetType().Name;

                if (ssl != null) { try { ssl.Dispose(); } catch { } }
                if (client != null) { try { client.Close(); } catch { } }

                return null;
            }
        }

        /// <summary>
        /// Один раз на домен: каким путём пошли. Писать это на КАЖДОЕ
        /// соединение нельзя — при живом Telegram строк было бы по одной на
        /// сессию, и нужная терялась бы в шуме.
        /// </summary>
        private static void LogCfRoute(string host, int port)
        {
            lock (_cfRouteLogGate)
            {
                if (!_cfRouteLogged.Add(host)) return;
            }

            Log.Info("PROXY", "пул CfProxy: " + host + " через порт " + port +
                              (PortPlan.UsesTls(port) ? "" : " (без TLS)"));
        }

        /// <summary>
        /// Открыть TCP до host:port — напрямую или через локальный SOCKS5.
        ///
        /// Одна точка на все соединения: прямой путь, CfProxy и релей. Иначе
        /// легко забыть провести через обход один из них, и он «не работает»
        /// только на телефоне — ровно то, что и случилось.
        /// </summary>
        private TcpClient OpenTcp(string host, int port, int timeoutMs, out string error)
        {
            error = null;

            string socks = _upstreamSocks;

            if (socks.Length > 0)
            {
                string proxyHost;
                int proxyPort;

                if (Socks5Client.TryParse(socks, out proxyHost, out proxyPort))
                {
                    TcpClient viaProxy = Socks5Client.Connect(proxyHost, proxyPort, host, port,
                                                              timeoutMs, out error);

                    if (viaProxy == null)
                        error = host + " через обход: " + error;

                    return viaProxy;
                }

                Log.Warn("PROXY", "адрес обхода не разобран: " + socks + " — подключаюсь напрямую");
            }

            TcpClient client = null;

            try
            {
                client = new TcpClient();
                client.NoDelay = true;

                IAsyncResult ar = client.BeginConnect(host, port, null, null);

                if (!ar.AsyncWaitHandle.WaitOne(timeoutMs))
                {
                    client.Close();
                    error = host + ": таймаут TCP";
                    return null;
                }

                client.EndConnect(ar);
                return client;
            }
            catch (Exception ex)
            {
                if (client != null) { try { client.Close(); } catch { } }

                error = host + ": " + ex.Message;
                return null;
            }
        }

        /// <summary>Сколько секунд тратим на перебор всех шлюзов одного соединения.</summary>
        private const int RoutesBudgetSec = 25;

        // ----------------------------------------------------------------- bridge

        /// <summary>
        /// Двунаправленный мост: TCP-клиент ↔ WS-апстрим.
        ///
        /// Шифрование: клиентская сторона уже расшифрована нами (мы знаем секрет),
        /// поэтому в WS уходят «сырые» MTProto-пакеты. Обратно — так же.
        /// </summary>
        private void Bridge(TcpClient client, NetworkStream clientStream, WsClient ws, MtProtoTag tag,
                            AesCtr cltDec, AesCtr cltEnc, AesCtr tgEnc, AesCtr tgDec, int dc)
        {
            MtProtoSplitter up = new MtProtoSplitter(tag);

            bool running = true;
            object gate = new object();

            long startUp, startDown;

            // Один раз сообщаем, что сплиттер встал: иначе журнал забьётся.
            bool loggedStuck = false;

            lock (gate)
            {
                startUp = Stats.BytesUp;
                startDown = Stats.BytesDown;
            }

            DateTime lastUpstreamData = DateTime.UtcNow;

            // --- клиент -> Telegram
            Thread toUpstream = new Thread(() =>
            {
                byte[] buffer = new byte[65536];

                try
                {
                    while (running && _running)
                    {
                        int n = clientStream.Read(buffer, 0, buffer.Length);
                        if (n <= 0) break;

                        lock (gate) Stats.BytesUp += n;

                        // Расшифровка от клиента и шифрование к Telegram — две
                        // разные дорожки, поэтому копия: одна идёт в сплиттер
                        // для чтения длин, другая уходит в WS.
                        byte[] plain = new byte[n];
                        Buffer.BlockCopy(buffer, 0, plain, 0, n);
                        cltDec.Transform(plain, 0, n);

                        byte[] cipher = (byte[])plain.Clone();
                        tgEnc.Transform(cipher, 0, n);

                        List<byte[]> packets = up.Feed(plain, cipher, n);
                        foreach (byte[] packet in packets)
                        {
                            if (!ws.SendBinary(packet, ReadTimeoutMs)) { running = false; break; }
                        }

                        // Если сплиттер копит и ничего не отдаёт — это видно в
                        // журнале. Иначе «вверх 43 КБ, вниз 0» не отличить от
                        // «отправили, но ответа нет»: первое чинится разбором
                        // длин, второе — маршрутом.
                        if (packets.Count == 0 && up.Buffered >= 4096 && !loggedStuck)
                        {
                            loggedStuck = true;

                            Log.Warn("PROXY", "сплиттер копит без отправки: " + up.Buffered +
                                              " Б, первые байты " + MtProtoHandshake.Hex(plain, 0, Math.Min(8, n)));
                        }
                    }
                }
                catch { }
                finally
                {
                    lock (gate) running = false;
                    byte[] rest = up.Flush();
                    if (rest.Length > 0) { try { ws.SendBinary(rest, 2000); } catch { } }
                }
            })
            { IsBackground = true, Name = "proxy-up" };

            // --- Telegram -> клиент
            Thread toClient = new Thread(() =>
            {
                try
                {
                    while (running && _running)
                    {
                        byte[] message = ws.ReceiveMessage(ReadTimeoutMs);

                        if (message == null)
                        {
                            // Причина — в журнал. «Получили null» без причины
                            // уже стоило нескольких часов разбора: таймаут,
                            // обрыв и битый кадр выглядят одинаково.
                            Log.Warn("PROXY", "туннель: " +
                                      (ws.LastError ?? "нет данных") +
                                      (string.IsNullOrEmpty(ws.CloseReason) ? "" : ", " + ws.CloseReason));
                            break;
                        }
                        lastUpstreamData = DateTime.UtcNow;

                        lock (gate) Stats.BytesDown += message.Length;

                        // Ответ Telegram приходит зашифрованным ключом, выведенным
                        // из перевёрнутого init, а клиент ждёт поток со своим
                        // обратным ключом. Без этой пары преобразований клиент
                        // видит мусор и висит на «Соединение…».
                        tgDec.Transform(message, 0, message.Length);
                        cltEnc.Transform(message, 0, message.Length);

                        clientStream.Write(message, 0, message.Length);
                        clientStream.Flush();
                    }
                }
                catch { }
                finally
                {
                    lock (gate) running = false;
                    try { client.Close(); } catch { }
                }
            })
            { IsBackground = true, Name = "proxy-down" };

            toUpstream.Start();
            toClient.Start();

            toUpstream.Join();
            toClient.Join();

            // Итог сессии — всегда. Молчание в журнале («handshake прошёл,
            // дальше ничего») не даёт понять, где оборвалось: на клиенте, на
            // туннеле или в крипте. Одна строка с объёмом в обе стороны
            // отвечает на этот вопрос сразу.
            long upBytes, downBytes;

            lock (gate)
            {
                upBytes = Stats.BytesUp - startUp;
                downBytes = Stats.BytesDown - startDown;
            }

            Log.Info("PROXY", "сессия DC" + dc + " закрыта: вверх " + upBytes +
                              " Б, вниз " + downBytes + " Б");
        }

        // ---------------------------------------------------------------- helpers

        private static byte[] ReadExact(Stream stream, int count)
        {
            byte[] buffer = new byte[count];
            int read = 0;

            try
            {
                while (read < count)
                {
                    int n = stream.Read(buffer, read, count - read);
                    if (n <= 0) return null;
                    read += n;
                }
                return buffer;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Читает и выбрасывает данные, чтобы клиент не получил RST раньше времени.</summary>
        private static void Drain(Stream stream)
        {
            try
            {
                NetworkStream network = stream as NetworkStream;
                byte[] sink = new byte[8192];
                int total = 0;
                DateTime until = DateTime.UtcNow.AddMilliseconds(500);

                while (total < 65536 && DateTime.UtcNow < until)
                {
                    // DataAvailable есть только у NetworkStream
                    if (network != null && !network.DataAvailable)
                    {
                        Thread.Sleep(20);
                        continue;
                    }

                    int n = stream.Read(sink, 0, sink.Length);
                    if (n <= 0) break;
                    total += n;
                }
            }
            catch { }
        }

        /// <summary>
        /// Сменить секрет НА ХОДУ, не перезапуская прокси.
        ///
        /// Зачем: раньше кнопка «Новый» меняла только настройки, а работающий
        /// прокси продолжал слушать со СТАРЫМ секретом. Дальше человек копировал
        /// новую ссылку в Telegram, клиент подключался с новым секретом, прокси
        /// расшифровывал старым — и получал «неизвестный proto tag». Выглядит
        /// как «прокси сломался», хотя он честно не понимает клиента.
        ///
        /// Секрет читается под замком на каждом соединении, поэтому подмена
        /// безопасна: новое соединение либо целиком со старым секретом, либо
        /// целиком с новым, промежуточного состояния нет.
        /// </summary>
        public string UpdateSecret(string secretHex)
        {
            byte[] secret = ParseSecret(secretHex);
            if (secret == null) return "Секрет должен быть 32 hex-символа (16 байт)";

            lock (_gate)
            {
                if (_state != ProxyState.Running) return null;   // не запущен — менять нечего

                _secret = secret;
            }

            // Старые соединения уже используют свои ключи и не ломаются:
            // ключ выведен при handshake и живёт в потоке.
            Log.Info("PROXY", "секрет заменён на ходу: старые ссылки в Telegram больше не работают");

            return null;
        }

        /// <summary>
        /// Сменить внешний релей на ходу.
        ///
        /// Читается на каждом новом соединении (как и секрет), поэтому уже
        /// открытые сессии не рвутся — они работают через прежний транспорт.
        /// </summary>
        /// <summary>
        /// Сменить локальный SOCKS5 обхода на ходу.
        ///
        /// Нужно, потому что обход на Android поднимается и опускается
        /// отдельно от прокси: человек включил прокси, потом обход — и
        /// прокси должен начать ходить через него без перезапуска.
        /// </summary>
        public void UpdateUpstreamSocks(string socks)
        {
            string value = (socks ?? "").Trim();

            if (_upstreamSocks == value) return;

            _upstreamSocks = value;

            Log.Info("PROXY", "обход для апстрима: " +
                              (value.Length > 0 ? value : "напрямую"));
        }

        public void UpdateRelay(string relay)
        {
            string value = (relay ?? "").Trim();

            lock (_gate)
            {
                if (_relay == value) return;

                _relay = value;

                if (_state != ProxyState.Running) return;
            }

            // Сменили транспорт — прежний «всё лежит» больше не актуален:
            // следующее соединение обязано попробовать, а не ждать паузу,
            // накопленную прямым путём.
            UpstreamRoutes.Wake();

            Log.Info("PROXY", value.Length == 0
                ? "внешний релей отключён: подключаюсь к Telegram напрямую"
                : "внешний релей: " + WsTunnel.Describe(value));
        }

        /// <summary>
        /// Лог с подавлением повторов.
        ///
        /// В живом логе было семь одинаковых «таймаут TCP» подряд за восемь
        /// секунд: каждое соединение клиента повторяет ту же ошибку. В логе
        /// это мусор, а в трее — семь уведомлений.
        ///
        /// Ключ — сама суть ошибки без цифр: одинаковые причины схлопываются,
        /// разные (DC, домен, стадия) остаются отдельными строками.
        /// </summary>
        private void WarnThrottled(string key, string message, int seconds = 10)
        {
            int skipped;

            lock (_gate)
            {
                DateTime last;

                if (_warnAt.TryGetValue(key, out last) &&
                    (DateTime.UtcNow - last).TotalSeconds < seconds)
                {
                    _warnSkipped.TryGetValue(key, out skipped);
                    _warnSkipped[key] = skipped + 1;
                    return;
                }

                _warnAt[key] = DateTime.UtcNow;

                _warnSkipped.TryGetValue(key, out skipped);
                _warnSkipped[key] = 0;
            }

            Log.Warn("PROXY", message + (skipped > 0 ? " (повторов подавлено: " + skipped + ")" : ""));
        }

        private readonly Dictionary<string, DateTime> _warnAt = new Dictionary<string, DateTime>();
        private readonly Dictionary<string, int> _warnSkipped = new Dictionary<string, int>();

        public static byte[] ParseSecret(string hex)
        {
            if (string.IsNullOrEmpty(hex)) return null;

            string value = hex.Trim();
            if (value.StartsWith("dd", StringComparison.OrdinalIgnoreCase) && value.Length > 32)
                value = value.Substring(2);

            if (value.Length != 32) return null;

            byte[] result = new byte[16];
            for (int i = 0; i < 16; i++)
            {
                string pair = value.Substring(i * 2, 2);
                int b;
                if (!int.TryParse(pair, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b))
                    return null;
                result[i] = (byte)b;
            }
            return result;
        }

        private void SetState(ProxyState state, string error)
        {
            lock (_gate)
            {
                _state = state;
                _lastError = error;
            }
            RaiseState(state, error);
        }

        private void RaiseState(ProxyState state, string error)
        {
            Action<ProxyState, string> handler = StateChanged;
            if (handler != null) { try { handler(state, error); } catch { } }
        }

        public string StatusLine()
        {
            if (!IsRunning) return "выключен";
            return _host + ":" + _port + ", соединений: " + Stats.Active +
                   ", всего: " + Stats.TotalConnections;
        }

        public void Dispose()
        {
            try { Stop(); } catch { }
        }
    }
}
