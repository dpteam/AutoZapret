using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace AutoZapret.Android.Engine
{
    // partial: флаг занижения окна TCP (WindowClamp) объявлен рядом с самой
    // техникой, в Engine/WindowClamp.cs. Здесь — только то, что относится к
    // разрезу ClientHello.
    /// <summary>
    /// Как именно резать первый пакет соединения.
    ///
    /// На Android без root нет ни WinDivert, ни raw-сокетов, поэтому «обход DPI»
    /// здесь делается на уровне сокета: мы сами решаем, какими сегментами уйдёт
    /// TLS ClientHello. DPI, который смотрит на первый сегмент, видит обрывок
    /// рукопожатия и не может сопоставить SNI.
    /// </summary>
    public sealed partial class DesyncConfig
    {
        public bool Enabled = true;

        /// <summary>
        /// Позиции разреза ClientHello. Пусто — не режем вовсе (пресет «без
        /// обхода»). Все позиции вне диапазона отбрасываются при отправке,
        /// поэтому за «1+5» на коротком пакете ничего не ломается.
        /// </summary>
        public int[] Positions = new[] { 1 };

        /// <summary>
        /// Позиция, которую нельзя задать числом заранее: `midsld` (середина
        /// домена второго уровня), `sniext+1` (сразу после расширения SNI).
        ///
        /// В конфигах winws так и написано, а число зависит от конкретного
        /// ClientHello. Считаем на месте, когда пакет уже есть.
        /// </summary>
        public string PositionHint = "";

        /// <summary>Пауза между сегментами. 0 — отправлять подряд.</summary>
        public int DelayMs;

        /// <summary>Резать только TLS ClientHello, остальное отправлять целиком.</summary>
        public bool OnlyTls = true;

        /// <summary>Порт SOCKS5 на localhost. 0 — выбрать свободный.</summary>
        public int Port = 1080;

        /// <summary>
        /// Отправить хвост ClientHello первым с TTL=1.
        ///
        /// До сервера такой пакет не доходит (умирает на первом же
        /// маршрутизаторе), но DPI стоит ближе и его видит — и получает поток
        /// «не по порядку». Дальше настоящие куски уходят обычным TTL.
        /// </summary>
        public bool Disorder;

        /// <summary>
        /// Один байт отправить как срочный (URG).
        ///
        /// Сервер, который не читает `MSG_OOB`, видит его обычным байтом и
        /// ничего не замечает, а простой парсер DPI сбивается на указателе
        /// срочности и теряет поток.
        /// </summary>
        public bool Oob;

        /// <summary>
        /// Отправить подставной ClientHello с низким TTL перед настоящим.
        ///
        /// Это единственная техника, которая прошла на живой сети МТС (см.
        /// `android/README.md`): DPI видит законченный ClientHello с
        /// безобидным именем, помечает соединение проверенным, и настоящий
        /// ClientHello следом идёт без разбора.
        ///
        /// TTL обязателен: без него фейк дойдёт до сервера, и тот закроет
        /// соединение (он не ждёт двух рукопожатий).
        /// </summary>
        public bool Fake;

        /// <summary>TTL для фейка. 8 проверено на живой сети: 3 и 5 не хватает до DPI, 12 уже доходит до сервера.</summary>
        public int FakeTtl = 8;

        /// <summary>
        /// SNI подставного ClientHello.
        ///
        /// Значение взято не с потолка: byedpi (проверенный движок) использует
        /// в своём fake_tls именно www.wikipedia.org, и на живой сети это
        /// работает. Google-домены брать нельзя: они сами могут быть под
        /// блокировкой, и тогда DPI видит в фейке запрещённое имя — фейк не
        /// только не помогает, но и подтверждает блокировку.
        /// </summary>
        public string FakeSni = "www.wikipedia.org";

        /// <summary>
        /// Снимать настоящий ClientHello с устройства вместо синтетики.
        ///
        /// Синтетический hello собран по RFC и правдоподобен, но его отпечаток
        /// (JA3) не совпадает ни с одним реальным клиентом. Снятый — это
        /// буквально отпечаток этого телефона, отличить его нечем.
        /// </summary>
        public bool UseRealHello = true;

        /// <summary>
        /// Не пропускать QUIC (UDP 443).
        ///
        /// Приложения Google, включая YouTube, первым делом пробуют QUIC. Наш
        /// desync работает только с TCP, а UDP мы отдаём как есть — значит
        /// через QUIC обход не применяется вообще. Отказ заставляет клиента
        /// откатиться на TCP, где разрез уже действует.
        /// </summary>
        public bool BlockQuic = true;

        public string Describe()
        {
            if (!Enabled) return "без desync";

            if (Fake)
            {
                string fake = "фейк TTL " + FakeTtl;

                if (Positions != null && Positions.Length > 0) fake += " + разрез";
                if (Disorder) fake += " + disorder";

                return fake + (DelayMs > 0 ? ", пауза " + DelayMs + " мс" : "");
            }

            if (Positions == null || Positions.Length == 0) return "без разреза";

            string list = "";

            foreach (int pos in Positions)
            {
                if (list.Length > 0) list += "+";
                list += pos;
            }

            string text = "разрез " + list;

            if (Disorder) text += " + disorder";
            if (Oob) text += " + oob";
            if (Fake) text += " + fake TTL " + FakeTtl;
            if (DelayMs > 0) text += ", пауза " + DelayMs + " мс";

            return text;
        }

        /// <summary>
        /// Локальный адрес, к которому привязывать исходящие сокеты.
        ///
        /// Не используется: привязка по IP на Android при двух сетях ломает
        /// соединение (пакеты уходят в таблицу маршрутов другой сети). Выбор
        /// сети делается через NetworkBinding.BindProcess. Поле оставлено,
        /// чтобы старые настройки читались без ошибок.
        /// </summary>
        public string BindAddress = "";

        /// <summary>
        /// Порт внешнего движка (ciadpi), если он используется.
        ///
        /// Когда задан, наш прокси не делает desync сам: он разбирает имя через
        /// DoH и передаёт соединение движку как SOCKS5 CONNECT на IP. Так
        /// честный DNS остаётся у нас, а отлаженный обход — у byedpi.
        /// 0 — работаем своим движком.
        /// </summary>
        public int ForwardPort = 0;

        /// <summary>
        /// Гонять UDP через движок (SOCKS5 UDP ASSOCIATE), а не напрямую.
        ///
        /// Зачем. Наш desync работает только с TCP, поэтому до этой правки
        /// QUIC (YouTube, Google), STUN и DTLS (голос и показ экрана Discord)
        /// шли мимо обхода целиком. Движок это умеет: `proxy.c:941-948`
        /// (`S_CMD_AUDP`) → `proxy.c:555-629` (`udp_associate`) →
        /// `desync.c:706-744` (`desync_udp`).
        ///
        /// Цена: на каждый UDP-поток открывается TCP-сокет управления и
        /// UDP-сокет в движке, плюс лишний локальный хоп. Поэтому выключить
        /// это можно одной строкой — если UDP через движок окажется хуже
        /// прямого пути на живой сети.
        /// </summary>
        public bool UdpThroughEngine = true;

        /// <summary>
        /// Сколько подставных датаграмм шлёт движок перед настоящей
        /// (`-a, --udp-fake`, `main.c:124`).
        ///
        /// 1 — как у TCP-фейка: один подставной пакет, потом настоящий.
        /// 0 — не шлём вовсе, и тогда UDP через движок не даёт ничего, кроме
        /// лишнего хопа.
        ///
        /// ВАЖНО, что из этого следует: `extend.c:812-836` берёт номер раунда
        /// у управляющего события, а оно никогда не растёт, поэтому фейк
        /// уходит на КАЖДУЮ датаграмму, а не на первую в потоке. Для голоса
        /// (десятки пакетов в секунду) это незаметно, для видео по QUIC —
        /// удвоение исходящих пакетов. Проверять замером, а не на слово.
        /// </summary>
        public int UdpFakeCount = 1;
    }

    /// <summary>
    /// Локальный SOCKS5 с desync первого пакета.
    ///
    /// Почему SOCKS5, а не VPN сразу: это работает без root и без системного
    /// разрешения VPN. Telegram умеет SOCKS5 из коробки, браузер — через
    /// настройки прокси. VpnService (ступень B) появится поверх этого же
    /// движка, отдельно.
    ///
    /// Реализованы CONNECT и UDP ASSOCIATE без аутентификации: этого хватает,
    /// прокси слушает 127.0.0.1 и наружу не выставлен. UDP нужен не «на всякий
    /// случай», а чтобы в VPN-режиме работали DNS и голос от Discord.
    /// </summary>
    public sealed class Socks5Proxy : IDisposable
    {
        private readonly object _gate = new object();
        private TcpListener _listener;
        private Thread _accept;
        private volatile bool _running;

        private long _connections;
        private long _bytesUp;
        private long _bytesDown;
        private int _active;
        private volatile bool _quicBlockedLogged;
        private volatile bool _dnsAnswered;

        /// <summary>Сколько UDP-датаграмм уже видели. Только для ограничения журнала.</summary>
        private long _udpSeen;

        /// <summary>Сколько ошибок приёма UDP видели. Только для ограничения журнала.</summary>
        private long _udpErrors;

        /// <summary>Сколько ошибок отдачи клиенту видели. Только для ограничения журнала.</summary>
        private long _downErrors;

        /// <summary>Сколько кусков отдали клиенту. Только для ограничения журнала.</summary>
        private long _downChunks;

        /// <summary>Сколько сессий не получили от сервера ни байта.</summary>
        private long _downEmpty;

        /// <summary>Сколько соединений приняли. Только для ограничения журнала.</summary>
        private long _accepted;

        /// <summary>Сколько адресов приняли CONNECT, но не ответили. Только для журнала.</summary>
        private long _silentDrops;

        /// <summary>Адрес клиента без исключения, если сокет уже закрыт.</summary>
        private static string SafeEndPoint(TcpClient client)
        {
            try { return client.Client.RemoteEndPoint.ToString(); }
            catch { return "?"; }
        }

        /// <summary>Сколько ответов движка видели. Только для ограничения журнала.</summary>
        private long _engineReplies;

        // ------------------------------------------- переразбор адреса по SNI
        //
        // Зачем это вообще нужно. Замер (Infinix X6831, Android 13, МТС):
        // блокировка идёт ПО АДРЕСУ, а не по имени.
        //
        //   www.youtube.com -> 142.251.150.4, .152.4, .155.4  (8 адресов) — FAIL
        //   youtube.com     -> 173.194.220.136, .91, .190, .93          — 200
        //   google.com      -> 64.233.161.101, .138, .100               — 200
        //
        // При этом `curl --socks5-hostname 127.0.0.1:1080 -I https://www.youtube.com/`
        // даёт 200 пять раз из пяти: движок умеет, но только когда сам резолвит
        // имя и попадает на рабочий адрес.
        //
        // В VPN-режиме hev отдаёт нам готовый IP из пакета, поэтому наш DoH не
        // участвует, и приложение может взять мёртвый PoP из своего кэша:
        //
        //   DNS: google.com -> DoH 6 адр. [173.194.73.102, ...]      ← рабочие
        //   byedpi: connect: Connection timed out (addr=142.251.150.120) ← мёртвый
        //
        // Ниже — цена этой попытки. Все числа из замера, а не «на глаз».

        /// <summary>
        /// Сколько ждём первый блок клиента после нашего «да» на CONNECT.
        ///
        /// ClientHello уходит через 1-3 мс после ответа (локальный интерфейс,
        /// hev уже держит его в буфере), поэтому 900 мс — это запас на «клиент
        /// молчит», а не реальное ожидание. Молчит он, если это не TLS:
        /// тогда SNI не будет, и мы просто идём прежним путём.
        /// </summary>
        /// <summary>
        /// Сколько ждём первый блок (ClientHello), прежде чем соединяться.
        ///
        /// Замерено на Infinix X6831 (Wi-Fi, 04.12.2026): ClientHello Chrome
        /// приходит из hev кусками — в журнале видно `кусок #1: 93 Б`,
        /// `кусок #2: 4417 Б`. 900 мс иногда не хватало, и в движок уходил
        /// обрывок: `init_proto_info` не распознавал TLS, фейк не отправлялся,
        /// сайт висел. 1500 мс — запас на «клиент медленно отдаёт начало
        /// записи», а не ожидание.
        ///
        /// Цена ошибки в другую сторону (слишком большое значение) — задержка
        /// первого байта только у тех соединений, где hello не пришёл целиком.
        /// </summary>
        private const int FirstBlockBudgetMs = 1500;

        /// <summary>
        /// Первая попытка на адресе из пакета. 3000 мс: живой PoP отвечает за
        /// 40-120 мс (замер), а TCP SYNs на мобильной сети повторяются через
        /// 1 и 3 с. Ждать дольше — значит держать страницу на мёртвом адресе
        /// ровно так же, как сейчас.
        /// </summary>
        private const int FirstAttemptMs = 3000;

        /// <summary>
        /// Бюджет на переразбор: DoH плюс попытки. 2000 мс — потолок, после
        /// которого страница уже выглядит зависшей.
        /// </summary>
        private const int RerouteBudgetMs = 2000;

        /// <summary>
        /// Сколько ждём DoH внутри переразбора.
        ///
        /// 1200 мс, а не 4000 (штатный таймаут DoH): в VPN-режиме имя почти
        /// всегда уже в кэше DoH — его разрешил DnsServer, когда приложение
        /// спрашивало DNS, — и ответ приходит мгновенно. Сеть нужна только
        /// если приложение резолвило само (свой DoH в браузере).
        /// </summary>
        private const int RerouteDohBudgetMs = 1200;

        /// <summary>
        /// Попыток на адресах из DoH. 2: рабочих PoP у Google 1-2 из 8 (замер),
        /// поэтому перебирать все восемь — это 8 × 900 мс впустую.
        /// </summary>
        private const int RerouteAttempts = 2;

        /// <summary>
        /// Сколько ждём ПЕРВЫЙ байт от сервера, чтобы понять, живое ли соединение.
        ///
        /// ЗАЧЕМ ЭТО ВООБЩЕ НУЖНО.
        /// `ciadpi` отвечает на CONNECT кодом 0 СРАЗУ, не дожидаясь, пока он
        /// сам соединится с целью: он делает `connect()` асинхронно и лишь
        /// потом пишет `byedpi: connect: Connection timed out`. Снаружи это
        /// значит, что наш `ConnectViaEngine` считает мёртвый адрес успехом.
        ///
        /// Замерено на Infinix X6831 (04.12.2026): YouTube-приложение шло на
        /// `172.217.119.4`, движок отвечал `код=0`, а данных не было ни байта;
        /// переразбор по SNI при этом не запускался вовсе — код считал, что
        /// соединение уже есть, и до шага «попробовать другой адрес» не
        /// доходил. Снаружи — «YouTube не грузится» при работающем обходе.
        ///
        /// 700 мс выбрано по замеру живого PoP: первый байт приходит за
        /// 40-120 мс, а TLS-сервер обязан прислать ServerHello сразу после
        /// ClientHello. 700 мс — запас на медленный канал, и при этом не
        /// превращает перебор в 8 × 3 с.
        /// </summary>
        private const int FirstByteBudgetMs = 700;

        /// <summary>
        /// Таймаут одного connect в переразборе. 900 мс: живой PoP отвечает за
        /// 40-120 мс, мёртвый не ответит и за 6 с — ждать его бессмысленно.
        /// </summary>
        private const int RerouteConnectMs = 900;

        /// <summary>
        /// Бюджет на попытку «тот же сайт без www.». Отдельный, потому что это
        /// последняя ступень и она не должна отнимать время у основной.
        /// </summary>
        private const int RerouteParentBudgetMs = 1200;

        /// <summary>Меньше этого остатка — не начинаем новую попытку: не успеет.</summary>
        private const int RerouteMinSliceMs = 250;

        /// <summary>Сколько SNI разобрали (для ограничения журнала).</summary>
        private long _sniSeen;

        /// <summary>Сколько раз переразбор дал рабочее соединение.</summary>
        private long _sniRerouteOk;

        public DesyncConfig Config = new DesyncConfig();

        /// <summary>Куда писать события для интерфейса. Не должен бросать.</summary>
        public Action<string> Log;

        public bool IsRunning { get { return _running; } }
        public int ActualPort { get; private set; }
        public long Connections { get { return Interlocked.Read(ref _connections); } }
        public long BytesUp { get { return Interlocked.Read(ref _bytesUp); } }
        public long BytesDown { get { return Interlocked.Read(ref _bytesDown); } }
        public int Active { get { return Volatile.Read(ref _active); } }

        /// <summary>
        /// Сколько раз адрес принял CONNECT, но не ответил на ClientHello.
        ///
        /// Это счётчик «мёртвых адресов». Он нужен в `STATE`, потому что по
        /// нему одним числом видно, идёт ли переразбор: ноль при нерабочем
        /// YouTube и растущем `вниз` означает «адреса живые, дело не в них»,
        /// а рост — «приложение упёрлось в мёртвый PoP, и мы его обходим».
        /// </summary>
        public long SilentDrops { get { return Interlocked.Read(ref _silentDrops); } }

        /// <summary>Запустить. null — успех, иначе текст ошибки.</summary>
        public string Start()
        {
            lock (_gate)
            {
                if (_running) return null;

                try
                {
                    _listener = new TcpListener(IPAddress.Loopback, Config.Port);
                    _listener.Start();

                    ActualPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
                    _running = true;
                }
                catch (SocketException ex)
                {
                    return "не удалось занять порт " + Config.Port + ": " + ex.SocketErrorCode;
                }
                catch (Exception ex)
                {
                    return ex.Message;
                }

                _accept = new Thread(AcceptLoop)
                {
                    IsBackground = true,
                    Name = "socks-accept"
                };

                _accept.Start();

                Say("SOCKS5 слушает 127.0.0.1:" + ActualPort + " · " + Config.Describe() +
                    " [enabled=" + Config.Enabled + " fake=" + Config.Fake + " ttl=" + Config.FakeTtl +
                    " pos=" + (Config.Positions == null ? "null" : Config.Positions.Length.ToString()) +
                    " hint=" + (Config.PositionHint ?? "") + "]");                return null;
            }
        }

        public void Stop()
        {
            lock (_gate)
            {
                if (!_running) return;

                _running = false;

                try { if (_listener != null) _listener.Stop(); } catch { }
                _listener = null;
            }

            Say("SOCKS5 остановлен");
        }

        public void Dispose()
        {
            Stop();
        }

        // ------------------------------------------------------------- accept

        private void AcceptLoop()
        {
            while (_running)
            {
                TcpClient client;

                try
                {
                    client = _listener.AcceptTcpClient();
                }
                catch
                {
                    // Stop() закрывает listener — это штатный выход
                    return;
                }

                // Диагностика приёма. Без неё «Chrome не открывает сайт» и
                // «hev не достучался до прокси» неотличимы: в обоих случаях
                // журнал молчит. Считаем в счётчик, чтобы не залить.
                if (Interlocked.Increment(ref _accepted) <= 40)
                    Say("принято соединение от " + SafeEndPoint(client));

                Thread session = new Thread(delegate () { Session(client); })
                {
                    IsBackground = true,
                    Name = "socks-session"
                };

                session.Start();
            }
        }

        private void Session(TcpClient client)
        {
            Interlocked.Increment(ref _connections);
            Interlocked.Increment(ref _active);

            TcpClient upstream = null;

            // Учёт по сессии объявляем ДО try: в finally нужны и хост, и точка
            // отсчёта, а переменные из try там не видны.
            string traceHost = null;
            int tracePort = 0;
            long up0 = 0;
            long down0 = 0;
            long started = 0;

            try
            {
                client.NoDelay = true;

                // 0 — без таймаута. Было 60000, и это убивало живые, но тихие
                // соединения: у Discord шлюз молчит по 41 секунде между
                // heartbeat, у Telegram — длинный poll. Через минуту тишины
                // поток чтения получал IOException, сессия закрывалась, и
                // «связь пропала» без единой ошибки в логе.
                client.ReceiveTimeout = 0;
                client.SendTimeout = 0;

                NetworkStream fromClient = client.GetStream();

                if (!Handshake(fromClient))
                {
                    Say("клиент не прошёл приветствие SOCKS5");
                    return;
                }

                byte command;
                string host;
                int port;

                if (!ReadRequest(fromClient, out command, out host, out port))
                {
                    Say("запрос SOCKS5 не разобран");
                    return;
                }

                // CMD 3 — UDP ASSOCIATE. Без него в VPN-режиме не работают ни
                // голос в Discord, ни DNS: и то и другое идёт датаграммами.
                if (command == 3)
                {
                    UdpRelay(client, fromClient);
                    return;
                }

                string connectError = null;

                // Переразбор адреса по SNI (см. блок констант выше).
                //
                // Работает только когда цель задана АДРЕСОМ и порт — TLS.
                // Это ровно VPN-случай: hev вынимает адрес из пакета, и имя
                // сайта известно только из ClientHello. Если пришло имя
                // (режим «только SOCKS5», браузер с прокси), ConnectUpstream
                // уже сходил в DoH и перебрал адреса — там добавлять нечего.
                byte[] firstBlock = null;
                int firstLength = 0;
                bool complete = false;
                bool replied = false;

                // Начало ответа сервера, если его уже прочитала проверка
                // живости адреса. Отдаётся клиенту первым в `PumpDown`.
                byte[] replyHead = null;
                int replyHeadLength = 0;

                // hello уже отправлен внутри проверки — `PumpUp` не должен
                // отправлять его второй раз (иначе сервер получит два
                // рукопожатия и порвёт соединение).
                bool helloSent = false;

                IPAddress target;

                if (IPAddress.TryParse(host, out target) && IsTlsPort(port))
                {
                    // Отвечаем «да» ДО соединения. Иначе клиент не пришлёт
                    // ClientHello, и SNI останется неизвестным — а без него
                    // нельзя ни спросить DoH, ни выбрать другой адрес.
                    //
                    // Цена: если соединение всё-таки не откроется, клиент
                    // увидит «успех» и сразу закрытие вместо кода ошибки
                    // SOCKS5. Для браузера и hev это одно и то же — они
                    // повторяют запрос, — а взамен мы получаем имя сайта.
                    Reply(fromClient, 0);
                    replied = true;

                    firstBlock = ReadFirstBlock(client, fromClient, out firstLength, out complete, FirstBlockBudgetMs);

                    string sni = firstBlock == null ? "" : HelloCapture.Sni(firstBlock, firstLength);

                    // Проверять живость можно только полным рукопожатием:
                    // неполное сервер не разберёт, промолчит, и мы объявим
                    // живой адрес мёртвым.
                    //
                    // ВАЖНО: сам блок не выбрасываем — он всё равно уйдёт
                    // серверу через PumpUp. Неполнота запрещает только
                    // ПРОВЕРКУ, а не передачу.
                    byte[] probeHello = complete ? firstBlock : null;
                    int probeLength = complete ? firstLength : 0;

                    if (!complete && firstLength > 0 && sni.Length > 0)
                        Say("hello пришёл не целиком (" + firstLength + " Б) — живость не проверяю");

                    upstream = ConnectBySni(host, sni, port, probeHello, probeLength,
                                            out replyHead, out replyHeadLength,
                                            out helloSent, out connectError);
                }
                else
                {
                    upstream = ConnectUpstream(host, port, out connectError);
                }

                if (upstream == null)
                {
                    if (!replied) Reply(fromClient, 4);   // host unreachable

                    Say("не удалось подключиться к " + host + ":" + port + " — " + connectError);
                    return;
                }

                if (!replied) Reply(fromClient, 0);

                // Учёт по сессии. Без него снаружи видно только «соединения
                // есть, страница пустая»: непонятно, сессия не открылась,
                // открылась и умерла на первом байте, или качала мегабайты.
                traceHost = host;
                tracePort = port;
                up0 = Interlocked.Read(ref _bytesUp);
                down0 = Interlocked.Read(ref _bytesDown);
                started = Environment.TickCount64;

                NetworkStream toServer = upstream.GetStream();

                // Первый кусок в сторону сервера проходит через desync: именно
                // там лежит ClientHello, который и проверяет DPI.
                //
                // `firstBlock` непустой, если мы уже прочитали ClientHello
                // ради SNI. Отправлять его надо ПЕРВЫМ и ровно один раз:
                // иначе рукопожатие потеряется, и TLS не поднимется.
                Thread up = new Thread(delegate () { PumpUp(fromClient, upstream, host, helloSent ? null : firstBlock, helloSent ? 0 : firstLength); })
                {
                    IsBackground = true,
                    Name = "socks-up"
                };

                Thread down = new Thread(delegate () { PumpDown(toServer, fromClient, replyHead, replyHeadLength); })
                {
                    IsBackground = true,
                    Name = "socks-down"
                };

                up.Start();
                down.Start();

                up.Join();
                down.Join();
            }
            catch (Exception ex)
            {
                Say("сессия: " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                try { if (upstream != null) upstream.Close(); } catch { }
                try { client.Close(); } catch { }

                // Итог сессии в журнал. Именно этого не хватало: по общим
                // счётчикам видно «вниз 1,38 МБ», но не видно, какая из
                // тридцати сессий дала ноль, а какая — всё остальное.
                if (traceHost != null)
                {
                    long up = Interlocked.Read(ref _bytesUp) - up0;
                    long down = Interlocked.Read(ref _bytesDown) - down0;
                    long ms = Environment.TickCount64 - started;

                    Say("сессия " + traceHost + ":" + tracePort + " → вверх " + up +
                        " Б, вниз " + down + " Б, " + ms + " мс");
                }

                Interlocked.Decrement(ref _active);
            }
        }

        // ---------------------------------------------------------- протокол

        private static bool Handshake(NetworkStream stream)
        {
            byte[] head = ReadExact(stream, 2);
            if (head == null || head[0] != 5) return false;

            int methods = head[1];
            if (methods <= 0) return false;

            byte[] list = ReadExact(stream, methods);
            if (list == null) return false;

            // без аутентификации
            stream.Write(new byte[] { 5, 0 }, 0, 2);
            stream.Flush();
            return true;
        }

        private static bool ReadRequest(NetworkStream stream, out byte command, out string host, out int port)
        {
            command = 0;
            host = null;
            port = 0;

            byte[] head = ReadExact(stream, 4);
            if (head == null || head[0] != 5) return false;

            command = head[1];

            // CONNECT (1) и UDP ASSOCIATE (3). BIND не поддерживаем — он
            // нужен только входящим соединениям, а мы локальный прокси.
            if (command != 1 && command != 3) { Reply(stream, 7); return false; }

            switch (head[3])
            {
                case 1:   // IPv4
                    {
                        byte[] addr = ReadExact(stream, 4);
                        if (addr == null) return false;
                        host = new IPAddress(addr).ToString();
                        break;
                    }

                case 3:   // домен
                    {
                        byte[] len = ReadExact(stream, 1);
                        if (len == null) return false;

                        byte[] name = ReadExact(stream, len[0]);
                        if (name == null) return false;

                        host = Encoding.UTF8.GetString(name);
                        break;
                    }

                case 4:   // IPv6
                    {
                        byte[] addr = ReadExact(stream, 16);
                        if (addr == null) return false;
                        host = new IPAddress(addr).ToString();
                        break;
                    }

                default:
                    Reply(stream, 8);
                    return false;
            }

            byte[] portBytes = ReadExact(stream, 2);
            if (portBytes == null) return false;

            port = (portBytes[0] << 8) | portBytes[1];
            return true;
        }

        // ------------------------------------------------------------ UDP

        /// <summary>
        /// UDP ASSOCIATE — ретранслятор датаграмм.
        ///
        /// Зачем это критично. В VPN-режиме hev отдаёт сюда ВСЁ, что не TCP:
        /// DNS-запросы, голос Discord (RTP/DTLS), STUN, игровой трафик. Пока
        /// здесь стоял отказ (код 7), «текст грузится, а голос не подключается»,
        /// и это выглядело как поломка обхода, хотя обход тут вообще ни при чём.
        ///
        /// Схема стандартная, из RFC 1928:
        ///   * клиент просит ASSOCIATE по TCP и получает наш UDP-порт;
        ///   * дальше он шлёт датаграммы НА ЭТОТ порт с заголовком
        ///     RSV(2) FRAG(1) ATYP(1) ADDR PORT;
        ///   * мы вынимаем адрес, отправляем полезную нагрузку в сеть;
        ///   * ответы возвращаем тем же заголовком с адресом отправителя.
        ///
        /// Один исходящий сокет на сессию (не connected): так ответы от разных
        /// серверов приходят в один поток и не нужно держать сокет на каждого
        /// собеседника — у голосового звонка их десятки.
        ///
        /// Пути ДВА, и выбор между ними — не оптимизация, а вопрос обхода:
        ///   * движок (ciadpi) — когда он запущен (`Config.ForwardPort > 0`).
        ///     Тогда датаграмма уходит в SOCKS5-ассоциацию, и движок перед
        ///     настоящей датаграммой отправляет подставную (`--udp-fake`).
        ///     Именно так QUIC и STUN получают хоть какой-то обход;
        ///   * напрямую (`out4`/`out6`) — когда движка нет или он не взял
        ///     адрес (настоящий IPv6, см. `EngineUdp`). Это прежнее поведение.
        /// DNS (порт 53) всегда идёт своим путём выше и в движок не попадает.
        /// </summary>
        private void UdpRelay(TcpClient client, NetworkStream control)
        {
            UdpClient relay = null;
            UdpClient out4 = null;
            UdpClient out6 = null;

            // Объявлено ДО try: в finally он нужен, а переменная из try там не
            // видна. Из-за этого же правила когда-то терялись relay/out4.
            EngineUdp engineUdp = null;

            int alive = 1;
            IPEndPoint clientEnd = null;
            object endpointGate = new object();

            try
            {
                relay = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));

                // Два сокета, а не один: IPv6-адрес нельзя отправить с IPv4-сокета.
                // Раньше ответ из IPv6-сети просто не уходил.
                out4 = new UdpClient(AddressFamily.InterNetwork);

                // Если ядро без IPv6 — не повод терять всю UDP-сессию.
                try { out6 = new UdpClient(AddressFamily.InterNetworkV6); }
                catch { out6 = null; }

                // Вывести UDP-сокеты из-под VPN.
                //
                // Раньше protect вызывался только для TCP, и это было главной
                // тихой поломкой UDP: у сокета, созданного приложением,
                // исключённым из туннеля, нет default-маршрута (он живёт в
                // таблице физической сети, куда ведёт fwmark). `sendto` при
                // этом не падает с внятной ошибкой — пакет просто не уходит,
                // а снаружи это «UDP не работает, наверное DPI».
                ProtectSocket(out4);
                if (out6 != null) ProtectSocket(out6);

                int relayPort = ((IPEndPoint)relay.Client.LocalEndPoint).Port;

                // Диагностика: видно, что UDP-сессия поднялась и на каком порту.
                // Без этой строки «hev открыл сессию» и «наш прокси принял
                // сессию» неотличимы, а дальше не видно, доходят ли датаграммы.
                Say("UDP-сессия открыта, relay 127.0.0.1:" + relayPort);

                // Ответ на ASSOCIATE: VER REP RSV ATYP=IPv4 127.0.0.1 PORT
                byte[] reply = new byte[10];
                reply[0] = 5;
                reply[1] = 0;
                reply[2] = 0;
                reply[3] = 1;
                reply[4] = 127;
                reply[7] = 1;
                reply[8] = (byte)(relayPort >> 8);
                reply[9] = (byte)(relayPort & 0xFF);

                control.Write(reply, 0, reply.Length);
                control.Flush();

                Say("UDP-сессия открыта, порт " + relayPort);

                // Пока жива управляющая TCP-связь — жива и UDP-сессия.
                // ReceiveTimeout у неё выставлен в 0, поэтому Read висит до
                // реального закрытия, а не до таймаута простоя.
                Thread watch = new Thread(delegate ()
                {
                    try
                    {
                        byte[] sink = new byte[64];

                        while (control.Read(sink, 0, sink.Length) > 0) { }
                    }
                    catch { }

                    Volatile.Write(ref alive, 0);

                    try { relay.Close(); } catch { }
                    try { out4.Close(); } catch { }
                    try { out6.Close(); } catch { }
                })
                {
                    IsBackground = true,
                    Name = "socks-udp-watch"
                };

                watch.Start();

                // --- из сети к клиенту (для каждого семейства свой сокет)
                Action<UdpClient, IPAddress, string> startDown = delegate (UdpClient sock, IPAddress any, string name)
                {
                    Thread down = new Thread(delegate ()
                    {
                        int failures = 0;

                        while (Volatile.Read(ref alive) == 1)
                        {
                            try
                            {
                                IPEndPoint from = new IPEndPoint(any, 0);
                                byte[] data = sock.Receive(ref from);

                                failures = 0;

                                if (data == null || data.Length == 0) continue;

                                IPEndPoint to;

                                lock (endpointGate) { to = clientEnd; }

                                if (to == null) continue;

                                byte[] packet = BuildUdpPacket(from, data);
                                relay.Send(packet, packet.Length, to);

                                Interlocked.Add(ref _bytesDown, data.Length);
                            }
                            catch (ObjectDisposedException)
                            {
                                break;
                            }
                            catch
                            {
                                // Сюда попадает ICMP «порт закрыт» от системы: это
                                // не повод закрывать всю сессию, но и крутиться в
                                // пустом цикле нельзя.
                                if (++failures > 50) break;
                            }
                        }
                    })
                    {
                        IsBackground = true,
                        Name = name
                    };

                    down.Start();
                };

                startDown(out4, IPAddress.Any, "socks-udp-down4");
                if (out6 != null) startDown(out6, IPAddress.IPv6Any, "socks-udp-down6");

                // ---- UDP через движок
                //
                // Что это меняет. Раньше UDP уходил прямым `sendto` в `out4`,
                // то есть мимо обхода: QUIC, STUN и DTLS голоса не получали
                // ничего. Теперь датаграмма уходит в SOCKS5-ассоциацию ciadpi,
                // а тот перед настоящей датаграммой шлёт подставную
                // (`desync.c:713-738`).
                //
                // Почему на сессию, а не на всё приложение: ассоциация живёт
                // столько же, сколько управляющая TCP-связь с нами, и её
                // закрытие не должно трогать чужие UDP-сессии (DNS другой
                // вкладки, второй звонок).
                if (Config.ForwardPort > 0 && Config.UdpThroughEngine)
                {
                    Action<IPEndPoint, byte[]> deliver = delegate (IPEndPoint from, byte[] data)
                    {
                        IPEndPoint to;

                        lock (endpointGate) { to = clientEnd; }

                        if (to == null) return;

                        byte[] packet = BuildUdpPacket(from, data);

                        try { relay.Send(packet, packet.Length, to); }
                        catch { return; }

                        Interlocked.Add(ref _bytesDown, data.Length);
                    };

                    engineUdp = new EngineUdp(Config.ForwardPort, deliver, Say);

                    Say("UDP пойдёт через движок (порт " + Config.ForwardPort +
                        ", фейков на датаграмму " + Config.UdpFakeCount + ")");
                }
                else if (Config.ForwardPort > 0)
                {
                    Say("UDP напрямую: путь через движок выключен (UdpThroughEngine)");
                }

                // --- от клиента в сеть
                while (Volatile.Read(ref alive) == 1)
                {
                    IPEndPoint from = new IPEndPoint(IPAddress.Any, 0);
                    byte[] datagram;

                    try
                    {
                        datagram = relay.Receive(ref from);
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        // Раньше здесь стоял голый `continue`, и при устойчивой
                        // ошибке сокета цикл крутился на 100% CPU без единой
                        // строки в журнале — снаружи это «DNS не работает».
                        if (Interlocked.Increment(ref _udpErrors) <= 10)
                            Say("UDP: ошибка приёма — " + ex.GetType().Name + ": " + ex.Message);

                        continue;
                    }

                    if (datagram == null || datagram.Length < 10) continue;

                    lock (endpointGate) { clientEnd = from; }

                    // FRAG: фрагментацию SOCKS-датаграмм не делаем и не ждём
                    if (datagram[2] != 0) continue;

                    string targetHost;
                    int targetPort;
                    int offset;

                    if (!ParseUdpPacket(datagram, out targetHost, out targetPort, out offset)) continue;

                    int payload = datagram.Length - offset;

                    // Диагностика UDP-пути. Без неё неотличимы три поломки:
                    // датаграмма не дошла вовсе, дошла не на тот порт, дошла
                    // но не разобралась как DNS. Считаем в общий счётчик,
                    // чтобы не залить журнал при звонке.
                    if (Interlocked.Increment(ref _udpSeen) <= 40)
                        Say("UDP: " + targetHost + ":" + targetPort + ", " + payload + " Б");

                    // ---- DNS перехватываем целиком
                    //
                    // Приложения в VPN резолвят имена сами и получают от
                    // оператора подлог (youtube -> 198.18.0.4). Отвечаем за
                    // оператора: разбираем запрос, спрашиваем DoH, собираем
                    // честный ответ. Тогда адреса правильные у ВСЕХ приложений,
                    // включая те, что ходят на зашитый 8.8.8.8.
                    if (targetPort == 53 && payload >= 12)
                    {
                        byte[] question = new byte[payload];
                        Buffer.BlockCopy(datagram, offset, question, 0, payload);

                        if (DnsServer.IsQuery(question))
                        {
                            byte[] answer = DnsServer.Answer(question);

                            // Диагностика пути DNS. Без неё снаружи неотличимы три
                            // разные поломки: DoH не ответил, ответ построен, но
                            // битый, и ответ ушёл не тому клиенту. Одна строка на
                            // запрос — их немного.
                            Say("DNS-перехват: " + targetHost + ":53, запрос " + payload +
                                " Б, ответ " + (answer == null ? "нет" : answer.Length + " Б") +
                                ", от " + from);

                            if (answer != null)
                            {
                                byte[] packet = BuildUdpPacket(
                                    new IPEndPoint(IPAddress.Parse(targetHost), 53), answer);

                                relay.Send(packet, packet.Length, from);

                                Interlocked.Add(ref _bytesDown, answer.Length);

                                if (!_dnsAnswered)
                                {
                                    _dnsAnswered = true;
                                    Say("DNS отвечаем сами (DoH): системный отдаёт подлог");
                                }

                                continue;
                            }
                        }
                    }

                    // QUIC — единственный протокол, где наш desync не работает                    // вовсе: мы отдаём датаграммы как есть. Google-сервисы
                    // пробуют QUIC первыми, поэтому без этого отказа YouTube
                    // идёт мимо обхода и «не грузится», хотя TCP-путь исправен.
                    //
                    // Но это верно ТОЛЬКО без движка. С движком UDP 443 нужно
                    // отдавать ему: там есть `--udp-fake`, а отказ от QUIC
                    // заставляет YouTube идти по TCP, где на мобильной сети
                    // он медленнее. Проверяем это ДО резолва имени, чтобы не
                    // платить за DoH на каждый отброшенный QUIC-поток.
                    if (Config.BlockQuic && targetPort == 443 && engineUdp == null)
                    {
                        if (!_quicBlockedLogged)
                        {
                            _quicBlockedLogged = true;
                            Say("QUIC (UDP 443) не пропускаем — приложения уйдут на TCP, где разрез работает");
                        }

                        continue;
                    }

                    IPAddress target = ResolveUdp(targetHost);
                    if (target == null) continue;

                    // ---- сначала движок, прямой путь — запасной
                    //
                    // Порт 53 сюда не пускаем ВООБЩЕ: DNS — единственное, что
                    // сейчас работает без обхода, и перехват выше отвечает за
                    // него сам. Датаграмма на 53, которую `DnsServer.IsQuery`
                    // не признал (чужой формат, DoT-обёртка), должна уйти тем
                    // же путём, что и раньше, а не в новую ассоциацию.
                    if (targetPort != 53 && engineUdp != null &&
                        engineUdp.TrySend(target, targetPort, datagram, offset, payload))
                    {
                        Interlocked.Add(ref _bytesUp, payload);
                        continue;
                    }

                    // Движок не взял (IPv6, умер, не открылась ассоциация).
                    // QUIC в таком случае по-прежнему не пропускаем: пустить
                    // его напрямую — значит отдать трафик без обхода и вдобавок
                    // лишить клиента повода откатиться на рабочий TCP.
                    if (Config.BlockQuic && targetPort == 443)
                    {
                        if (!_quicBlockedLogged)
                        {
                            _quicBlockedLogged = true;
                            Say("QUIC (UDP 443) не пропускаем — движок его не взял, приложения уйдут на TCP");
                        }

                        continue;
                    }

                    try
                    {
                        UdpClient sender = target.AddressFamily == AddressFamily.InterNetworkV6 && out6 != null ? out6 : out4;

                        sender.Client.SendTo(datagram, offset, payload, SocketFlags.None,
                                             new IPEndPoint(target, targetPort));

                        Interlocked.Add(ref _bytesUp, payload);
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                Say("UDP-сессия: " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                Volatile.Write(ref alive, 0);

                try { if (engineUdp != null) engineUdp.Dispose(); } catch { }
                try { if (relay != null) relay.Close(); } catch { }
                try { if (out4 != null) out4.Close(); } catch { }
                try { if (out6 != null) out6.Close(); } catch { }
                try { client.Close(); } catch { }
            }
        }

        /// <summary>Разобрать заголовок UDP-датаграммы SOCKS5.</summary>
        private static bool ParseUdpPacket(byte[] data, out string host, out int port, out int offset)
        {
            host = null;
            port = 0;
            offset = 0;

            if (data.Length < 5) return false;
            if (data[0] != 0 || data[1] != 0) return false;   // RSV

            int atype = data[3];
            int cursor;

            switch (atype)
            {
                case 1:
                    {
                        if (data.Length < 10) return false;

                        byte[] addr = new byte[4];
                        Buffer.BlockCopy(data, 4, addr, 0, 4);
                        host = new IPAddress(addr).ToString();
                        cursor = 8;
                        break;
                    }

                case 3:
                    {
                        int length = data[4];
                        if (data.Length < 5 + length + 2) return false;

                        host = Encoding.UTF8.GetString(data, 5, length);
                        cursor = 5 + length;
                        break;
                    }

                case 4:
                    {
                        if (data.Length < 22) return false;

                        byte[] addr = new byte[16];
                        Buffer.BlockCopy(data, 4, addr, 0, 16);
                        host = new IPAddress(addr).ToString();
                        cursor = 20;
                        break;
                    }

                default:
                    return false;
            }

            port = (data[cursor] << 8) | data[cursor + 1];
            offset = cursor + 2;

            return true;
        }

        /// <summary>Собрать датаграмму SOCKS5 с адресом отправителя.</summary>
        private static byte[] BuildUdpPacket(IPEndPoint from, byte[] data)
        {
            bool ipv6 = from.AddressFamily == AddressFamily.InterNetworkV6;
            int head = ipv6 ? 22 : 10;

            byte[] packet = new byte[head + data.Length];
            packet[3] = (byte)(ipv6 ? 4 : 1);

            byte[] address = from.Address.GetAddressBytes();
            Buffer.BlockCopy(address, 0, packet, 4, address.Length);

            int cursor = 4 + address.Length;
            packet[cursor] = (byte)(from.Port >> 8);
            packet[cursor + 1] = (byte)(from.Port & 0xFF);

            Buffer.BlockCopy(data, 0, packet, head, data.Length);

            return packet;
        }

        /// <summary>Адрес для UDP-цели. Имя разбираем сами, IPv4 первым.</summary>
        private static IPAddress ResolveUdp(string host)
        {
            IPAddress parsed;

            if (IPAddress.TryParse(host, out parsed)) return parsed;

            // Через DoH: системный DNS на этой сети отдаёт подлог.
            List<IPAddress> doh = Doh.Resolve(host);

            if (doh.Count > 0)
            {
                foreach (IPAddress address in doh)
                    if (address.AddressFamily == AddressFamily.InterNetwork) return address;

                return doh[0];
            }

            try
            {
                IPAddress[] addresses = Dns.GetHostAddresses(host);

                if (addresses == null) return null;

                foreach (IPAddress address in addresses)
                    if (address.AddressFamily == AddressFamily.InterNetwork) return address;

                return addresses.Length > 0 ? addresses[0] : null;
            }
            catch
            {
                return null;
            }
        }

        private static void Reply(NetworkStream stream, byte code)
        {
            try
            {
                // VER REP RSV ATYP(IPv4) BND.ADDR(0) BND.PORT(0)
                stream.Write(new byte[] { 5, code, 0, 1, 0, 0, 0, 0, 0, 0 }, 0, 10);
                stream.Flush();
            }
            catch { }
        }

        private static byte[] ReadExact(NetworkStream stream, int count)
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

        // ------------------------------------------------------------- потоки

        /// <summary>
        /// Подключиться к цели, разобрав имя сами.
        ///
        /// Почему не `TcpClient.BeginConnect(host, port)`: .NET возьмёт адреса
        /// в порядке, который вернула система. На телефоне это часто IPv6
        /// первым, а IPv6-маршрута может не быть — попытка висит до таймаута
        /// ОС (десятки секунд), и клиент получает «host unreachable».
        ///
        /// Поэтому: разбираем имя сами, IPv4 идём первым, на каждый адрес
        /// свой короткий таймаут, остальные пробуем следом.
        /// </summary>
        private TcpClient ConnectUpstream(string host, int port, out string error)
        {
            error = null;

            System.Net.IPAddress[] addresses;

            if (System.Net.IPAddress.TryParse(host, out System.Net.IPAddress direct))
            {
                addresses = new[] { direct };
            }
            else
            {
                // Сначала свой резолвер через DoH. Системный здесь нельзя:
                // оператор подменяет ответы (youtube -> 198.18.0.4), и мы
                // уходим в чёрную дыру. DoH подменить нельзя — там сертификат.
                List<System.Net.IPAddress> doh = Doh.Resolve(host);

                if (doh.Count > 0)
                {
                    addresses = doh.ToArray();
                }
                else
                {
                    // DoH не ответил (сеть злая, 443 закрыт) — системный DNS
                    // лучше, чем ничего. Но результат проверяем на подлог.
                    try
                    {
                        addresses = System.Net.Dns.GetHostAddresses(host);

                        if (Doh.HasPoison(addresses))
                        {
                            Say(host + ": системный DNS отдал подложный адрес, DoH тоже недоступен — " +
                                "иду по подлогу, соединение скорее всего не откроется");
                        }
                    }
                    catch (Exception ex)
                    {
                        error = "DNS: " + ex.GetType().Name;
                        return null;
                    }
                }
            }

            if (addresses == null || addresses.Length == 0)
            {
                error = "DNS: имя не разрешилось";
                return null;
            }

            // IPv4 вперёд: на мобильных сетях он есть почти всегда
            Array.Sort(addresses, delegate (System.Net.IPAddress a, System.Net.IPAddress b)
            {
                int av = a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1;
                int bv = b.AddressFamily == AddressFamily.InterNetwork ? 0 : 1;
                return av.CompareTo(bv);
            });

            string tried = "";
            DateTime deadline = DateTime.UtcNow.AddSeconds(12);

            // Пишем, что именно разобрали: без этой строки «не удалось
            // подключиться к 87.250.250.68» не отличить от подлога DNS,
            // от блокировки по IP и от таймаута сети.
            string resolved = "";

            foreach (System.Net.IPAddress a in addresses)
            {
                if (resolved.Length > 0) resolved += ", ";
                resolved += a;
            }

            Say("резолв " + host + " -> " + resolved +
                (Doh.HasPoison(addresses) ? " (ПОДЛОГ)" : ""));

            // Внешний движок: отдаём ему уже разобранный IP, чтобы он не
            // резолвил сам через подменённый системный DNS.
            if (Config.ForwardPort > 0)
            {
                TcpClient forwarded = ConnectViaEngine(addresses, port, out error);

                if (forwarded != null) return forwarded;

                return null;
            }

            foreach (System.Net.IPAddress address in addresses)
            {
                if (DateTime.UtcNow >= deadline)
                {
                    tried += " (время вышло)";
                    break;
                }

                // Сокет строго по семейству цели, как в byedpi
                // (`nb_socket(dst->sa.sa_family, type)`). Dual-mode сокет
                // (`new TcpClient()`) здесь вреден: для IPv4-цели он остаётся
                // AF_INET6, и семейство сокета перестаёт соответствовать
                // семейству пакета — а от этого зависит и TTL, и маршрут.
                TcpClient client = new TcpClient(address.AddressFamily);
                client.NoDelay = true;

                // Вывести сокет из-под VPN.
                //
                // Зачем это обязательно. Android маршрутизирует трафик по
                // таблицам на UID. Для нашего приложения действует таблица
                // `main`, а в ней только локальная подсеть — `default` там нет
                // вовсе (default живёт в таблице физической сети, 1033).
                // Поэтому первое же `connect()` к внешнему адресу падает
                // мгновенно: `SocketException`, 6 мс, ни одного пакета.
                //
                // `VpnService.protect()` помечает конкретный сокет как «мимо
                // VPN», и ядро выдаёт ему маршрут физической сети. Это ровно то,
                // что делают ByeByeDPI и Zapret-Android. Привязывать процесс
                // (`BindProcessToNetwork`) нельзя: тогда сервис теряет доступ
                // к собственному tun — проверено, страница перестаёт грузиться.
                ProtectSocket(client);

                try
                {
                    IAsyncResult ar = client.BeginConnect(address, port, null, null);

                    DateTime started = DateTime.UtcNow;

                    // 6 секунд на адрес: больше — и клиент уже не ждёт
                    if (!ar.AsyncWaitHandle.WaitOne(6000))
                    {
                        Say("таймаут connect к " + address + ":" + port +
                            " через " + (int)(DateTime.UtcNow - started).TotalMilliseconds + " мс");
                        tried += " " + address + ":таймаут";
                        client.Close();
                        continue;
                    }

                    client.EndConnect(ar);

                    Say("connect " + address + ":" + port + " за " +
                        (int)(DateTime.UtcNow - started).TotalMilliseconds + " мс");

                    client.ReceiveTimeout = 60000;
                    client.SendTimeout = 60000;

                    if (tried.Length > 0) Say(host + " → " + address + " (после " + tried.Trim() + ")");

                    return client;
                }
                catch (Exception ex)
                {
                    // Код ошибки — не украшение: `NetworkUnreachable` и
                    // `ConnectionRefused` лечатся совершенно по-разному, а
                    // снаружи оба выглядят как «не удалось подключиться».
                    SocketException se = ex as SocketException;

                    tried += " " + address + ":" +
                             (se != null ? se.SocketErrorCode.ToString() : ex.GetType().Name);

                    try { client.Close(); } catch { }
                }
            }

            error = addresses.Length + " адрес(ов):" + tried;
            return null;
        }

        /// <summary>
        /// Куда сообщать о необходимости вывести сокет из-под VPN.
        ///
        /// Ставит VpnService при старте: `VpnService.protect(fd)`. Через делегат,
        /// а не прямой ссылкой, потому что Socks5Proxy работает и в режиме
        /// «только SOCKS5», где VPN нет вовсе — там protect не нужен и его нет.
        ///
        /// Принимает файловый дескриптор: на Android .NET сокет — это обычный
        /// fd, и `VpnService.Protect(int)` работает с ним напрямую.
        /// </summary>
        public static Func<int, bool> ProtectFd;

        /// <summary>Сколько сокетов вывели из-под VPN и сколько раз это не удалось.</summary>
        public static int ProtectedCount;
        public static int ProtectFailures;

        /// <summary>
        /// Пометить сокет как «мимо VPN».
        ///
        /// Без этого исходящее соединение из приложения, исключённого из VPN,
        /// падает мгновенно: у него нет маршрута наружу (в таблице `main`
        /// только локальная подсеть, а `default` живёт в таблице физической
        /// сети, куда ведёт fwmark). `protect()` и ставит этот fwmark.
        ///
        /// Ошибку не считаем фатальной: в режиме без VPN делегата нет вовсе, а
        /// если protect не сработал, соединение просто пойдёт как раньше —
        /// падать из-за этого нельзя, иначе прокси перестанет работать совсем.
        ///
        /// `internal`, а не `private`: тот же protect нужен проверкам, которые
        /// ходят наружу СВОИМ сокетом мимо прокси (TCP-проба адреса в
        /// `NetworkTuner`). В VPN-режиме без него connect() падает за 6 мс, и
        /// проба объявила бы «блок по IP» на любой сети с включённым туннелем.
        /// </summary>
        internal static void ProtectSocket(TcpClient client)
        {
            Func<int, bool> protect = ProtectFd;

            if (protect == null) return;

            try
            {
                int fd = (int)client.Client.Handle;

                if (fd < 0) return;

                if (protect(fd)) Interlocked.Increment(ref ProtectedCount);
                else Interlocked.Increment(ref ProtectFailures);
            }
            catch
            {
                Interlocked.Increment(ref ProtectFailures);
            }
        }

        /// <summary>
        /// То же для UDP-сокета.
        ///
        /// Зачем отдельная перегрузка, а не «protect один раз на процесс»:
        /// `VpnService.protect()` работает с КОНКРЕТНЫМ дескриптором, а не с
        /// приложением. Раньше protect вызывался только для TCP (`:1182`), а
        /// `out4`/`out6` создавались «как есть». В VPN-режиме у них нет
        /// маршрута наружу, поэтому `sendto` падал мгновенно, и весь UDP
        /// (DNS мимо нас, голос, QUIC) уходил в никуда без единой строки в
        /// журнале. `TcpClient` и `UdpClient` дают один и тот же fd-вид
        /// (`Socket.Handle`), поэтому логика повторена один в один.
        /// </summary>
        internal static void ProtectSocket(UdpClient client)
        {
            Func<int, bool> protect = ProtectFd;

            if (protect == null) return;

            try
            {
                int fd = (int)client.Client.Handle;

                if (fd < 0) return;

                if (protect(fd)) Interlocked.Increment(ref ProtectedCount);
                else Interlocked.Increment(ref ProtectFailures);
            }
            catch
            {
                Interlocked.Increment(ref ProtectFailures);
            }
        }

        // ------------------------------------------------- переразбор по SNI

        /// <summary>
        /// Порты, где первым байтом почти всегда идёт ClientHello.
        ///
        /// Не «443 и хватит»: у Discord и Cloudflare альтернативные порты
        /// 2053/2083/2087/2096/8443, и блокировка по адресу там такая же.
        /// Смысл списка — не «поймать побольше», а наоборот: не тратить 900 мс
        /// на порт, где клиент молчит, потому что сервер говорит первым
        /// (SMTP, MySQL, IMAP).
        /// </summary>
        private static bool IsTlsPort(int port)
        {
            return port == 443 || port == 8443 || port == 2053 ||
                   port == 2083 || port == 2087 || port == 2096;
        }

        /// <summary>
        /// Прочитать первый блок клиента, не трогая ReceiveTimeout.
        ///
        /// Почему через Poll, а не таймаутом потока: у клиентского сокета
        /// ReceiveTimeout = 0, и это осознанно (иначе тихие, но живые
        /// соединения рвутся через минуту — Telegram long poll, heartbeat
        /// Discord). Выставить его здесь — значит сломать это на весь сеанс.
        ///
        /// Читаем не «один read», а всю TLS-запись: hev иногда отдаёт
        /// ClientHello двумя-тремя кусками (в журнале это видно как
        /// «кусок #1/#2»), и SNI может оказаться во втором.
        /// </summary>
        private static byte[] ReadFirstBlock(TcpClient client, NetworkStream stream,
                                             out int length, out bool complete, int budgetMs)
        {
            length = 0;
            complete = false;

            byte[] buffer = new byte[8192];
            long deadline = Environment.TickCount64 + budgetMs;

            try
            {
                while (true)
                {
                    // Уже прочитанное НИКОГДА не выбрасываем.
                    //
                    // Раньше здесь стоял `return null`, и это теряло начало
                    // ClientHello: он пришёл кусками, первые байты прочитаны,
                    // таймер вышел — и в PumpUp уходил только ХВОСТ записи.
                    // Сервер такой обрывок не разбирает, TLS не поднимается, а
                    // снаружи это «сайт висит» без единой ошибки в журнале.
                    // Частичный блок безопасен: он уйдёт первым, остальное
                    // дочитает обычный цикл.
                    if (length >= buffer.Length) return buffer;

                    long left = deadline - Environment.TickCount64;
                    if (left <= 0) return length > 0 ? buffer : null;

                    // Poll в микросекундах. true — есть данные ИЛИ закрытие;
                    // закрытие отличит следующий Read (вернёт 0).
                    if (!client.Client.Poll((int)Math.Min(left * 1000, int.MaxValue), SelectMode.SelectRead))
                        return length > 0 ? buffer : null;

                    int n = stream.Read(buffer, length, buffer.Length - length);

                    if (n <= 0)
                    {
                        // Закрытие. Если что-то успели прочитать — отдаём: клиент
                        // мог отправить запрос и закрыть свою сторону записи.
                        return length > 0 ? buffer : null;
                    }

                    length += n;

                    // TLS-запись: 5 байт заголовка, длина лежит в 3-4.
                    if (length >= 5 && buffer[0] == 0x16 && buffer[1] == 0x03)
                    {
                        int need = 5 + ((buffer[3] << 8) | buffer[4]);

                        if (need > buffer.Length) need = buffer.Length;   // гиганта не ждём

                        if (length < need) continue;

                        // Полная запись: только её можно отправлять серверу как
                        // ЦЕЛОЕ рукопожатие. Неполная разбирается DPI как
                        // обрывок, фейк не отправляется, и сайт висит.
                        complete = true;

                        return buffer;
                    }

                    // Не TLS — дальше читать незачем: SNI там не будет.
                    return buffer;
                }
            }
            catch
            {
                return length > 0 ? buffer : null;
            }
        }

        /// <summary>
        /// Подключиться к адресу, зная имя сайта из ClientHello.
        ///
        /// Порядок попыток — от дешёвой к дорогой:
        ///   1. адрес, запомненный для этой пары (адрес, имя): он открывался;
        ///   2. сам адрес из пакета — обычный путь, для живого PoP на этом всё;
        ///   3. только при отказе — DoH по имени, до двух других адресов;
        ///   4. только при отказе — тот же сайт без «www.».
        ///
        /// Шаг 3 стоит сети, поэтому он не делается, пока шаг 2 не провалился:
        /// иначе мы бы замедлили КАЖДОЕ соединение ради редкого случая.
        /// </summary>
        private TcpClient ConnectBySni(string host, string sni, int port,
                                       byte[] hello, int helloLength,
                                       out byte[] reply, out int replyLength,
                                       out bool helloSent, out string error)
        {
            error = null;
            reply = null;
            replyLength = 0;
            helloSent = false;

            IPAddress original;

            if (!IPAddress.TryParse(host, out original))
            {
                error = "цель не адрес";
                return null;
            }

            // Проверять живость можно только когда есть чем: hello уже
            // прочитан, имя известно и порт — TLS. Иначе сервер вправе молчать
            // (он ждёт запрос), и проверка съела бы бюджет впустую.
            bool canProbe = hello != null && helloLength > 0 && sni.Length > 0 && IsTlsPort(port);

            if (sni.Length > 0 && Interlocked.Increment(ref _sniSeen) <= 30)
                Say("SNI из ClientHello: " + sni + " → " + host + ":" + port);

            // 1. Память маршрута: этот адрес для этого имени уже был мёртв,
            //    и мы знаем, какой открылся.
            bool knownDead = false;

            if (sni.Length > 0)
            {
                string remembered = RouteMemory.Lookup(host, sni);

                if (remembered != null)
                {
                    IPAddress working;

                    if (IPAddress.TryParse(remembered, out working) && !working.Equals(original))
                    {
                        TcpClient cached = ConnectOne(working, port, RerouteConnectMs, out error);

                        if (cached != null)
                        {
                            int got = 0;

                            if (canProbe)
                            {
                                reply = Probe(cached, hello, helloLength, host, out got);
                                if (got > 0) helloSent = true;
                            }

                            if (!canProbe || got > 0)
                            {
                                replyLength = got;

                                if (Interlocked.Increment(ref _sniRerouteOk) <= 30)
                                    Say("память маршрута: " + host + " (" + sni + ") → " + working);

                                return cached;
                            }

                            try { cached.Close(); } catch { }
                        }

                        // Запомненный адрес сам перестал отвечать. Забываем
                        // пару, иначе будем ходить в неё до конца TTL.
                        RouteMemory.Forget(host, sni);
                        knownDead = true;
                    }
                }
            }

            // 2. Адрес из пакета.
            //
            // Здесь НЕЛЬЗЯ судить по ответу движка: `ciadpi` отвечает на
            // CONNECT кодом 0 немедленно и соединяется асинхронно (он пишет
            // `connect: Connection timed out` уже ПОСЛЕ ответа). Поэтому
            // мёртвый адрес выглядит рабочим, и переразбор по SNI не
            // запускался НИКОГДА.
            //
            // Судим по ответу СЕРВЕРА: отправляем уже прочитанный hello и
            // ждём первый байт. TLS обязан ответить ServerHello сразу.
            //
            // Если сервер молчит — соединение НЕ закрываем, а держим как
            // запасное. Слишком большой бюджет ожидания убьёт медленный, но
            // живой сервер, поэтому «молчит» здесь означает «попробуем
            // другой адрес», а не «этот точно мёртв».
            TcpClient silent = null;

            if (!knownDead)
            {
                TcpClient direct = ConnectOne(original, port, FirstAttemptMs, out error);

                if (direct != null)
                {
                    if (!canProbe) { helloSent = false; return direct; }

                    int got = 0;
                    byte[] first = Probe(direct, hello, helloLength, host, out got);

                    if (got > 0)
                    {
                        helloSent = true;
                        reply = first;
                        replyLength = got;
                        return direct;
                    }

                    // Молчит. Запоминаем и пробуем переразбор.
                    silent = direct;

                    if (Interlocked.Increment(ref _silentDrops) <= 20)
                        Say("адрес " + original + " принял CONNECT, но не ответил за " +
                            FirstByteBudgetMs + " мс — ищу другой");
                }
            }

            // 3. Дальше нужен SNI: без имени переразбирать нечего. Не-TLS
            //    трафик (и TLS без server_name) идёт прежним путём — молча,
            //    без задержки и без ошибок.
            if (sni.Length == 0)
            {
                if (silent != null) return silent;

                if (error == null) error = "нет SNI";
                return null;
            }

            long deadline = Environment.TickCount64 + RerouteBudgetMs;

            TcpClient rerouted = TryReroute(original, sni, sni, port, deadline, RerouteAttempts,
                                            hello, helloLength, canProbe,
                                            out reply, out replyLength, out helloSent, ref error);

            if (rerouted != null)
            {
                if (silent != null) try { silent.Close(); } catch { }
                return rerouted;
            }

            // 4. «www.youtube.com» → «youtube.com».
            //
            // Это не догадка, а замер: www.youtube.com отдаёт 142.251.150.x,
            // где не открылся ни один из 8 адресов, а youtube.com отдаёт
            // 173.194.220.x, и открылись все четыре. Сертификат у них общий,
            // поэтому SNI остаётся прежним и клиент разницы не видит.
            string parent = ParentHost(sni);

            if (parent.Length > 0)
            {
                long parentDeadline = Environment.TickCount64 + RerouteParentBudgetMs;

                rerouted = TryReroute(original, sni, parent, port, parentDeadline, RerouteAttempts,
                                      hello, helloLength, canProbe,
                                      out reply, out replyLength, out helloSent, ref error);

                if (rerouted != null)
                {
                    if (silent != null) try { silent.Close(); } catch { }
                    return rerouted;
                }
            }

            // Ни один другой адрес не ответил. Отдаём исходное соединение:
            // `silent` — это уже открытый сокет, и hello на нём отправлен.
            // Данные могут прийти позже (сервер медленный), и тогда всё
            // работает; закрывать его было бы хуже.
            if (silent != null)
            {
                helloSent = canProbe;
                return silent;
            }

            return null;
        }

        /// <summary>
        /// Отправить hello и дождаться первого байта от сервера.
        ///
        /// Возвращает прочитанное (null — молчание) и длину в `got`.
        ///
        /// ПОЧЕМУ ЭТО НЕ ПРОСТО «ПРОВЕРКА». Прочитанные байты — начало
        /// ответа этого соединения (ServerHello). Их нельзя выбросить: TLS на
        /// клиенте ждёт именно их, и без них рукопожатие зависнет. Поэтому
        /// они уходят в `PumpDown` через `reply`/`replyLength`.
        ///
        /// ПОЧЕМУ НЕ ЗАКРЫВАЕМ ПРИ МОЛЧАНИИ. 700 мс — это запас на медленный
        /// канал, а не приговор. Решение «мёртв / жив» принимает вызывающий:
        /// он сначала ищет другой адрес и только потом возвращается сюда.
        /// </summary>
        private byte[] Probe(TcpClient client, byte[] hello, int helloLength,
                             string host, out int got)
        {
            got = 0;

            try
            {
                SendFirst(client.Client, hello, helloLength, host);

                Socket socket = client.Client;
                long deadline = Environment.TickCount64 + FirstByteBudgetMs;

                byte[] buffer = new byte[16384];

                while (true)
                {
                    long left = deadline - Environment.TickCount64;

                    if (left <= 0) return null;

                    if (!socket.Poll((int)Math.Min(left * 1000, int.MaxValue), SelectMode.SelectRead))
                        return null;

                    int n = socket.Receive(buffer, 0, buffer.Length, SocketFlags.None);

                    if (n <= 0) return null;   // закрытие

                    got = n;
                    return buffer;
                }
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Спросить DoH про имя и попробовать другие его адреса.
        ///
        /// `sni` — имя, под которым пойдёт TLS (оно в ClientHello и не меняется),
        /// `name` — что спрашиваем у DoH. Обычно это одно и то же; на шаге 4
        /// они расходятся (спрашиваем родителя, а SNI остаётся исходным).
        /// </summary>
        private TcpClient TryReroute(IPAddress original, string sni, string name, int port,
                                     long deadline, int attempts,
                                     byte[] hello, int helloLength, bool canProbe,
                                     out byte[] reply, out int replyLength, out bool helloSent,
                                     ref string error)
        {
            reply = null;
            replyLength = 0;
            helloSent = false;

            List<IPAddress> addresses = ResolveWithin(name, RerouteDohBudgetMs);

            if (addresses.Count == 0)
            {
                Say("переразбор: DoH не дал адресов для " + name);
                return null;
            }

            string tried = "";
            int done = 0;

            foreach (IPAddress address in OrderCandidates(addresses, original))
            {
                if (done >= attempts) break;

                long left = deadline - Environment.TickCount64;

                if (left < RerouteMinSliceMs) break;

                done++;

                int budget = (int)Math.Min(RerouteConnectMs, left);

                TcpClient client = ConnectOne(address, port, budget, out error);

                if (client == null)
                {
                    tried += " " + address;
                    continue;
                }

                // Тот же критерий, что и для исходного адреса: не «движок
                // сказал да», а «сервер ответил на hello». Иначе переразбор
                // «находил» мёртвые адреса и запоминал их как рабочие.
                int got = 0;

                if (canProbe)
                {
                    // Передаём `sni` (настоящее имя из ClientHello), а не
                    // `name`: на шаге 4 `name` — родитель для DoH, тогда как
                    // рукопожатие по-прежнему идёт под исходным именем.
                    reply = Probe(client, hello, helloLength, sni, out got);

                    if (got <= 0)
                    {
                        try { client.Close(); } catch { }

                        tried += " " + address + "(молчит)";
                        reply = null;
                        continue;
                    }
                }

                // Запоминаем пару (мёртвый адрес, имя) → рабочий адрес.
                // Страница откроет ещё 5-7 соединений к тому же мёртвому
                // адресу, и каждое пойдёт сразу сюда, без таймаута.
                RouteMemory.Remember(original.ToString(), sni, address.ToString());

                Interlocked.Increment(ref _sniRerouteOk);

                Say("переразбор: " + original + " (" + sni + ") не открылся, " +
                    "но " + address + " из " + name + " ответил — запомнил");

                replyLength = got;
                helloSent = canProbe;

                return client;
            }

            if (tried.Length > 0) Say("переразбор: " + name + " — не помогли" + tried);

            reply = null;
            replyLength = 0;

            return null;
        }

        /// <summary>
        /// Одна попытка соединения: через движок или напрямую.
        ///
        /// Через движок — всегда, когда он есть: только он делает desync.
        /// Переразбор без обхода бессмыслен: рабочий адрес на этой сети тоже
        /// требует разреза (youtube.com открывается через движок, а не «сам»).
        /// </summary>
        private TcpClient ConnectOne(IPAddress address, int port, int timeoutMs, out string error)
        {
            error = null;

            if (Config.ForwardPort > 0)
                return ConnectViaEngine(new[] { address }, port, timeoutMs, out error);

            return ConnectDirectOne(address, port, timeoutMs, out error);
        }

        /// <summary>
        /// Прямое соединение с одним адресом (внешнего движка нет).
        ///
        /// Отдельно от ConnectUpstream, чтобы не трогать горячий путь: там свой
        /// перебор адресов с общим дедлайном 12 с и сортировкой IPv4 вперёд.
        /// Здесь нужна ровно одна попытка с заданным бюджетом.
        /// </summary>
        private TcpClient ConnectDirectOne(IPAddress address, int port, int timeoutMs, out string error)
        {
            error = null;

            // Сокет строго по семейству цели, как в byedpi: от семейства
            // зависят и TTL, и маршрут.
            TcpClient client = new TcpClient(address.AddressFamily);
            client.NoDelay = true;

            ProtectSocket(client);

            try
            {
                IAsyncResult ar = client.BeginConnect(address, port, null, null);

                long started = Environment.TickCount64;

                if (!ar.AsyncWaitHandle.WaitOne(timeoutMs))
                {
                    error = "таймаут " + timeoutMs + " мс";

                    try { client.Close(); } catch { }
                    return null;
                }

                client.EndConnect(ar);

                client.ReceiveTimeout = 60000;
                client.SendTimeout = 60000;

                Say("connect " + address + ":" + port + " за " +
                    (Environment.TickCount64 - started) + " мс");

                return client;
            }
            catch (Exception ex)
            {
                SocketException se = ex as SocketException;

                error = se != null ? se.SocketErrorCode.ToString() : ex.GetType().Name;

                try { client.Close(); } catch { }
                return null;
            }
        }

        /// <summary>
        /// DoH с бюджетом. Пустой список — не успели или не ответили.
        ///
        /// Запрос уходит в отдельный поток и НЕ отменяется: если мы не
        /// дождались, он всё равно доработает и положит ответ в кэш DoH.
        /// Следующее соединение к тому же имени получит его мгновенно, так что
        /// «не успели» здесь не значит «не узнаем никогда».
        /// </summary>
        private static List<IPAddress> ResolveWithin(string host, int budgetMs)
        {
            if (string.IsNullOrEmpty(host)) return new List<IPAddress>();

            List<IPAddress> result = null;

            Thread worker = new Thread(delegate ()
            {
                try { result = Doh.Resolve(host); }
                catch { }
            })
            {
                IsBackground = true,
                Name = "sni-doh"
            };

            worker.Start();

            if (!worker.Join(budgetMs)) return new List<IPAddress>();

            return result ?? new List<IPAddress>();
        }

        /// <summary>
        /// Кандидаты в порядке попыток: IPv4 вперёд, исходный адрес выброшен.
        ///
        /// Исходный выбрасываем потому, что мы сюда попали после его отказа:
        /// пробовать его ещё раз — значит заплатить ещё один таймаут.
        /// </summary>
        private List<IPAddress> OrderCandidates(List<IPAddress> addresses, IPAddress skip)
        {
            List<IPAddress> result = new List<IPAddress>();

            if (addresses == null) return result;

            foreach (IPAddress address in addresses)
            {
                if (address == null) continue;
                if (skip != null && address.Equals(skip)) continue;

                // Движок принимает только IPv4 (ConnectViaEngine пропускает
                // остальные молча), поэтому в режиме движка IPv6-кандидат —
                // это потраченная попытка.
                if (Config.ForwardPort > 0 && address.AddressFamily != AddressFamily.InterNetwork) continue;

                if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)) continue;
                if (IPAddress.IsLoopback(address)) continue;
                if (result.Contains(address)) continue;

                result.Add(address);
            }

            result.Sort(delegate (IPAddress a, IPAddress b)
            {
                int av = a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1;
                int bv = b.AddressFamily == AddressFamily.InterNetwork ? 0 : 1;

                return av.CompareTo(bv);
            });

            return result;
        }

        /// <summary>
        /// «www.youtube.com» → «youtube.com». Пусто — отбрасывать нечего.
        ///
        /// Только приставка «www.»: это единственная форма, где родительский
        /// домен почти всегда обслуживает то же самое и тот же сертификат.
        /// Снимать произвольную метку нельзя: для rr1---sn-xxx.googlevideo.com
        /// родитель чужой, и клиент получил бы ошибку сертификата вместо
        /// таймаута — то есть обмен одного вида поломки на другой, заметный.
        /// </summary>
        private static string ParentHost(string host)
        {
            if (string.IsNullOrEmpty(host)) return "";

            string name = host.TrimEnd('.').ToLowerInvariant();

            if (!name.StartsWith("www.", StringComparison.Ordinal)) return "";

            string parent = name.Substring(4);

            // Домен второго уровня: минимум одна точка внутри.
            if (parent.IndexOf('.') <= 0) return "";

            return parent;
        }

        /// <summary>
        /// Подключиться через внешний движок (ciadpi) по SOCKS5.
        ///
        /// Отдаём ему IP, а не имя: имя он разберёт системным DNS, а тот
        /// подменён оператором (youtube -> 198.18.0.4). Наш DoH уже дал
        /// настоящий адрес, его и передаём.
        /// </summary>
        private TcpClient ConnectViaEngine(System.Net.IPAddress[] addresses, int port, out string error)
        {
            return ConnectViaEngine(addresses, port, 30000, out error);
        }

        /// <summary>
        /// То же, но с бюджетом на ответ движка.
        ///
        /// `replyTimeoutMs` — сколько ждём, пока ciadpi ответит на CONNECT.
        /// Именно здесь сидит цена мёртвого адреса: движок сам соединяется с
        /// целью и молчит до своего таймаута (~10 с, видно в журнале как
        /// `byedpi: connect: Connection timed out`). Для переразбора ждать
        /// столько нельзя — закрываем свой конец, движок бросает попытку.
        /// </summary>
        private TcpClient ConnectViaEngine(System.Net.IPAddress[] addresses, int port,
                                           int replyTimeoutMs, out string error)
        {
            error = null;

            foreach (System.Net.IPAddress address in addresses)
            {
                if (address.AddressFamily != AddressFamily.InterNetwork) continue;

                TcpClient client = new TcpClient();

                try
                {
                    IAsyncResult ar = client.BeginConnect(System.Net.IPAddress.Loopback, Config.ForwardPort, null, null);

                    // Подключение к самому движку — локальное и мгновенное, но
                    // и его ограничиваем бюджетом: при переразборе 900 мс ждать
                    // «залипший» ciadpi три секунды нельзя.
                    int connectBudget = replyTimeoutMs < 3000 ? replyTimeoutMs : 3000;

                    if (!ar.AsyncWaitHandle.WaitOne(connectBudget))
                    {
                        client.Close();
                        continue;
                    }

                    client.EndConnect(ar);

                    client.NoDelay = true;
                    client.ReceiveTimeout = replyTimeoutMs;
                    client.SendTimeout = replyTimeoutMs;

                    NetworkStream stream = client.GetStream();

                    // приветствие без аутентификации
                    stream.Write(new byte[] { 5, 1, 0 }, 0, 3);

                    byte[] hello = ReadExact(stream, 2);

                    if (hello == null || hello[1] != 0)
                    {
                        client.Close();
                        error = "движок не принял приветствие SOCKS5";
                        continue;
                    }

                    byte[] ip = address.GetAddressBytes();
                    byte[] request = new byte[10];

                    request[0] = 5;
                    request[1] = 1;   // CONNECT
                    request[2] = 0;
                    request[3] = 1;   // IPv4
                    Buffer.BlockCopy(ip, 0, request, 4, 4);
                    request[8] = (byte)(port >> 8);
                    request[9] = (byte)(port & 0xFF);

                    stream.Write(request, 0, request.Length);

                    byte[] reply = ReadExact(stream, 10);

                    // Диагностика ответа движка. Длина ответа SOCKS5 зависит от
                    // ATYP: 10 для IPv4, 22 для IPv6, переменная для имени.
                    // Читать всегда 10 — значит оставить хвост в потоке, и он
                    // придёт клиенту как мусор перед настоящими данными.
                    if (Interlocked.Increment(ref _engineReplies) <= 30)
                        Say("движок: " + address + ":" + port + " -> ответ " +
                            (reply == null ? "нет" : "код=" + reply[1] + " atyp=" + reply[3]));

                    if (reply == null || reply[1] != 0)
                    {
                        client.Close();
                        error = "движок отказал в CONNECT (код " +
                                (reply == null ? "?" : reply[1].ToString()) + ")";
                        continue;
                    }

                    // Таймаут соединения не должен остаться на фазе данных:
                    // с бюджетом 900 мс переразбора живое соединение рвалось бы
                    // на первой же паузе. 60 с — как у прямого пути.
                    client.ReceiveTimeout = 60000;
                    client.SendTimeout = 60000;

                    return client;
                }
                catch (Exception ex)
                {
                    try { client.Close(); } catch { }
                    error = ex.GetType().Name;
                }
            }

            if (error == null) error = "движок: нет IPv4-адресов";

            return null;
        }

        private void PumpUp(NetworkStream fromClient, TcpClient upstream, string host,
                            byte[] prefetched, int prefetchedLength)
        {
            NetworkStream toServer = upstream.GetStream();
            byte[] buffer = new byte[32 * 1024];
            bool first = true;
            int chunk = 0;

            try
            {
                // Блок, прочитанный ДО соединения (он понадобился для SNI),
                // отправляем первым. Через SendFirst — значит desync применяется
                // к нему так же, как к любому первому куску: разрез, фейк,
                // disorder. Для внешнего движка SendFirst просто отдаёт байты.
                if (prefetched != null && prefetchedLength > 0)
                {
                    first = false;

                    SendFirst(upstream.Client, prefetched, prefetchedLength, host);
                    toServer.Flush();

                    Interlocked.Add(ref _bytesUp, prefetchedLength);
                }

                while (_running)
                {
                    int n = fromClient.Read(buffer, 0, buffer.Length);
                    if (n <= 0) break;

                    // Диагностика размера первого куска.
                    //
                    // Через внешний движок desync делает byedpi, и ему нужен
                    // ЦЕЛЫЙ ClientHello в одном write: он ищет TLS-запись и
                    // подставляет фейк перед ней. Если hev отдаёт ClientHello
                    // двумя-тремя кусками, движок видит обрывок, TLS не
                    // распознаёт, фейка нет — и заблокированный сайт висит до
                    // таймаута, хотя HTTP (который не блокируют) качается
                    // мегабайтами. Ровно это и наблюдалось в VPN-режиме.
                    chunk++;

                    if (chunk <= 3)
                    {
                        Say("кусок #" + chunk + ": " + n + " Б" +
                            (n > 0 ? ", начало " + Hex(data: buffer, offset: 0, count: Math.Min(n, 6)) : ""));
                    }

                    if (first)
                    {
                        first = false;
                        SendFirst(upstream.Client, buffer, n, host);
                    }
                    else
                    {
                        toServer.Write(buffer, 0, n);
                    }

                    toServer.Flush();
                    Interlocked.Add(ref _bytesUp, n);
                }
            }
            catch { }
            finally
            {
                // ПОЛУЗАКРЫТИЕ, а не Close.
                //
                // Раньше здесь стоял `toServer.Close()`, и это ломало КАЖДОЕ
                // соединение с half-close: клиент закончил отправку (или hev
                // закрыл свою половину), PumpUp выходил и закрывал сокет
                // ЦЕЛИКОМ — а PumpDown в этот момент ещё читал ответ сервера
                // и падал с ObjectDisposedException. В журнале это выглядело
                // как «сессия открыта, вверх 0 Б, вниз 0 Б, 8 мс»: соединение
                // есть, данных нет, причина не видна.
                //
                // Shutdown(Send) отправляет FIN и оставляет чтение живым —
                // сервер дописывает ответ, PumpDown его дочитывает.
                // Так же сделано в десктопной версии (HttpProxyServer.PumpUp).
                try { upstream.Client.Shutdown(SocketShutdown.Send); }
                catch { }
            }
        }

        /// <summary>Первые байты в hex — чтобы видеть, начинается ли кусок с TLS.</summary>
        private static string Hex(byte[] data, int offset, int count)
        {
            if (data == null || count <= 0) return "";

            System.Text.StringBuilder sb = new System.Text.StringBuilder(count * 3);

            for (int i = 0; i < count && offset + i < data.Length; i++)
            {
                if (i > 0) sb.Append(' ');
                sb.Append(data[offset + i].ToString("x2"));
            }

            return sb.ToString();
        }

        private void PumpDown(NetworkStream fromServer, NetworkStream toClient,
                              byte[] prefix, int prefixLength)
        {
            byte[] buffer = new byte[32 * 1024];

            try
            {
                // Начало ответа, прочитанное при проверке живости адреса
                // (см. `ProbeAlive`). Оно принадлежит ЭТОМУ соединению, и без
                // него TLS-клиент не получит ServerHello — то есть рукопожатие
                // зависнет навсегда. Отдаём первым, до обычного цикла.
                if (prefix != null && prefixLength > 0)
                {
                    toClient.Write(prefix, 0, prefixLength);
                    toClient.Flush();

                    Interlocked.Add(ref _bytesDown, prefixLength);

                    if (Interlocked.Increment(ref _downChunks) <= 5)
                        Say("вниз: первым " + prefixLength + " Б (из проверки адреса), начало " +
                            Hex(prefix, 0, Math.Min(prefixLength, 6)));
                }

                while (_running)
                {
                    int n = fromServer.Read(buffer, 0, buffer.Length);
                    if (n <= 0) break;

                    toClient.Write(buffer, 0, n);
                    toClient.Flush();

                    Interlocked.Add(ref _bytesDown, n);

                    // Диагностика обратного потока. Без неё «вниз 0 Б» при
                    // «код=0» неотличимо от трёх разных поломок: сервер
                    // молчит, мы прочитали и потеряли на записи клиенту,
                    // или клиент уже закрыт.
                    if (Interlocked.Increment(ref _downChunks) <= 5)
                        Say("вниз: кусок " + n + " Б, начало " +
                            Hex(buffer, 0, Math.Min(n, 6)));
                }
            }
            catch (Exception ex)
            {
                // Раньше здесь стоял голый `catch { }`, и самый частый отказ в
                // туннеле — «сервер ответил, а до клиента не дошло» — не оставлял
                // в журнале ни строки. Снаружи это «страница висит».
                if (Interlocked.Increment(ref _downErrors) <= 10)
                    Say("вниз: " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                if (Interlocked.Read(ref _downChunks) == 0 &&
                    Interlocked.Increment(ref _downEmpty) <= 5)
                    Say("вниз: ни одного байта от сервера");

                try { toClient.Close(); } catch { }
            }
        }

        /// <summary>
        /// Отправить первый кусок по выбранной технике.
        ///
        /// Всё, что здесь происходит, — обычные `send()` на уже открытом
        /// сокете: никаких raw-сокетов и никакого root. Именно поэтому набор
        /// техник ограничен (см. `DesyncPresets`), но и его хватает, чтобы DPI
        /// не собрал ClientHello целиком.
        /// </summary>
        private void SendFirst(Socket socket, byte[] data, int length, string host)
        {
            bool tls = length >= 2 && data[0] == 0x16 && data[1] == 0x03;

            // Через внешний движок desync делает он сам — здесь только передача.
            if (Config.ForwardPort > 0)
            {
                SendAll(socket, data, 0, length);
                return;
            }

            if (!Config.Enabled || length < 3 || (Config.OnlyTls && !tls))
            {
                SendAll(socket, data, 0, length);
                return;
            }

            int[] cuts = NormalizePositions(Config.Positions, length, data, Config.PositionHint);

            // Фейк — первым, до настоящих кусков. Порядок важен: DPI должен
            // увидеть подставное рукопожатие РАНЬШЕ настоящего, иначе он
            // разберёт настоящее и заблокирует поток.
            if (Config.Fake) SendFake(socket, length, host);

            if (cuts.Length == 0)
            {
                SendAll(socket, data, 0, length);
                return;
            }

            if (Config.Disorder) SendSacrificial(socket, data, cuts[cuts.Length - 1], length);

            int start = 0;
            bool oobDone = false;

            foreach (int cut in cuts)
            {
                if (cut <= start) continue;

                SendAll(socket, data, start, cut - start);

                if (Config.Oob && !oobDone)
                {
                    oobDone = true;

                    try { socket.Send(data, cut, 1, SocketFlags.OutOfBand); }
                    catch { }

                    start = cut + 1;
                }
                else
                {
                    start = cut;
                }

                if (Config.DelayMs > 0) Thread.Sleep(Config.DelayMs);
            }

            if (start < length) SendAll(socket, data, start, length - start);
        }

        /// <summary>
        /// Отправить подставной ClientHello с низким TTL.
        ///
        /// Почему это работает (проверено на живой сети, а не в теории):
        /// DPI стоит в пределах восьми хопов и видит законченное рукопожатие
        /// с безобидным именем — и помечает соединение как проверенное.
        /// Настоящий ClientHello уходит следом и уже не разбирается.
        ///
        /// TTL восстанавливается сразу после отправки: иначе настоящие куски
        /// тоже умрут в пути, и соединение просто не откроется.
        /// </summary>
        private void SendFake(Socket socket, int length, string host)
        {
            try
            {
                // Берём снятый hello ДЛЯ ФЕЙКОВОГО ДОМЕНА и используем как есть.
                //
                // Раньше делалось наоборот: снимался hello целевого домена и
                // SNI в нём подменялся на безобидный с добивкой буквами 'a' до
                // прежней длины. Получалось «www.google.comaaaaaa» — не
                // существующий домен, и DPI такой SNI не считал своим. Фейк
                // уходил, но не срабатывал.
                //
                // Длина при этом не подгоняется: byedpi тоже отправляет фейк
                // фиксированного размера (295 байт) и это не мешает.
                byte[] fake = null;

                if (Config.UseRealHello)
                {
                    fake = HelloCapture.Cached(Config.FakeSni);

                    if (fake == null) HelloCapture.Warm(Config.FakeSni);
                }

                if (fake == null) fake = FakeTls.ClientHello(Config.FakeSni, 0);

                if (fake == null || fake.Length == 0) return;

                Say("фейк: " + fake.Length + " Б, TTL " + Config.FakeTtl +
                    ", SNI " + Config.FakeSni + ", настоящий " + length + " Б");

                int saved = GetTtl(socket);

                try
                {
                    SetTtl(socket, Config.FakeTtl);

                    // Проверяем, что TTL действительно применился. Если ядро
                    // его игнорирует, фейк дойдёт до сервера, тот получит два
                    // рукопожатия подряд и оборвёт соединение — снаружи это
                    // выглядит как «TLS не поднимается» без причины.
                    int applied = GetTtl(socket);

                    if (applied != Config.FakeTtl)
                    {
                        Say("ВНИМАНИЕ: TTL не применился (просили " + Config.FakeTtl +
                            ", стало " + applied + ") — фейк дойдёт до сервера");
                    }

                    SendAll(socket, fake, 0, fake.Length);
                }
                finally
                {
                    SetTtl(socket, saved);
                }

                // Фейк не считается полезной нагрузкой: он не доходит до
                // сервера, и прибавлять его к счётчику «вверх» нечестно.
            }
            catch
            {
                // Не смогли отправить фейк — продолжаем без него: соединение
                // должно открыться хотя бы так, как умеет.
            }
        }

        /// <summary>
        /// Жертвенный пакет для disorder: хвост ClientHello с TTL=1.
        ///
        /// Сервер его не получит — TTL кончится на первом маршрутизаторе. DPI
        /// обычно стоит ближе и увидит, что поток пришёл «не по порядку», после
        /// чего его сборка ClientHello ломается. Настоящие куски уходят следом
        /// с восстановленным TTL.
        /// </summary>
        private static void SendSacrificial(Socket socket, byte[] data, int from, int length)
        {
            if (from >= length) return;

            int saved = 64;

            try
            {
                saved = GetTtl(socket);

                SetTtl(socket, 1);

                try { socket.Send(data, from, length - from, SocketFlags.None); }
                catch { }
            }
            catch { }
            finally
            {
                try { SetTtl(socket, saved); } catch { }
            }
        }

        /// <summary>
        /// Прочитать TTL. Читаем IPv4-значение: цели у нас IPv4 (IPv4 сортируется
        /// первым), а на dual-mode сокете IPv6-значение к делу не относится —
        /// именно из-за этого проверка «TTL применился» раньше врала.
        /// </summary>
        private static int GetTtl(Socket socket)
        {
            try
            {
                return (int)socket.GetSocketOption(SocketOptionLevel.IP, SocketOptionName.IpTimeToLive);
            }
            catch
            {
            }

            try
            {
                return (int)socket.GetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.HopLimit);
            }
            catch
            {
            }

            return 64;
        }

        /// <summary>
        /// Поставить TTL.
        ///
        /// ВАЖНО: ставим И IPv4, И IPv6 — как делает byedpi. Сокет создаётся
        /// dual-mode (`new TcpClient()`), и его AddressFamily == InterNetworkV6
        /// даже когда пакет уходит по IPv4. Если выбрать уровень по семейству,
        /// то для IPv4-пакета выставится только IPV6_UNICAST_HOPS, а IP_TTL
        /// останется 64 — фейк дойдёт до сервера, тот получит два рукопожатия
        /// подряд и оборвёт соединение.
        ///
        /// Симптом ровно такой: TCP встаёт за 40 мс, а TLS рвётся, и в логе
        /// «TTL применился», потому что проверка читала то же IPv6-значение.
        /// </summary>
        private static void SetTtl(Socket socket, int ttl)
        {
            if (ttl < 1) ttl = 1;
            if (ttl > 255) ttl = 255;

            bool ok4 = false;
            bool ok6 = false;

            try
            {
                socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.IpTimeToLive, ttl);
                ok4 = true;
            }
            catch
            {
            }

            try
            {
                socket.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.HopLimit, ttl);
                ok6 = true;
            }
            catch
            {
            }

            if (!ok4 && !ok6) throw new SocketException((int)SocketError.OperationAborted);
        }

        /// <summary>Позиции разреза: только осмысленные, по возрастанию.</summary>
        private static int[] NormalizePositions(int[] positions, int length)
        {
            if (positions == null || positions.Length == 0) return new int[0];

            List<int> valid = new List<int>();

            foreach (int pos in positions)
            {
                if (pos < 1 || pos >= length) continue;
                if (valid.Contains(pos)) continue;

                valid.Add(pos);
            }

            valid.Sort();

            return valid.ToArray();
        }

        /// <summary>
        /// Позиции разреза с учётом смысловых подсказок из конфигов zapret.
        ///
        /// `midsld` — середина домена второго уровня: DPI ищет имя целиком, а
        /// разрез ровно посередине не даёт собрать его даже склейкой соседних
        /// сегментов. `sniext+1` — сразу после расширения SNI: имя остаётся в
        /// первом сегменте, но разорвано от остального рукопожатия.
        ///
        /// Считаем по самому ClientHello: заранее эти числа не известны, они
        /// зависят от длины домена.
        /// </summary>
        private static int[] NormalizePositions(int[] positions, int length, byte[] data, string hint)
        {
            List<int> valid = new List<int>(NormalizePositions(positions, length));

            if (!string.IsNullOrEmpty(hint))
            {
                int computed = ComputeHint(hint, data, length);

                if (computed > 0 && computed < length && !valid.Contains(computed))
                {
                    valid.Add(computed);
                    valid.Sort();
                }
            }

            return valid.ToArray();
        }

        /// <summary>Посчитать позицию по подсказке. 0 — не вышло.</summary>
        private static int ComputeHint(string hint, byte[] data, int length)
        {
            try
            {
                int nameStart, nameLength;

                if (!FindServerName(data, length, out nameStart, out nameLength)) return 0;

                if (hint == "midsld")
                {
                    // Домен второго уровня — последние две метки: example.com.
                    // Середина имени и есть самое ценное место для разреза.
                    return nameStart + nameLength / 2;
                }

                if (hint == "sniext" || hint == "sniext+1" || hint == "host")
                {
                    // Конец расширения server_name: имя целиком остаётся слева.
                    int end = nameStart + nameLength;

                    if (hint == "sniext+1") end++;

                    return end;
                }
            }
            catch
            {
            }

            return 0;
        }

        /// <summary>
        /// Найти имя хоста в ClientHello. Разбор по структуре RFC 8446, а не
        /// поиском подстроки: имя может случайно совпасть с байтами в другом
        /// расширении.
        /// </summary>
        private static bool FindServerName(byte[] data, int length, out int offset, out int size)
        {
            offset = 0;
            size = 0;

            if (data == null || length < 44) return false;

            int p = 5;                                  // заголовок записи
            if (p + 4 > length) return false;
            if (data[p] != 0x01) return false;          // ClientHello

            p += 4;                                     // тип + длина
            p += 2;                                     // legacy_version
            p += 32;                                    // random

            if (p >= length) return false;

            int sessionId = data[p];
            p += 1 + sessionId;

            if (p + 2 > length) return false;

            int cipherLength = (data[p] << 8) | data[p + 1];
            p += 2 + cipherLength;

            if (p >= length) return false;

            int compression = data[p];
            p += 1 + compression;

            if (p + 2 > length) return false;

            int extensionsLength = (data[p] << 8) | data[p + 1];
            p += 2;

            int end = Math.Min(p + extensionsLength, length);

            while (p + 4 <= end)
            {
                int type = (data[p] << 8) | data[p + 1];
                int extSize = (data[p + 2] << 8) | data[p + 3];

                p += 4;

                if (type == 0x0000)
                {
                    if (p + 5 > length) return false;

                    int listLength = (data[p] << 8) | data[p + 1];
                    int q = p + 2;
                    int listEnd = Math.Min(q + listLength, length);

                    while (q + 3 <= listEnd)
                    {
                        int nameType = data[q];
                        int nameLength = (data[q + 1] << 8) | data[q + 2];

                        q += 3;

                        if (nameType == 0 && q + nameLength <= length)
                        {
                            offset = q;
                            size = nameLength;

                            return nameLength > 0;
                        }

                        q += nameLength;
                    }

                    return false;
                }

                p += extSize;
            }

            return false;
        }

        /// <summary>Отправить весь кусок: `send` может отправить меньше.</summary>
        private static void SendAll(Socket socket, byte[] data, int offset, int count)
        {
            while (count > 0)
            {
                int sent = socket.Send(data, offset, count, SocketFlags.None);
                if (sent <= 0) return;

                offset += sent;
                count -= sent;
            }
        }

        private void Say(string message)
        {
            Action<string> handler = Log;
            if (handler == null) return;

            try { handler(message); } catch { }
        }
    }
}