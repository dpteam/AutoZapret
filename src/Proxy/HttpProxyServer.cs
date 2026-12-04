using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using AutoZapret.Core;

namespace AutoZapret.Proxy
{
    /// <summary>
    /// Настройки HTTP-прокси для программ.
    ///
    /// ЗАЧЕМ ЭТО НУЖНО. `winws` перехватывает трафик всей системы через
    /// WinDivert, и для большинства программ этого достаточно. Но есть три
    /// случая, где он не помогает:
    ///
    ///   1. Программа сама решает, через что ходить (свой сетевой стек, свой
    ///      DNS, QUIC) — перехват пакетов не меняет её решения.
    ///   2. WinDivert не встал (нет прав, драйвер блокирован антивирусом,
    ///      на машине уже работает чужой перехватчик с тем же приоритетом).
    ///   3. **DNS подменён.** WinDivert правит пакеты, но имя резолвит
    ///      системный резолвер — то есть подмена DNS остаётся в силе.
    ///      Прокси же резолвит имена САМ, через DoH.
    ///
    /// Поэтому прокси — не замена движку, а второй, независимый путь: когда
    /// программа умеет `HTTPS_PROXY`, мы забираем её трафик в свой процесс и
    /// контролируем и имя, и первые байты рукопожатия.
    /// </summary>
    public sealed class HttpProxyConfig
    {
        /// <summary>Адрес прослушивания. `127.0.0.1` — только эта машина.</summary>
        public string Bind = "127.0.0.1";

        /// <summary>
        /// Порт. 12334 — как в примере из документации curl/PowerShell,
        /// чтобы `setx HTTPS_PROXY "http://127.0.0.1:12334"` работал сразу.
        /// </summary>
        public int Port = 12334;

        /// <summary>
        /// Применять ли свой разрез к первому пакету.
        ///
        /// Выключается, когда работает движок: его desync уже применён к
        /// нашим исходящим соединениям, и второй разрез поверх первого ломает
        /// рукопожатие вместо того, чтобы помочь.
        /// </summary>
        public bool Desync = true;

        /// <summary>Где резать первый пакет. 1 — после первого байта.</summary>
        public int[] Positions = new int[] { 20 };

        /// <summary>Отправлять хвост раньше головы (multidisorder).</summary>
        public bool Disorder = false;

        /// <summary>Отправить один байт срочным (URG) перед настоящим пакетом.</summary>
        public bool Oob = false;

        /// <summary>
        /// Резолвить имена через DoH, а не системным резолвером.
        ///
        /// Это и есть лечение подмены DNS: системный ответ может быть
        /// заглушкой (`31.58.216.201` и подобные), а DoH отдаёт настоящий
        /// адрес. Соединение всё равно идёт по IP, поэтому подмена имени
        /// перестаёт влиять.
        /// </summary>
        public bool ResolveViaDoh = true;

        /// <summary>
        /// Локальный SOCKS5, через который ходить наружу. Пусто — напрямую.
        /// Нужен, когда обход работает как прокси (Android), а не перехват.
        /// </summary>
        public string UpstreamSocks = "";

        public HttpProxyConfig Clone()
        {
            HttpProxyConfig copy = new HttpProxyConfig();

            copy.Bind = Bind;
            copy.Port = Port;
            copy.Desync = Desync;
            copy.Positions = Positions == null ? new int[0] : (int[])Positions.Clone();
            copy.Disorder = Disorder;
            copy.Oob = Oob;
            copy.ResolveViaDoh = ResolveViaDoh;
            copy.UpstreamSocks = UpstreamSocks;

            return copy;
        }
    }

    /// <summary>Счётчики для экрана. Читаются из чужого потока — только под замком.</summary>
    public sealed class HttpProxyStats
    {
        public long Total;
        public long Active;
        public long Rejected;
        public long BytesUp;
        public long BytesDown;

        /// <summary>Последняя причина отказа словами. Пусто — отказов не было.</summary>
        public string LastError = "";
    }

    /// <summary>
    /// HTTP-прокси для программ: `CONNECT` и обычный HTTP.
    ///
    /// ПОЧЕМУ НЕ SOCKS5. `HTTPS_PROXY` в Windows, curl, git, npm, pip и
    /// большинстве CLI понимают именно HTTP-прокси, и `CONNECT` для https —
    /// это то, что они посылают. SOCKS5 требует отдельной настройки в каждой
    /// программе и поддержки со стороны самой программы.
    ///
    /// ЧЕГО ЗДЕСЬ НЕТ И ПОЧЕМУ.
    ///   * TLS не терминируется. Мы туннель, а не man-in-the-middle: свой
    ///     сертификат пришлось бы ставить в доверенные, и это ломает
    ///     проверку подлинности сайтов — ровно то, от чего мы защищаем.
    ///   * Фейковых пакетов нет. `fake` требует raw-сокетов или инъекции через
    ///     WinDivert, а это администратор. Здесь только то, что делается
    ///     обычными `send()`: разрез, перестановка, срочный байт.
    /// </summary>
    public sealed class HttpProxyServer : IDisposable
    {
        // Сколько ждать строку запроса. Клиент, который подключился и молчит,
        // не должен занимать поток до таймаута простоя.
        private const int RequestTimeoutMs = 15000;

        // Сколько ждать TCP до цели. Больше — уже «висит», а не «медленно».
        private const int ConnectTimeoutMs = 10000;

        // Простой готового туннеля: 5 минут без единого байта — соединение
        // мёртвое (оборванный Wi-Fi оставляет сокет открытым), и держать его
        // незачем.
        private const int IdleTimeoutMs = 300000;

        // Строка запроса с заголовками. 8 КБ — с запасом на любой браузер.
        private const int MaxHeadBytes = 8192;

        // Сколько раз подряд пересоздавать слушающий сокет, прежде чем сдаться.
        // Безусловный выход оставлял _running=true и давал холостой цикл на
        // 100% CPU; бесконечное пересоздание — то же самое, только с логами.
        private const int MaxRestarts = 5;

        private readonly object _gate = new object();
        private readonly HttpProxyStats _stats = new HttpProxyStats();

        // Живые соединения: Stop() обязан закрыть их сокеты, иначе поток,
        // стоящий в Read(), провисит до таймаута простоя, и «выключено»
        // на экране будет неправдой.
        private readonly List<Conn> _conns = new List<Conn>();

        private HttpProxyConfig _config = new HttpProxyConfig();
        private TcpListener _listener;
        private Thread _acceptThread;

        // Реальный адрес с уже развёрнутым портом (порт 0 превращается в
        // конкретное число). Нужен, чтобы пересоздать listener на ТОМ ЖЕ порту.
        private IPEndPoint _endpoint;

        private volatile bool _running;
        private bool _disposed;

        /// <summary>Одно соединение: низ (программа), верх (цель) и поток разреза.</summary>
        private sealed class Conn
        {
            public TcpClient Client;
            public TcpClient Upstream;
            public Thread Thread;
            public Thread Pump;
        }

        /// <summary>Прокси слушает и принимает соединения.</summary>
        public bool IsRunning { get { lock (_gate) return _running; } }

        /// <summary>Порт, который реально слушается. 0 — не запущен.</summary>
        public int Port
        {
            get
            {
                lock (_gate)
                {
                    if (!_running || _listener == null) return 0;

                    try { return ((System.Net.IPEndPoint)_listener.LocalEndpoint).Port; }
                    catch { return 0; }
                }
            }
        }

        /// <summary>Снимок счётчиков. Копия, чтобы вызывающий не держал замок.</summary>
        public HttpProxyStats Stats
        {
            get
            {
                lock (_gate)
                {
                    HttpProxyStats copy = new HttpProxyStats();

                    copy.Total = _stats.Total;
                    copy.Active = _stats.Active;
                    copy.Rejected = _stats.Rejected;
                    copy.BytesUp = _stats.BytesUp;
                    copy.BytesDown = _stats.BytesDown;
                    copy.LastError = _stats.LastError;

                    return copy;
                }
            }
        }

        /// <summary>Прокси умер сам (порт заняли, сокет закрыт извне). Текст — причина.</summary>
        public event Action<string> Failed;

        /// <summary>
        /// Запустить. Возвращает null при успехе, иначе текст причины.
        ///
        /// Порт 0 — взять свободный (полезно в selftest, чтобы не зависеть
        /// от занятости 12334).
        /// </summary>
        public string Start(HttpProxyConfig config)
        {
            if (config == null) return "HTTP-прокси: не задана конфигурация";

            lock (_gate)
            {
                if (_disposed) return "HTTP-прокси уже закрыт (Dispose)";

                // Идемпотентно: повторный Start при работающем — не ошибка.
                // Второй listener на том же порту всё равно не встанет, а
                // сбрасывать рабочее соединение из-за повторного клика нельзя.
                if (_running) return null;
            }

            string bindText = (config.Bind ?? "").Trim();

            IPAddress address;
            if (!IPAddress.TryParse(bindText, out address))
                return "адрес прослушивания не разбирается: «" + bindText + "»";

            // Только эта машина (или явное «вся сеть»). Слушать произвольный
            // интерфейс молча — значит открыть прокси соседям по Wi-Fi.
            if (!address.Equals(IPAddress.Any) && !address.Equals(IPAddress.Loopback) &&
                !address.Equals(IPAddress.IPv6Loopback))
                return "слушать можно только 127.0.0.1 (или 0.0.0.0 по явному выбору), а не " + bindText;

            if (config.Port < 0 || config.Port > 65535)
                return "порт вне диапазона 0..65535: " + config.Port.ToString(CultureInfo.InvariantCulture);

            HttpProxyConfig copy = config.Clone();
            copy.Bind = bindText;

            TcpListener listener;
            string listenError;

            // Bind/Listen — вне замка: это системный вызов, а под _gate не
            // должно быть ничего, что может занять время.
            if (!TryListen(address, copy.Port, out listener, out listenError))
            {
                Log.Warn("PROXY", listenError);
                return listenError;
            }

            lock (_gate)
            {
                if (_disposed || _running)
                {
                    // Stop() или второй Start() успели раньше — наш сокет лишний.
                    try { listener.Stop(); } catch { }
                    return _disposed ? "HTTP-прокси уже закрыт (Dispose)" : null;
                }

                _listener = listener;
                _endpoint = (IPEndPoint)listener.LocalEndpoint;
                _config = copy;
                _stats.LastError = "";
                _running = true;

                _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "http-proxy-accept" };
                _acceptThread.Start();
            }

            int actualPort = Port;
            HttpProxyConfig shown = copy.Clone();
            shown.Port = actualPort;

            Log.Info("PROXY", "слушает " + Describe(shown));

            return null;
        }

        /// <summary>Остановить. Безопасно вызывать повторно.</summary>
        public void Stop()
        {
            TcpListener listener;
            Thread accept;
            List<Conn> conns;
            bool wasRunning;

            lock (_gate)
            {
                wasRunning = _running;

                _running = false;

                listener = _listener;
                _listener = null;

                accept = _acceptThread;
                _acceptThread = null;

                conns = new List<Conn>(_conns);
                _conns.Clear();

                // Обнуляем сразу: соединения уже закрываются ниже, а ждать,
                // пока каждый поток дойдёт до своего finally, нельзя — Stop()
                // обязан вернуться за доли секунды.
                _stats.Active = 0;
            }

            try { if (listener != null) listener.Stop(); } catch { }

            foreach (Conn conn in conns) CloseConn(conn);

            // Один ОБЩИЙ бюджет на все потоки. Join(1500) в цикле — это
            // N × 1500 мс, то есть ANR на телефоне при трёх-пяти сеансах;
            // у нас уже была эта грабля в TgProxyServer.Stop().
            Stopwatch watch = Stopwatch.StartNew();
            int budget = 1500;

            JoinWithin(accept, watch, budget);

            foreach (Conn conn in conns)
            {
                JoinWithin(conn.Thread, watch, budget);
                JoinWithin(conn.Pump, watch, budget);
            }

            if (wasRunning) Log.Info("PROXY", "остановлен");
        }

        public void Dispose()
        {
            if (_disposed) return;

            _disposed = true;
            Stop();
        }

        /// <summary>Строка для экрана и журнала: что включено и как этим пользоваться.</summary>
        public static string Describe(HttpProxyConfig config)
        {
            if (config == null) return "HTTP-прокси: не настроен";

            StringBuilder text = new StringBuilder();

            text.Append("HTTP-прокси ").Append(config.Bind).Append(':')
                .Append(config.Port.ToString(CultureInfo.InvariantCulture));

            text.Append(config.Desync ? ", свой разрез" : ", без своего разреза");

            if (config.Disorder) text.Append("+disorder");
            if (config.Oob) text.Append("+oob");

            text.Append(config.ResolveViaDoh ? ", имена через DoH" : ", имена системные");

            if (!string.IsNullOrEmpty(config.UpstreamSocks))
                text.Append(", через SOCKS5 ").Append(config.UpstreamSocks);

            return text.ToString();
        }

        // ------------------------------------------------------------------ приём

        /// <summary>
        /// Занять порт. Отдельно от Start, потому что вызывается дважды:
        /// при старте и при пересоздании упавшего сокета.
        /// </summary>
        private static bool TryListen(IPAddress address, int port, out TcpListener listener, out string error)
        {
            listener = null;
            error = null;

            TcpListener candidate = null;

            try
            {
                candidate = new TcpListener(address, port);

                // Явно запрещаем делить порт с чужим сокетом: иначе на Windows
                // два слушателя на одном порту «делят» соединения, и человек
                // разговаривает со старым экземпляром, не понимая почему
                // изменения не применяются. На Unix свойство может не
                // поддерживаться — там занятость всё равно видна по bind().
                try { candidate.Server.ExclusiveAddressUse = true; } catch { }

                candidate.Start(64);
                listener = candidate;
                return true;
            }
            catch (SocketException ex)
            {
                try { if (candidate != null) candidate.Stop(); } catch { }

                // Внятный текст вместо «взять следующий порт»: автоподбор
                // порта прячет двойной запуск — браузер говорит со старым
                // экземпляром, а настройки применяются в новом.
                if (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
                    error = "порт " + port.ToString(CultureInfo.InvariantCulture) +
                            " уже занят — возможно, HTTP-прокси уже запущен в другом экземпляре";
                else
                    error = "не удалось занять порт " + port.ToString(CultureInfo.InvariantCulture) +
                            ": " + ex.SocketErrorCode + " (" + ex.Message + ")";

                return false;
            }
            catch (Exception ex)
            {
                try { if (candidate != null) candidate.Stop(); } catch { }

                error = "не удалось открыть прослушивание на " + address + ":" + port + ": " + ex.Message;
                return false;
            }
        }

        /// <summary>
        /// Цикл приёма.
        ///
        /// Различаем два случая, и это важно: `AcceptTcpClient` бросает и когда
        /// мы сами закрыли listener в Stop(), и когда сокет умер извне. Если
        /// выходить в обоих — при первом же сбое `_running` остаётся true,
        /// поток умирает, а снаружи «включено, но не работает». Если крутиться
        /// в обоих — `SocketException` даёт холостой цикл на 100% CPU.
        /// </summary>
        private void AcceptLoop()
        {
            int restarts = 0;

            while (_running)
            {
                TcpListener listener;

                lock (_gate) listener = _listener;

                if (listener == null) break;

                TcpClient client;

                try
                {
                    client = listener.AcceptTcpClient();
                }
                catch (Exception ex)
                {
                    // Наш собственный Stop() закрыл сокет — тихий выход.
                    if (!_running) break;

                    restarts++;

                    string reason = DescribeSocketError(ex);
                    Log.Warn("PROXY", "приём соединений: " + reason);
                    NoteError("приём соединений: " + reason);

                    // Сокет упал, а мы живы — это не Stop, и молчать об этом
                    // нельзя: снаружи «включено», а приёма может уже не быть.
                    // Пересоздаём, но не бесконечно: 5 попыток подряд, потом
                    // сдаёмся с причиной (иначе холостой цикл на 100% CPU).
                    RaiseFailed("приём соединений: " + reason);

                    if (restarts > MaxRestarts)
                    {
                        _running = false;
                        StopListener();

                        NoteError("приём соединений остановлен: " + reason);
                        RaiseFailed("приём соединений остановлен после " +
                                    MaxRestarts.ToString(CultureInfo.InvariantCulture) +
                                    " попыток: " + reason);
                        break;
                    }

                    string recreateError;

                    if (!RecreateListener(out recreateError))
                    {
                        // Stop() мог успеть во время пересоздания — это не сбой,
                        // и пугать событием Failed тут нечем.
                        if (!_running) break;

                        _running = false;
                        StopListener();

                        NoteError("прослушивание не восстановлено: " + recreateError);
                        RaiseFailed("прослушивание не восстановлено: " + recreateError);
                        break;
                    }

                    // Пауза растёт: если порт держит кто-то чужой, не крутим
                    // попытки вхолостую и не забиваем журнал.
                    Thread.Sleep(200 * restarts);
                    continue;
                }

                restarts = 0;

                Conn conn = new Conn();
                conn.Client = client;

                lock (_gate)
                {
                    if (!_running)
                    {
                        // Stop() успел между Accept и регистрацией.
                        try { client.Close(); } catch { }
                        break;
                    }

                    _stats.Total++;
                    _stats.Active++;
                    _conns.Add(conn);
                }

                conn.Thread = new Thread(ClientLoop) { IsBackground = true, Name = "http-proxy-client" };
                conn.Thread.Start(conn);
            }
        }

        /// <summary>
        /// Пересоздать слушающий сокет после сбоя приёма.
        ///
        /// Сначала закрываем старый: два слушателя на одном порту не встанут,
        /// а «попробовать, не закрывая» даёт ту же AddressAlreadyInUse, то есть
        /// гарантированный провал восстановления.
        /// </summary>
        private bool RecreateListener(out string error)
        {
            error = null;

            IPEndPoint endpoint;

            lock (_gate) endpoint = _endpoint;

            if (endpoint == null)
            {
                error = "адрес прослушивания потерян";
                return false;
            }

            StopListener();

            TcpListener listener;

            // Порт берём РАЗВЁРНУТЫЙ: если при старте был 0, повторный 0 дал бы
            // другой порт, и программы, настроенные на прежний, потеряли бы нас.
            if (!TryListen(endpoint.Address, endpoint.Port, out listener, out error)) return false;

            lock (_gate)
            {
                if (!_running)
                {
                    try { listener.Stop(); } catch { }
                    return false;
                }

                _listener = listener;
            }

            Log.Info("PROXY", "прослушивание восстановлено на порту " +
                              endpoint.Port.ToString(CultureInfo.InvariantCulture));

            return true;
        }

        private void StopListener()
        {
            TcpListener listener;

            lock (_gate)
            {
                listener = _listener;
                _listener = null;
            }

            try { if (listener != null) listener.Stop(); } catch { }
        }

        // ------------------------------------------------------------------ соединение

        private void ClientLoop(object state)
        {
            Conn conn = state as Conn;

            if (conn == null) return;

            try
            {
                HandleConnection(conn);
            }
            catch (Exception ex)
            {
                Log.Debug("PROXY", "соединение закрыто с ошибкой: " + ex.Message);
            }
            finally
            {
                CloseConn(conn);

                lock (_gate)
                {
                    _conns.Remove(conn);
                    if (_stats.Active > 0) _stats.Active--;
                }
            }
        }

        private void HandleConnection(Conn conn)
        {
            HttpProxyConfig cfg = CurrentConfig();

            TcpClient client = conn.Client;

            // Nagle склеил бы куски разреза обратно в один пакет — и разрез
            // перестал бы существовать для того, кто смотрит на провод.
            client.NoDelay = true;

            NetworkStream down = client.GetStream();
            SetTimeout(down, RequestTimeoutMs);

            byte[] raw;

            if (!ReadHead(down, out raw))
            {
                Reject(down, "400 Bad Request", "запрос не прочитан: обрыв или больше 8 КБ");
                return;
            }

            int crlf = IndexOfCrlf(raw);

            if (crlf < 0)
            {
                Reject(down, "400 Bad Request", "в запросе нет строки запроса");
                return;
            }

            string requestLine = Encoding.ASCII.GetString(raw, 0, crlf);

            string host;
            int port;

            bool isConnect = ParseConnect(requestLine, out host, out port);

            // Заголовки для отправки наверх. Для CONNECT не нужны вовсе, для
            // обычного HTTP — с переписанной строкой запроса.
            byte[] outgoing = null;

            if (!isConnect)
            {
                string originLine;
                string uriHost;
                int uriPort;
                string parseError;

                if (!ParseAbsoluteRequest(requestLine, out uriHost, out uriPort,
                                          out originLine, out parseError))
                {
                    Reject(down, "400 Bad Request", "строка запроса не разобрана: " + parseError);
                    return;
                }

                host = uriHost;
                port = uriPort;

                // Переписываем ТОЛЬКО строку запроса, остальные байты заголовков
                // переносим как есть: имена, куки и прочее могут быть в UTF-8,
                // и декодировать их ради пересылки — значит испортить.
                byte[] line = Encoding.ASCII.GetBytes(originLine + "\r\n");
                int tail = raw.Length - (crlf + 2);

                outgoing = new byte[line.Length + tail];
                Buffer.BlockCopy(line, 0, outgoing, 0, line.Length);
                Buffer.BlockCopy(raw, crlf + 2, outgoing, line.Length, tail);
            }

            string connectError;
            TcpClient upstream = ConnectTarget(cfg, host, port, out connectError);

            if (upstream == null)
            {
                Reject(down, "502 Bad Gateway", connectError ?? ("цель " + host + " недоступна"));
                return;
            }

            conn.Upstream = upstream;
            upstream.NoDelay = true;

            NetworkStream up = upstream.GetStream();

            if (isConnect)
            {
                // После 200 клиент начинает TLS. Дальше это чистый поток байт:
                // никакого HTTP здесь больше нет и разбирать нечего.
                byte[] ok = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection established\r\n\r\n");
                down.Write(ok, 0, ok.Length);
                down.Flush();
            }
            else
            {
                up.Write(outgoing, 0, outgoing.Length);
                up.Flush();

                // Голову обычного запроса пересылаем здесь, а не в PumpUp,
                // поэтому и в счётчик её кладём здесь: иначе «вверх» показывал
                // бы только тело, и цифра расходилась бы с реальным трафиком.
                AddBytes(true, outgoing.Length);
            }

            SetTimeout(down, IdleTimeoutMs);
            SetTimeout(up, IdleTimeoutMs);

            // Обратное направление — отдельным потоком; текущий занят прямым.
            Thread pump = new Thread(delegate () { PumpUp(conn, down, up, cfg); })
            {
                IsBackground = true,
                Name = "http-proxy-up"
            };

            conn.Pump = pump;
            pump.Start();

            PumpDown(conn, up, down);
        }

        /// <summary>Программа → цель. Здесь и только здесь режется первый пакет.</summary>
        private void PumpUp(Conn conn, NetworkStream down, NetworkStream up, HttpProxyConfig cfg)
        {
            byte[] buffer = new byte[16 * 1024];
            bool first = true;

            try
            {
                while (_running)
                {
                    int n = down.Read(buffer, 0, buffer.Length);
                    if (n <= 0) break;

                    if (first)
                    {
                        first = false;
                        SendFirst(conn.Upstream, up, buffer, n, cfg);
                    }
                    else
                    {
                        up.Write(buffer, 0, n);
                        up.Flush();
                    }

                    AddBytes(true, n);
                }
            }
            catch { }
            finally
            {
                // Полузакрытие, а не Close: сервер должен увидеть EOF, но ответ
                // ещё идёт в обратную сторону, и закрывать сокет рано.
                try { conn.Upstream.Client.Shutdown(SocketShutdown.Send); } catch { }
            }
        }

        /// <summary>Цель → программа.</summary>
        private void PumpDown(Conn conn, NetworkStream up, NetworkStream down)
        {
            byte[] buffer = new byte[16 * 1024];

            try
            {
                while (_running)
                {
                    int n = up.Read(buffer, 0, buffer.Length);
                    if (n <= 0) break;

                    down.Write(buffer, 0, n);
                    down.Flush();

                    AddBytes(false, n);
                }
            }
            catch { }
            finally
            {
                try { conn.Client.Client.Shutdown(SocketShutdown.Send); } catch { }
            }
        }

        /// <summary>
        /// Отправить первый пакет по выбранной технике.
        ///
        /// Всё, что здесь происходит, — обычные `send()` на уже открытом сокете:
        /// ни raw-сокетов, ни администратора. Порядок важен и повторяет
        /// проверенный на телефоне `Socks5Proxy.SendFirst`.
        /// </summary>
        private static void SendFirst(TcpClient client, NetworkStream stream, byte[] data, int length,
                                      HttpProxyConfig cfg)
        {
            bool tls = length >= 2 && data[0] == 0x16 && data[1] == 0x03;

            // Режем ТОЛЬКО TLS ClientHello. Произвольный HTTP-запрос резать
            // бессмысленно (DPI не принимает по нему решения о блокировке) и
            // опасно: разрезанный запрос — это запрос, которого сервер не
            // понял, и ответ будет 400 на ровном месте.
            if (cfg == null || !cfg.Desync || length < 3 || !tls)
            {
                SendAll(stream, data, 0, length);
                return;
            }

            int[] cuts = NormalizePositions(cfg.Positions, length);

            if (cuts.Length == 0)
            {
                SendAll(stream, data, 0, length);
                return;
            }

            // 1. disorder: хвост уходит раньше головы. DPI видит продолжение
            //    потока, начало приходит вторым и уже не складывается в
            //    законченное рукопожатие.
            if (cfg.Disorder)
            {
                int last = cuts[cuts.Length - 1];
                SendAll(stream, data, last, length - last);
            }

            // 2. срочный байт: у получателя в потоке появляется «дырка»,
            //    из-за которой склейка кусков снова не даёт целого ClientHello.
            //    Отправляем копию первого байта: настоящий поток при этом
            //    остаётся целым (иначе TLS не соберётся на той стороне).
            if (cfg.Oob)
            {
                try { client.Client.Send(data, 0, 1, SocketFlags.OutOfBand); }
                catch { }
            }

            // 3. настоящие куски по позициям: [0, cut1), [cut1, cut2), ... конец.
            int start = 0;

            foreach (int cut in cuts)
            {
                if (cut <= start) continue;

                SendAll(stream, data, start, cut - start);
                start = cut;
            }

            if (start < length) SendAll(stream, data, start, length - start);
        }

        /// <summary>
        /// Один кусок — один `send()`. NetworkStream не буферизует, поэтому
        /// Write сразу уходит в сокет, а Flush здесь для ясности намерения.
        /// </summary>
        private static void SendAll(NetworkStream stream, byte[] data, int offset, int count)
        {
            if (count <= 0) return;

            stream.Write(data, offset, count);
            stream.Flush();
        }

        // ------------------------------------------------------------------ резолв и соединение

        /// <summary>
        /// Адрес цели: свой DoH, а при его отказе — системный резолвер.
        ///
        /// Это и есть лечение подмены DNS: системный ответ может быть
        /// заглушкой, а DoH отдаёт настоящий адрес. Но если DoH сам заблокирован,
        /// прокси не имеет права молча не работать — он падает на системный
        /// резолвер и говорит об этом в LastError.
        /// </summary>
        private bool ResolveHost(HttpProxyConfig cfg, string host, out IPAddress address, out string error)
        {
            address = null;
            error = null;

            string plain = StripBrackets(host);

            IPAddress direct;

            if (IPAddress.TryParse(plain, out direct))
            {
                // Уже адрес: DoH ничего не добавит, а лишний запрос — задержка.
                address = direct;
                return true;
            }

            if (cfg != null && cfg.ResolveViaDoh)
            {
                List<IPAddress> found = Doh.Resolve(plain, 4000);

                IPAddress v4 = PickFamily(found, AddressFamily.InterNetwork);
                IPAddress v6 = PickFamily(found, AddressFamily.InterNetworkV6);

                // IPv4 первым: он работает везде, а IPv6 на половине провайдеров
                // есть только на бумаге.
                if (v4 != null) { address = v4; return true; }
                if (v6 != null) { address = v6; return true; }

                NoteError("DoH не ответил для " + plain + " — резолвлю системным DNS");
                Log.Warn("PROXY", "DoH не ответил для " + plain + ", резолвлю системным DNS");
            }

            try
            {
                IPAddress[] all = Dns.GetHostAddresses(plain);

                IPAddress fallback4 = null;
                IPAddress fallback6 = null;

                foreach (IPAddress one in all)
                {
                    if (one.AddressFamily == AddressFamily.InterNetwork && fallback4 == null) fallback4 = one;
                    else if (one.AddressFamily == AddressFamily.InterNetworkV6 && fallback6 == null) fallback6 = one;
                }

                if (fallback4 != null) { address = fallback4; return true; }
                if (fallback6 != null) { address = fallback6; return true; }

                error = "имя " + plain + " не дало ни одного адреса";
                return false;
            }
            catch (Exception ex)
            {
                error = "имя " + plain + " не разрешилось: " + ex.Message;
                return false;
            }
        }

        /// <summary>
        /// Открыть соединение с целью: напрямую по адресу или через локальный SOCKS5.
        /// </summary>
        private TcpClient ConnectTarget(HttpProxyConfig cfg, string host, int port, out string error)
        {
            error = null;

            if (cfg != null && !string.IsNullOrEmpty(cfg.UpstreamSocks))
            {
                string proxyHost;
                int proxyPort;

                if (!Socks5Client.TryParse(cfg.UpstreamSocks, out proxyHost, out proxyPort))
                {
                    error = "UpstreamSocks не разбирается как host:port — «" + cfg.UpstreamSocks + "»";
                    return null;
                }

                // Передаём ИМЯ, а не свой адрес: SOCKS5-обход (ciadpi) резолвит
                // через свою сторону, и подмена имени нашим IP отобрала бы у
                // него ровно ту возможность, ради которой он и нужен.
                TcpClient through = Socks5Client.Connect(proxyHost, proxyPort, host, port,
                                                         ConnectTimeoutMs, out error);

                if (through == null) return null;

                try { through.NoDelay = true; } catch { }

                return through;
            }

            IPAddress address;

            if (!ResolveHost(cfg, host, out address, out error)) return null;

            TcpClient client = null;

            try
            {
                client = new TcpClient(address.AddressFamily);
                client.NoDelay = true;

                // BeginConnect + WaitOne: у TcpClient.Connect нет таймаута, и
                // молчащий адрес держал бы поток минутами.
                IAsyncResult ar = client.BeginConnect(address, port, null, null);

                if (!ar.AsyncWaitHandle.WaitOne(ConnectTimeoutMs))
                {
                    try { client.Close(); } catch { }
                    error = host + ":" + port.ToString(CultureInfo.InvariantCulture) +
                            " (" + address + ") — таймаут TCP";
                    return null;
                }

                client.EndConnect(ar);

                return client;
            }
            catch (Exception ex)
            {
                try { if (client != null) client.Close(); } catch { }

                error = host + ":" + port.ToString(CultureInfo.InvariantCulture) +
                        " (" + address + ") — " + DescribeSocketError(ex);
                return null;
            }
        }

        // ------------------------------------------------------------------ разбор запроса

        /// <summary>
        /// Прочитать заголовки до пустой строки, не залезая в тело.
        ///
        /// Читаем по одному байту намеренно: всё, что после `\r\n\r\n`, — это
        /// уже тело запроса или TLS-рукопожатие, и «заглянуть вперёд» буфером
        /// значит съесть чужие байты, которые вернуть в поток некуда.
        /// </summary>
        private static bool ReadHead(NetworkStream stream, out byte[] raw)
        {
            raw = new byte[0];

            List<byte> buffer = new List<byte>(512);
            byte[] one = new byte[1];

            while (buffer.Count < MaxHeadBytes)
            {
                int n;

                try { n = stream.Read(one, 0, 1); }
                catch { return false; }

                if (n <= 0) return false;

                buffer.Add(one[0]);

                int count = buffer.Count;

                bool end = count >= 4 &&
                           buffer[count - 4] == (byte)'\r' && buffer[count - 3] == (byte)'\n' &&
                           buffer[count - 2] == (byte)'\r' && buffer[count - 1] == (byte)'\n';

                // Некоторые клиенты шлют голый LF — это не повод отказывать.
                if (!end && count >= 2 &&
                    buffer[count - 2] == (byte)'\n' && buffer[count - 1] == (byte)'\n')
                    end = true;

                if (end)
                {
                    raw = buffer.ToArray();
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// `GET http://host:port/path HTTP/1.1` → `GET /path HTTP/1.1`.
        ///
        /// Прокси обязан переписать absolute-URI в origin-form: сервер ждёт
        /// путь и `Host`, а не полный URL. Оставить URL — значит получить 400
        /// от половины серверов и «не тот ресурс» от остальных.
        /// </summary>
        private static bool ParseAbsoluteRequest(string line, out string host, out int port,
                                                 out string originLine, out string error)
        {
            host = "";
            port = 0;
            originLine = "";
            error = "";

            string[] parts = (line ?? "").Trim().Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);

            if (parts.Length < 3)
            {
                error = "строка запроса короче трёх токенов";
                return false;
            }

            string method = parts[0];
            string uri = parts[1];
            string version = parts[2];

            if (!uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                error = "поддерживается только http:// (для https нужен CONNECT), а пришло «" + uri + "»";
                return false;
            }

            string rest = uri.Substring(7);

            int slash = rest.IndexOfAny(new char[] { '/', '?' });

            string authority = slash < 0 ? rest : rest.Substring(0, slash);
            string path = slash < 0 ? "/" : rest.Substring(slash);

            if (path.Length > 0 && path[0] == '?') path = "/" + path;

            // `user:pass@host` — логин нам не нужен, а имя целиком сломало бы резолв.
            int at = authority.LastIndexOf('@');

            if (at >= 0) authority = authority.Substring(at + 1);

            if (authority.Length == 0)
            {
                error = "в адресе нет имени";
                return false;
            }

            string hostPart = authority;
            int portPart = -1;

            if (authority[0] == '[')
            {
                // IPv6 в скобках: [::1]:8080
                int close = authority.IndexOf(']');

                if (close < 0)
                {
                    error = "незакрытая скобка в адресе";
                    return false;
                }

                hostPart = authority.Substring(0, close + 1);

                if (close + 1 < authority.Length)
                {
                    if (authority[close + 1] != ':')
                    {
                        error = "мусор после адреса";
                        return false;
                    }

                    if (!int.TryParse(authority.Substring(close + 2), NumberStyles.None,
                                      CultureInfo.InvariantCulture, out portPart))
                    {
                        error = "порт не число";
                        return false;
                    }
                }
            }
            else
            {
                int colon = authority.LastIndexOf(':');

                if (colon > 0)
                {
                    hostPart = authority.Substring(0, colon);

                    if (!int.TryParse(authority.Substring(colon + 1), NumberStyles.None,
                                      CultureInfo.InvariantCulture, out portPart))
                    {
                        error = "порт не число";
                        return false;
                    }
                }
            }

            if (portPart < 0)
            {
                port = 80;
            }
            else
            {
                if (portPart < 1 || portPart > 65535)
                {
                    error = "порт вне диапазона";
                    return false;
                }

                port = portPart;
            }

            if (!IsSafeHost(hostPart))
            {
                error = "недопустимое имя: " + hostPart;
                return false;
            }

            host = hostPart;
            originLine = method + " " + path + " " + version;

            return true;
        }

        // ------------------------------------------------------------------ мелочи

        private void Reject(NetworkStream down, string status, string reason)
        {
            NoteError(reason);

            lock (_gate) _stats.Rejected++;

            Log.Debug("PROXY", "отказ: " + reason);

            try
            {
                byte[] body = Encoding.UTF8.GetBytes(reason ?? "");

                string head = "HTTP/1.1 " + status +
                              "\r\nContent-Type: text/plain; charset=utf-8" +
                              "\r\nContent-Length: " + body.Length.ToString(CultureInfo.InvariantCulture) +
                              "\r\nConnection: close\r\n\r\n";

                byte[] headBytes = Encoding.ASCII.GetBytes(head);

                down.Write(headBytes, 0, headBytes.Length);
                down.Write(body, 0, body.Length);
                down.Flush();
            }
            catch { }
        }

        private HttpProxyConfig CurrentConfig()
        {
            lock (_gate) return _config ?? new HttpProxyConfig();
        }

        private void AddBytes(bool up, int count)
        {
            if (count <= 0) return;

            lock (_gate)
            {
                if (up) _stats.BytesUp += count;
                else _stats.BytesDown += count;
            }
        }

        private void NoteError(string reason)
        {
            if (string.IsNullOrEmpty(reason)) return;

            lock (_gate) _stats.LastError = reason;
        }

        private void RaiseFailed(string reason)
        {
            Action<string> handler = Failed;

            if (handler == null) return;

            try { handler(reason); }
            catch (Exception ex) { Log.Debug("PROXY", "обработчик Failed упал: " + ex.Message); }
        }

        private static void CloseConn(Conn conn)
        {
            if (conn == null) return;

            try { if (conn.Client != null) conn.Client.Close(); } catch { }
            try { if (conn.Upstream != null) conn.Upstream.Close(); } catch { }
        }

        private static void JoinWithin(Thread thread, Stopwatch watch, int budget)
        {
            if (thread == null || thread == Thread.CurrentThread) return;

            int left = budget - (int)watch.ElapsedMilliseconds;

            if (left <= 0) return;

            try { thread.Join(left); } catch { }
        }

        private static void SetTimeout(NetworkStream stream, int milliseconds)
        {
            if (stream == null) return;

            // MemoryStream и подобные ReadTimeout не поддерживают — там это
            // исключение, а не отсутствие таймаута.
            try { if (stream.CanTimeout) stream.ReadTimeout = milliseconds; } catch { }
        }

        private static int IndexOfCrlf(byte[] raw)
        {
            if (raw == null) return -1;

            for (int i = 0; i + 1 < raw.Length; i++)
            {
                if (raw[i] == (byte)'\r' && raw[i + 1] == (byte)'\n') return i;
                if (raw[i] == (byte)'\n') return i;
            }

            return -1;
        }

        private static string StripBrackets(string host)
        {
            string value = (host ?? "").Trim();

            if (value.Length >= 2 && value[0] == '[' && value[value.Length - 1] == ']')
                return value.Substring(1, value.Length - 2);

            return value;
        }

        private static IPAddress PickFamily(List<IPAddress> list, AddressFamily family)
        {
            if (list == null) return null;

            foreach (IPAddress one in list)
                if (one != null && one.AddressFamily == family) return one;

            return null;
        }

        /// <summary>Причина сбоя сокета человеческими словами, а не именем класса.</summary>
        private static string DescribeSocketError(Exception ex)
        {
            if (ex == null) return "неизвестная ошибка";

            SocketException se = ex as SocketException;

            if (se == null && ex.InnerException != null) se = ex.InnerException as SocketException;

            if (se == null) return ex.Message;

            switch (se.SocketErrorCode)
            {
                case SocketError.ConnectionRefused: return "отказ в соединении";
                case SocketError.TimedOut: return "таймаут";
                case SocketError.HostUnreachable: return "узел недоступен";
                case SocketError.NetworkUnreachable: return "сеть недоступна";
                case SocketError.ConnectionReset: return "соединение сброшено";
                case SocketError.AddressAlreadyInUse: return "адрес уже занят";
                default: return se.SocketErrorCode + " (" + se.Message + ")";
            }
        }

        // ------------------------------------------------------------------ разбор

        /// <summary>
        /// Разобрать строку запроса `CONNECT host:port HTTP/1.1`.
        ///
        /// public и чистая: это единственное место, где мы верим тому, что
        /// прислала программа, и его надо проверять тестом на подготовленных
        /// данных, а не надеяться на удачный клиент.
        ///
        /// Отказы: не CONNECT, нет порта, порт вне 1..65535, пустое имя,
        /// имя с мусором (пробелы, `..`, `/`). Последнее — не педантизм:
        /// имя уходит в резолвер и в сокет, и `host:port/../x` не должно
        /// доехать никуда.
        /// </summary>
        public static bool ParseConnect(string line, out string host, out int port)
        {
            host = "";
            port = 0;

            if (string.IsNullOrEmpty(line)) return false;

            string value = line.Trim();

            // `CONNECT host:port HTTP/1.1` — три токена, третий начинается с HTTP/
            string[] parts = value.Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);

            if (parts.Length < 2) return false;
            if (!string.Equals(parts[0], "CONNECT", StringComparison.OrdinalIgnoreCase)) return false;

            string target = parts[1];

            int colon = target.LastIndexOf(':');

            if (colon <= 0 || colon == target.Length - 1) return false;

            host = target.Substring(0, colon).Trim();
            string portText = target.Substring(colon + 1).Trim();

            if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port))
                return false;

            if (port < 1 || port > 65535) return false;
            if (!IsSafeHost(host)) return false;

            return true;
        }

        /// <summary>
        /// Годится ли имя как адрес назначения.
        ///
        /// Разрешены буквы, цифры, дефис, точка и двоеточие (IPv6 в скобках
        /// снимаются до проверки). Всё остальное — отказ: имя уходит в DoH и
        /// в сокет, и пробел, слэш или `..` там означают не то, что кажется.
        /// </summary>
        public static bool IsSafeHost(string host)
        {
            if (string.IsNullOrEmpty(host)) return false;
            if (host.Length > 253) return false;

            string value = host.Trim();

            // `[::1]` — IPv6 в скобках, как в URL
            if (value.Length >= 2 && value[0] == '[' && value[value.Length - 1] == ']')
                value = value.Substring(1, value.Length - 2);

            if (value.Length == 0) return false;

            // `..` в имени — это попытка вылезти куда-то, где нас не ждут
            if (value.Contains("..")) return false;

            foreach (char c in value)
            {
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                          (c >= '0' && c <= '9') || c == '-' || c == '.' || c == ':' ||
                          c == '_';

                if (!ok) return false;
            }

            return true;
        }

        /// <summary>
        /// Где резать первый пакет.
        ///
        /// public и чистая: от этого зависит, сработает обход или нет, и
        /// проверять это надо без сети. Правила:
        ///   * ничего не режем на длине меньше 3 байт — резать нечего;
        ///   * позиция должна быть внутри пакета (0 &lt; pos &lt; length);
        ///   * повторы отбрасываются, порядок сохраняется;
        ///   * пустой результат означает «не резать» — вызывающий шлёт целиком.
        /// </summary>
        public static int[] NormalizePositions(int[] positions, int length)
        {
            if (positions == null || positions.Length == 0) return new int[0];
            if (length < 3) return new int[0];

            List<int> result = new List<int>();

            foreach (int pos in positions)
            {
                if (pos <= 0 || pos >= length) continue;
                if (result.Contains(pos)) continue;

                result.Add(pos);
            }

            result.Sort();

            return result.ToArray();
        }

        /// <summary>
        /// Меньше этого резать не стоит: первый сегмент в 1–10 байт
        /// выглядит как обрыв, а не как начало рукопожатия.
        ///
        /// ВАЖНО, ЧТО ПОКАЗАЛ ЗАМЕР 04.12.2026 (движок ВЫКЛЮЧЕН, драйвер
        /// WinDivert выгружен — проверено `sc query`):
        ///
        ///   без разреза  5 из 8 сайтов
        ///   разрез pos=1 5 из 8   (те же самые)
        ///   разрез pos=20 5 из 8  (те же самые)
        ///
        /// То есть **разрез здесь не пробивает ничего**: youtube и discord
        /// падают во всех трёх режимах. Это совпадает с замером на Android
        /// (split1/2/multisplit = 2 из 5, как без обхода). Ценность прокси
        /// не в разрезе, а в резолве через DoH — см. README.
        ///
        /// Более ранний замер показывал «pos=1 ломает, pos=20 работает»,
        /// но он был **испорчен**: движок тогда работал, и наш разрез
        /// накладывался на desync движка — то есть мерили двойной разрез.
        /// Урок: перед замером проверять, что процесс действительно убит,
        /// а не только что `taskkill` вернул 0.
        ///
        /// Поэтому граница оставлена как защита от заведомо вредного
        /// значения, а не как обещание обхода.
        /// </summary>
        public const int MinSafeCut = 12;

        /// <summary>Позиция по умолчанию, когда безопасной взять неоткуда.</summary>
        public const int DefaultCut = 20;

        /// <summary>
        /// Оставить только позиции, которые не вредят: не меньше
        /// <see cref="MinSafeCut"/>. Пусто — вернуть значение по умолчанию.
        ///
        /// public и чистая, потому что это правило — про измеренное поведение
        /// сети, а не про удобство: его надо проверять тестом на подготовленных
        /// данных, а не надеяться, что кто-то не передаст `1`.
        /// </summary>
        public static int[] SafePositions(int[] positions)
        {
            List<int> result = new List<int>();

            if (positions != null)
            {
                foreach (int pos in positions)
                {
                    if (pos < MinSafeCut) continue;
                    if (pos > 65535) continue;
                    if (result.Contains(pos)) continue;

                    result.Add(pos);
                }
            }

            result.Sort();

            return result.Count > 0 ? result.ToArray() : new int[] { DefaultCut };
        }
    }
}
