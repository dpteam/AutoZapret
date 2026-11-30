using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using AutoZapret.Core;

namespace AutoZapret.Proxy
{
    /// <summary>
    /// Байтовый поток поверх WebSocket.
    ///
    /// Зачем: внешний релей (Cloudflare Worker и любой похожий) отдаёт «TCP через
    /// WebSocket». Telegram ждёт поверх этого TCP обычный TLS, а мы умеем только
    /// WsClient. Этот класс — прослойка: снаружи обычный Stream (его съест
    /// SslStream), внутри — бинарные кадры WebSocket.
    ///
    /// Обмен строго односторонний в каждую сторону: один читатель, один писатель.
    /// Так и работает Bridge, поэтому блокировки нужны только на запись.
    /// </summary>
    internal sealed class WsStream : Stream
    {
        private readonly WsClient _ws;
        private readonly object _writeGate = new object();

        private byte[] _pending = new byte[0];
        private int _pendingOffset;
        private bool _closed;
        private bool _checkedFirst;

        private int _readTimeoutMs = Timeout.Infinite;
        private int _writeTimeoutMs = 15000;

        public WsStream(WsClient ws)
        {
            _ws = ws;
        }

        public override bool CanRead { get { return true; } }
        public override bool CanWrite { get { return true; } }
        public override bool CanSeek { get { return false; } }
        public override long Length { get { throw new NotSupportedException(); } }

        public override long Position
        {
            get { throw new NotSupportedException(); }
            set { throw new NotSupportedException(); }
        }

        /// <summary>
        /// Таймаут чтения. -1 (Timeout.Infinite) — ждать сколько нужно: сессия
        /// Telegram может молчать минутами, и обрывать её по «нет данных 15 с»
        /// нельзя. Закрытие приходит как EOF от WsClient, а не как таймаут.
        /// </summary>
        public override int ReadTimeout
        {
            get { return _readTimeoutMs; }
            set { _readTimeoutMs = value; }
        }

        public override int WriteTimeout
        {
            get { return _writeTimeoutMs; }
            set { _writeTimeoutMs = value; }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count <= 0) return 0;

            if (_pendingOffset >= _pending.Length)
            {
                if (_closed) return 0;

                byte[] message = _ws.ReceiveMessage(_readTimeoutMs);

                if (message == null || message.Length == 0)
                {
                    _closed = true;
                    return 0;
                }

                _pending = message;
                _pendingOffset = 0;
            }

            // Первый байт от релея обязан быть 0x16 (TLS handshake).
            //
            // Старый воркер при ошибке соединения шлёт ТЕКСТ в тот же поток,
            // где идёт TLS: клиент видит «HTTP/1.1 400 Bad Request» посреди
            // рукопожатия и падает с невнятным «wrong version number». Ловим
            // это на первом же чтении и сохраняем текст целиком — он и есть
            // причина отказа, названная самим воркером.
            if (!_checkedFirst)
            {
                _checkedFirst = true;

                byte first = _pending[_pendingOffset];

                if (first != 0x16 && first >= 0x20 && first <= 0x7E)
                {
                    int length = Math.Min(_pending.Length, 300);
                    EarlyText = Encoding.UTF8.GetString(_pending, 0, length).Trim();

                    _closed = true;
                    throw new IOException("релей прислал текст вместо TLS");
                }
            }

            int n = Math.Min(count, _pending.Length - _pendingOffset);

            Buffer.BlockCopy(_pending, _pendingOffset, buffer, offset, n);
            _pendingOffset += n;

            return n;
        }

        /// <summary>
        /// Текст, который релей прислал вместо TLS. null — данные нормальные.
        /// </summary>
        public string EarlyText { get; private set; }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (count <= 0) return;
            if (_closed) throw new IOException("туннель закрыт");

            // Режем на кадры. 32 КБ — с запасом ниже лимита Cloudflare на
            // сообщение; TLS-записи и так не больше 16 КБ, но SslStream может
            // собрать несколько в один Write.
            const int Chunk = 32 * 1024;

            lock (_writeGate)
            {
                int sent = 0;

                while (sent < count)
                {
                    int size = Math.Min(Chunk, count - sent);
                    byte[] part = new byte[size];

                    Buffer.BlockCopy(buffer, offset + sent, part, 0, size);

                    if (!_ws.SendBinary(part, _writeTimeoutMs))
                    {
                        _closed = true;
                        throw new IOException("кадр не отправлен: соединение с релеем закрыто");
                    }

                    sent += size;
                }
            }
        }

        public override void Flush()
        {
            // WsClient отправляет кадр сразу, буферизации нет
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        protected override void Dispose(bool disposing)
        {
            // Закрытие закрывает ВСЮ цепочку: WsClient -> TLS к релею -> TCP.
            // Иначе сессия Telegram утекала бы вместе с сокетом.
            if (disposing && !_closed)
            {
                _closed = true;
                try { _ws.Close(); } catch { }
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Внешний релей: TCP-туннель через WebSocket.
    ///
    /// Схема:
    ///   мы -> wss://релей/?host=kws2.web.telegram.org&amp;port=443
    ///      -> релей открывает TCP к Telegram
    ///      -> мы по этому туннелю делаем TLS и обычный WS-апгрейд /apiws
    ///
    /// То есть релей — «розетка»: он не видит ни MTProto, ни содержимого TLS.
    /// Это единственный способ пробить сеть, где `kws*.web.telegram.org`
    /// блокируется на уровне адреса: адрес релея другой.
    /// </summary>
    public static class WsTunnel
    {
        /// <summary>
        /// Открывает туннель и возвращает TLS-поток уже к Telegram.
        /// Возвращает null (и текст ошибки), если релей не ответил.
        ///
        /// `relayPort` — порт самого РЕЛЕЯ (443 — TLS, 80 — без TLS), а не
        /// порт Telegram: `targetPort` остаётся 443 всегда. 0 — взять из
        /// адреса релея (`wss://` → 443, `ws://` → 80).
        /// </summary>
        public static SslStream Connect(string relay, string targetHost, int targetPort,
                                        int timeoutMs, out TcpClient tcp, out string error,
                                        string upstreamSocks = null, int relayPort = 0)
        {
            tcp = null;
            error = null;

            Uri uri;

            if (!BuildUri(relay, targetHost, targetPort, out uri, out error, relayPort)) return null;

            // Порт самого релея: у `ws://` по умолчанию 80, у `wss://` — 443.
            int connectPort = ResolvePort(uri);

            TcpClient client = null;
            WsClient ws = null;
            WsStream tunnelStream = null;

            try
            {
                // Релей может быть недоступен напрямую (на Android обход — это
                // локальный SOCKS5, а не системный перехват). Проводим его
                // через тот же обход, что и остальное.
                string socksError = null;

                if (!string.IsNullOrEmpty(upstreamSocks))
                {
                    string proxyHost;
                    int proxyPort;

                    if (Socks5Client.TryParse(upstreamSocks, out proxyHost, out proxyPort))
                    {
                        client = Socks5Client.Connect(proxyHost, proxyPort, uri.Host,
                                                      connectPort,
                                                      timeoutMs, out socksError);
                    }
                    else
                    {
                        socksError = "адрес обхода не разобран: " + upstreamSocks;
                    }
                }
                else
                {
                    client = new TcpClient();
                    client.NoDelay = true;

                    IAsyncResult ar = client.BeginConnect(uri.Host, connectPort, null, null);

                    if (!ar.AsyncWaitHandle.WaitOne(timeoutMs))
                    {
                        client.Close();
                        error = uri.Host + ": таймаут TCP до релея";
                        return null;
                    }

                    client.EndConnect(ar);
                }

                if (client == null)
                {
                    error = uri.Host + ": " + (socksError ?? "не удалось подключиться");
                    return null;
                }

                // Релей может быть и `ws://` (свой сервер в локальной сети,
                // отладка, а теперь и запасной порт 80). Тогда TLS до релея
                // не нужен — только до Telegram.
                //
                // ВАЖНО про 80: сертификат релея там не проверяется, потому
                // что TLS нет вовсе. Это осознанно: замер 30.11.2026 показал,
                // что 443 до Cloudflare режут таймаутом, а 80 отвечает за
                // 100 мс. Содержимое всё равно зашифровано MTProto
                // (obfuscated2), а TLS до самого Telegram идёт ПОВЕРХ туннеля
                // и проверяется строго — подмена видна на этой проверке.
                Stream outerStream = client.GetStream();

                if (uri.Scheme.Equals("wss", StringComparison.OrdinalIgnoreCase))
                {
                    // Цепочку проверяем, но имя — нет: релей это Cloudflare
                    // Worker или свой сервер, а не Telegram (см. ValidateRelay).
                    SslStream outer = new SslStream(client.GetStream(), false, GatewayCheck.ValidateRelay);

                    // Рукопожатие ограничено по времени: у SslStream своих
                    // таймаутов нет, он берёт их у сокета, а у NetworkStream
                    // по умолчанию их нет вовсе. Без этого «TCP прошёл, TLS
                    // режут» стоит ~19 с на попытку (замер 30.11.2026), и
                    // запасной порт 80 проверялся бы уже после того, как
                    // Telegram показал «соединение…».
                    NetworkStream rawOuter = (NetworkStream)client.GetStream();
                    rawOuter.ReadTimeout = timeoutMs;
                    rawOuter.WriteTimeout = timeoutMs;

                    try
                    {
                        try
                        {
                            outer.AuthenticateAsClient(uri.Host);
                        }
                        finally
                        {
                            // Снятие таймаутов — в try: закрытый сокет не
                            // должен подменять настоящую причину отказа
                            // (ObjectDisposedException вместо текста TLS).
                            try
                            {
                                rawOuter.ReadTimeout = Timeout.Infinite;
                                rawOuter.WriteTimeout = Timeout.Infinite;
                            }
                            catch { }
                        }
                    }
                    catch (Exception ex)
                    {
                        try { outer.Dispose(); } catch { }
                        client.Close();

                        error = "TLS до релея " + uri.Host + ": " + ex.Message +
                                ". Если у релея самоподписанный сертификат — нужен " +
                                "действительный (Cloudflare выдаёт его сам)";
                        return null;
                    }

                    outerStream = outer;
                }

                string wsError;
                ws = WsClient.Connect(outerStream, uri.Host, uri.PathAndQuery, timeoutMs, out wsError);

                if (ws == null)
                {
                    try { outerStream.Dispose(); } catch { }
                    client.Close();
                    error = uri.Host + ": " + wsError;
                    return null;
                }

                Stream tunnel = new WsStream(ws);
                tunnelStream = (WsStream)tunnel;

                // Поверх туннеля — настоящий TLS к Telegram.
                //
                // Здесь проверка СТРОГАЯ: сертификат обязан быть от Telegram.
                // Раньше стояло `delegate { return true; }`, то есть принимался
                // любой — и комментарий рядом обещал проверку, которой не было.
                // Результат: релей, открывший TCP не туда, или локальный
                // перехватчик давали «успешный» TLS и потом непонятную ошибку.
                SslStream telegram = new SslStream(tunnel, false, GatewayCheck.ValidateTelegram);

                try
                {
                    telegram.AuthenticateAsClient(targetHost);
                }
                catch (Exception ex)
                {
                    // Достаём сертификат, чтобы назвать, к кому мы попали.
                    string seen = "";

                    try
                    {
                        if (telegram.RemoteCertificate != null)
                            seen = GatewayCheck.Describe(telegram.RemoteCertificate);
                    }
                    catch { }

                    try { telegram.Dispose(); } catch { }
                    try { tunnel.Dispose(); } catch { }
                    try { client.Close(); } catch { }

                    error = "TLS до " + targetHost + " не подтверждён: " +
                            (seen.Length > 0
                                ? "сертификат не от Telegram (есть: " + seen + ")"
                                : ex.Message) +
                            ". Соединение ведёт не в Telegram — проверьте релей";

                    return null;
                }

                tcp = client;
                return telegram;
            }
            catch (Exception ex)
            {
                if (client != null) { try { client.Close(); } catch { } }

                // Текст вместо TLS — это конкретный, узнаваемый отказ.
                if (tunnelStream != null && !string.IsNullOrEmpty(tunnelStream.EarlyText))
                {
                    string text = tunnelStream.EarlyText;

                    // HTTP-ответ в туннеле означает, что воркер открыл TCP не
                    // на тот порт: на 443 пришёл бы TLS ServerHello, а HTTP
                    // отдаёт сервер на 80. Это ошибка в коде воркера, а не
                    // блокировка, и сообщение должно это называть.
                    if (text.StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase))
                    {
                        // Два реальных случая, и первый — самый частый:
                        // воркер превращает бинарный кадр в строку и шлёт её
                        // вместо TLS, сервер отвечает 400 в открытом виде.
                        // Второй — воркер соединяется не на тот порт.
                        error = "релей прислал HTTP-ответ вместо TLS (" + FirstLine(text) + "). " +
                                "Обычно это значит, что воркер отправляет текст вместо байтов " +
                                "(старый toBytes с instanceof ArrayBuffer) — обновите код воркера";
                    }
                    else
                    {
                        error = "релей прислал текст вместо TLS: " + text +
                                " · на воркере, скорее всего, старый код — " +
                                "Настройки → «Как сделать свой?» → Deploy";
                    }

                    return null;
                }

                error = uri.Host + ": " + Short(ex);

                // Релей почти всегда объясняет отказ сам («connect ... ->
                // cannot connect to the specified address»). Без этого текста
                // остаётся только «соединение закрыто», и человек не знает,
                // что чинить: адрес, порт или настройки воркера.
                if (ws != null && !string.IsNullOrEmpty(ws.CloseReason))
                    error += " · релей: " + ws.CloseReason;

                return null;
            }
        }

        /// <summary>
        /// Проверка релея «на сухую»: туннель, TLS к Telegram, апгрейд /apiws.
        /// Возвращает null при успехе, иначе текст ошибки для интерфейса.
        ///
        /// Нужна отдельно от прокси: человек вводит домен воркера и хочет
        /// узнать, работает ли он, а не ждать, пока Telegram напишет
        /// «соединение…».
        ///
        /// Пробуем оба порта (443 → 80): релей может быть жив, а 443 до него
        /// режут таймаутом (замер 30.11.2026). Проверка только по 443 в этом
        /// случае объявляет рабочий релей сломанным.
        /// </summary>
        public static string Probe(string relay, string domain, int timeoutMs, int port = 443)
        {
            List<string> relays = SplitRelays(relay);

            if (relays.Count == 0) return "релей не задан";

            // Свой порт (не 443) — это осознанный выбор человека, второй не
            // подставляем: он проверяет именно то, что указал.
            int[] ports = port == PortPlan.Tls
                ? PortPlan.Attempts(PortPlan.Remembered())
                : new int[] { port };

            string last = "релей не задан";

            foreach (string item in relays)
            {
                foreach (int candidatePort in ports)
                {
                    string error = ProbeOne(item, domain, timeoutMs, candidatePort);

                    if (error == null)
                    {
                        PortPlan.Remember(candidatePort);
                        return null;
                    }

                    string line = relays.Count > 1 ? (Describe(item) + ": " + error) : error;

                    // Порт называем, только если пробовали не один: иначе это
                    // шум, а при двух попытках он объясняет, что не сработало.
                    if (ports.Length > 1)
                        line += " (порт " + PortPlan.Describe(candidatePort) + ")";

                    last = line;
                }
            }

            return last;
        }

        /// <summary>
        /// Разбирает строку релеев: запятая, точка с запятой, пробел, перевод
        /// строки. Несколько адресов — это фоллбэк: первый не ответил, идём
        /// к следующему. Тот же принцип, что у маршрутов, и по той же причине:
        /// один воркер может быть удалён или заблокирован отдельно от остальных.
        /// </summary>
        public static List<string> SplitRelays(string relays)
        {
            List<string> result = new List<string>();

            string value = relays ?? "";

            foreach (string part in value.Split(new char[] { ',', ';', ' ', '\t', '\r', '\n' },
                                               StringSplitOptions.RemoveEmptyEntries))
            {
                string item = part.Trim();
                if (item.Length == 0) continue;

                // Сравниваем без схемы: `cdn.x.workers.dev`, `wss://cdn.x.workers.dev/`
                // и `https://cdn.x.workers.dev/` — это один и тот же релей, и
                // дублировать его в переборе глупо.
                //
                // `https://` обязателен в списке: адрес из панели Cloudflare
                // человек копирует именно в таком виде, и без него тот же
                // релей попадал в перебор дважды (как `https://x` и как `x`).
                string key = item.ToLowerInvariant()
                                 .Replace("https://", "")
                                 .Replace("http://", "")
                                 .Replace("wss://", "")
                                 .Replace("ws://", "")
                                 .TrimEnd('/');

                bool seen = false;
                foreach (string existing in result)
                {
                    if (existing.ToLowerInvariant()
                                .Replace("wss://", "")
                                .Replace("ws://", "")
                                .TrimEnd('/') == key)
                    {
                        seen = true;
                        break;
                    }
                }

                if (!seen) result.Add(item);
            }

            return result;
        }

        private static string ProbeOne(string relay, string domain, int timeoutMs, int port)
        {
            TcpClient tcp;
            string error;

            SslStream telegram = Connect(relay, domain, port, timeoutMs, out tcp, out error);

            if (telegram == null) return error ?? "релей не ответил";

            try
            {
                string wsError;
                WsClient ws = WsClient.Connect(telegram, domain, DcTable.WsPath, timeoutMs, out wsError);

                if (ws == null) return "туннель есть, но /apiws не поднялся: " + wsError;

                ws.Close();
                return null;
            }
            catch (Exception ex)
            {
                return "туннель есть, но апгрейд не удался: " + Short(ex);
            }
            finally
            {
                try { telegram.Dispose(); } catch { }
                if (tcp != null) { try { tcp.Close(); } catch { } }
            }
        }

        /// <summary>
        /// Собирает адрес: `cdn.example.workers.dev` -> `wss://cdn.example.workers.dev/?host=...&amp;port=443`.
        ///
        /// `relayPort` задаёт транспорт до САМОГО релея: 443 — `wss://` (TLS),
        /// 80 — `ws://` (без TLS). 0 — как написано в адресе (или `wss://`,
        /// если схемы нет).
        /// </summary>
        public static bool BuildUri(string relay, string targetHost, int targetPort, out Uri uri, out string error,
                                    int relayPort = 0)
        {
            uri = null;
            error = null;

            string value = (relay ?? "").Trim();

            if (value.Length == 0)
            {
                error = "релей не задан";
                return false;
            }

            // Принимаем и «голый» домен, и полный адрес: человек копирует из
            // панели Cloudflare кто что — `cdn.x.workers.dev` или `wss://...`.
            // Схему отделяем, потому что дальше её может задать relayPort.
            string scheme = "";

            if (value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                // `https://` — это то, что человек копирует из панели Cloudflare
                // и из адресной строки браузера. Внизу это `wss`: для воркера
                // разницы нет, а без этой ветки `SplitRelays` резал адрес по
                // `:`, и релей уезжал как хост `https`.
                scheme = "wss";
                value = value.Substring("https://".Length);
            }
            else if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                scheme = "ws";
                value = value.Substring("http://".Length);
            }
            else if (value.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
            {
                scheme = "wss";
                value = value.Substring("wss://".Length);
            }
            else if (value.StartsWith("ws://", StringComparison.OrdinalIgnoreCase))
            {
                scheme = "ws";
                value = value.Substring("ws://".Length);
            }

            // Явный порт сильнее того, что написано в адресе: вызывающий
            // знает, что пробует (443 → TLS, 80 → без TLS), а в сохранённом
            // адресе мог остаться `:8443` с прошлой настройки.
            //
            // Схема выбирается по СЕМЕЙСТВУ порта, а не по двум числам.
            // Раньше здесь было `== Plain` / `== Tls`, и любой третий порт
            // (8080, 2052, 2095) получал `wss` — то есть TLS-рукопожатие
            // в открытый HTTP. Cloudflare на этих портах отвечает обычным
            // `http://`, поэтому попытка падала на разборе ответа, и порт
            // выглядел «нерабочим», хотя он рабочий.
            if (relayPort > 0) scheme = PortPlan.UsesTls(relayPort) ? "wss" : "ws";
            else if (scheme.Length == 0) scheme = "wss";

            // Путь и свой query сохраняем: у воркера с проверкой KEY они часть
            // протокола, и «терять» их нельзя — это выглядит как «релей лёг».
            int slash = value.IndexOf('/');

            string authority = slash >= 0 ? value.Substring(0, slash) : value;
            string rest = slash >= 0 ? value.Substring(slash) : "/";

            if (relayPort > 0) authority = StripPort(authority);

            if (authority.Length == 0)
            {
                error = "неверный адрес релея: " + relay;
                return false;
            }

            // Порт пишем только если он не стандартный для схемы: `ws://host:80`
            // и `wss://host:443` — шум, а `ws://host:8080` — намерение.
            int defaultPort = scheme == "ws" ? PortPlan.Plain : PortPlan.Tls;

            if (relayPort > 0 && relayPort != defaultPort)
                authority += ":" + relayPort.ToString(System.Globalization.CultureInfo.InvariantCulture);

            char separator = rest.IndexOf('?') >= 0 ? '&' : '?';

            string url = scheme + "://" + authority + rest + separator +
                         "host=" + Uri.EscapeDataString(targetHost ?? "") +
                         "&port=" + targetPort.ToString(System.Globalization.CultureInfo.InvariantCulture);

            if (!Uri.TryCreate(url, UriKind.Absolute, out uri) ||
                string.IsNullOrEmpty(uri.Host))
            {
                uri = null;
                error = "неверный адрес релея: " + relay;
                return false;
            }

            return true;
        }

        /// <summary>
        /// Порт релея из адреса. У `ws://` по умолчанию 80, у `wss://` — 443.
        ///
        /// Своя функция, потому что `Uri.Port` для неизвестной схемы отдаёт -1,
        /// и подстановка «-1 → 443» увела бы `ws://` на TLS-порт.
        /// </summary>
        public static int ResolvePort(Uri uri)
        {
            if (uri == null) return PortPlan.Tls;
            if (uri.Port > 0) return uri.Port;

            return uri.Scheme.Equals("ws", StringComparison.OrdinalIgnoreCase)
                ? PortPlan.Plain
                : PortPlan.Tls;
        }

        /// <summary>Убирает порт из authority: `host:8443` → `host`, `[::1]:443` → `[::1]`.</summary>
        private static string StripPort(string authority)
        {
            if (string.IsNullOrEmpty(authority)) return authority;

            int bracket = authority.LastIndexOf(']');
            int colon = authority.LastIndexOf(':');

            if (bracket >= 0) return colon > bracket ? authority.Substring(0, bracket + 1) : authority;
            if (colon > 0) return authority.Substring(0, colon);

            return authority;
        }

        /// <summary>Короткий хост релея для логов: без схемы и без секрета в query.</summary>
        public static string Describe(string relay)
        {
            List<string> relays = SplitRelays(relay);

            if (relays.Count == 0) return "";

            Uri uri;

            string first = BuildUri(relays[0], "x", 443, out uri, out _) && uri != null
                ? uri.Host
                : relays[0];

            return relays.Count > 1 ? first + " (+" + (relays.Count - 1) + ")" : first;
        }

        private static string Short(Exception ex)
        {
            Exception inner = ex;

            while (inner.InnerException != null) inner = inner.InnerException;

            return inner.GetType().Name + ": " + inner.Message;
        }

        /// <summary>Первая строка текста (для HTTP-ответа в туннеле).</summary>
        private static string FirstLine(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";

            int cut = text.IndexOfAny(new char[] { '\r', '\n' });
            string line = cut > 0 ? text.Substring(0, cut) : text;

            return line.Length > 120 ? line.Substring(0, 120) : line;
        }
    }
}