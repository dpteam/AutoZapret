using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Net;
using Android.OS;
using AutoZapret.Android.Engine;
using AutoZapret.Core;

namespace AutoZapret.Android
{
    /// <summary>
    /// VPN-режим: весь трафик приложений заворачивается в наш SOCKS5.
    ///
    /// Схема повторяет ByeByeDPI (см. refs/byebyedpi):
    ///
    ///   приложения → TUN (этот сервис) → hev-socks5-tunnel (tun2socks)
    ///              → SOCKS5 127.0.0.1 → интернет
    ///
    /// Desync живёт в SOCKS5 (наш Socks5Proxy), а не здесь: сервис — только
    /// транспорт. Поэтому один и тот же движок работает и в режиме «прокси»
    /// (приложения ходят в SOCKS сами), и в режиме VPN.
    /// </summary>
    [Service(Exported = false, Permission = "android.permission.BIND_VPN_SERVICE",
             ForegroundServiceType = ForegroundService.TypeSystemExempted)]
    [IntentFilter(new[] { "android.net.VpnService" })]
    public sealed class ZapretVpnService : VpnService
    {
        public const string ActionStart = "ru.autozapret.android.START";
        public const string ActionStop = "ru.autozapret.android.STOP";

        /// <summary>
        /// Режим «только прокси», без туннеля.
        ///
        /// Отдельные действия, потому что режим прокси ОБЯЗАН жить в
        /// foreground-сервисе. Проверено на телефоне: без FGS система ставит
        /// приложению `effective=APP_BACKGROUND` и firewall-правило
        /// `10331-background-default` — весь фоновый трафик режется, и любое
        /// соединение висит до таймаута. Снаружи это выглядело как «обход не
        /// работает», хотя сеть в порядке: из-под shell тот же запрос отвечал
        /// 200 за 0,5 с.
        /// </summary>
        public const string ActionProxyStart = "ru.autozapret.android.PROXY_START";
        public const string ActionProxyStop = "ru.autozapret.android.PROXY_STOP";

        /// <summary>
        /// Telegram MTProto-прокси: отдельные действия, потому что это
        /// независимая функция. Включать её через PROXY_START нельзя — там
        /// SOCKS5-обход, и «выключить обход» не должно гасить Telegram-прокси
        /// у того, кто им пользуется.
        /// </summary>
        public const string ActionTgProxyStart = "ru.autozapret.android.TGPROXY_START";
        public const string ActionTgProxyStop = "ru.autozapret.android.TGPROXY_STOP";

        /// <summary>Broadcast из кнопки в уведомлении: остановить туннель.</summary>
        public const string ActionStopBroadcast = "ru.autozapret.android.STOP_FROM_NOTIFICATION";

        private const int NotificationId = 42;
        private const string ChannelId = "autozapret-vpn";

        /// <summary>
        /// Техника обхода по умолчанию. ОДНО место для интерфейса и сервиса.
        ///
        /// Почему именно fake, а не разрез. Разрез (split) режет TLS
        /// ClientHello на два сегмента, и это помогает там, где DPI собирает
        /// рукопожатие из кусков. Fake отправляет подставной пакет, который
        /// DPI принимает за начало соединения, — и работает там, где разрез
        /// не пробивает.
        ///
        /// Проверено на Nothing A015 (Android 16), MTS LTE:
        ///   split1 / split2 / multisplit -> example.com ок, youtube/discord таймаут
        ///   disorder / oob               -> не проходит даже example.com
        ///   fake8                        -> example.com, youtube, discord,
        ///                                   google, cdn.discordapp — ок
        ///
        /// На Wi-Fi тот же результат, то есть дело не в провайдере, а в
        /// технике: разрез на этом устройстве не пробивает ничего, кроме
        /// незаблокированных сайтов.
        ///
        /// Раньше здесь стояло "fake8", а в интерфейсе — Split1: два разных
        /// дефолта. Человек видел в списке «Разрез 1», соглашался с ним, и
        /// сервис получал именно разрез. Теперь значение одно на оба места.
        /// </summary>
        public const string DefaultTechnique = "fake8";

        /// <summary>Адрес внутри туннеля: тот же, что ждёт hev в конфиге.</summary>
        private const string TunnelAddress = "10.10.10.10";

        /// <summary>
        /// Адрес, на который приложения отправляют DNS.
        ///
        /// ПОЧЕМУ ОН НЕ РАВЕН АДРЕСУ ТУННЕЛЯ. Это была ошибка, из-за которой
        /// в VPN-режиме на телефоне умирал ВЕСЬ интернет: `AddDnsServer` и
        /// `AddAddress` получали один и тот же `10.10.10.10`, и hev (lwIP)
        /// считал пакет адресованным СЕБЕ — обрабатывал локально и в SOCKS5
        /// не отдавал. Наш перехват DNS (порт 53 в `UdpRelay`) не получал
        /// ни одной датаграммы, имена не разрешались, и снаружи это
        /// «включил VPN — интернет пропал».
        ///
        /// Замерено 05.12.2026 (Nothing A015, Android 16):
        ///   ping 8.8.8.8      → 0.115 мс (это hev отвечал сам, `icmp: reply`)
        ///   ping example.com  → `unknown host`
        ///   в журнале         → НИ ОДНОЙ строки про DNS
        ///
        /// С отдельным адресом пакет приходит на чужой для netif адрес,
        /// lwIP отдаёт его в SOCKS5 UDP, и перехват по порту 53 работает.
        /// </summary>
        private const string DnsAddress = "10.10.10.11";

        /// <summary>
        /// MTU туннеля.
        ///
        /// ВАЖНО: hev сам выставляет MTU интерфейсу через ioctl(SIOCSIFMTU),
        /// поэтому значение из конфига hev перекрывает builder.SetMtu. Если
        /// там стоит 8500, а физический канал 1500, приложения считают MTU
        /// туннеля равным 8500, шлют сегменты по 8500 байт, и они рвутся в
        /// сети: мелкие пакеты проходят, крупные (картинки, тела ответов) —
        /// нет. Снаружи это выглядит как «страница нарисовала скелет и
        /// зависла» при полностью живых соединениях.
        ///
        /// 1500 — значение мобильных сетей.
        /// </summary>
        private const int TunnelMtu = HevTunnel.Mtu;

        /// <summary>
        /// IPv6-адрес туннеля. Нужен, только чтобы завернуть IPv6 внутрь: без
        /// маршрута `::/0` весь IPv6 у приложений идёт мимо туннеля, а значит
        /// и мимо обхода. На десктопе это вылечили так же (TcpPacket для обоих
        /// семейств). Адрес локальный (fc00::/7), в интернет он не уходит.
        /// </summary>
        private const string TunnelAddress6 = "fc00::1";

        private ParcelFileDescriptor _tun;
        private Socks5Proxy _proxy;
        private readonly CiadpiEngine _engine = new CiadpiEngine();
        private Thread _thread;
        private Thread _hevLogThread;
        private volatile bool _running;

        /// <summary>
        /// Какой набор подложных сетей мы объявили системе в последний раз.
        /// null — ещё не объявляли (или объявили null), тогда первое событие
        /// применяется всегда.
        /// </summary>
        private global::Android.Net.Network[] _underlying;

        /// <summary>
        /// Слежение за физическими сетями. null — не зарегистрировано, и тогда
        /// подложную сеть мы не задаём вовсе (см. `StartUnderlyingWatch`).
        /// </summary>
        private UnderlyingNetworkCallback _underlyingWatch;

        /// <summary>Менеджер сетей — чтобы не искать сервис на каждое событие.</summary>
        private global::Android.Net.ConnectivityManager _connectivity;

        /// <summary>
        /// Защищает `_underlying` и вызов `SetUnderlyingNetworks` от гонки с
        /// остановкой: событие о смене сети приходит из потока
        /// `ConnectivityManager` и может прийти ровно в тот момент, когда мы
        /// закрываем туннель.
        /// </summary>
        private readonly object _underlyingLock = new object();

        public static bool IsRunning { get; private set; }

        /// <summary>
        /// Живой экземпляр сервиса.
        ///
        /// Зачем статическая ссылка: кнопка «Выключить» в уведомлении не может
        /// запустить сервис повторно (он уже foreground, и `PendingIntent.GetService`
        /// такой intent просто не доставляет — проверено, в logcat тишина).
        /// А приложение живёт в одном процессе, поэтому приёмник команд видит
        /// этот экземпляр и может попросить его остановиться напрямую.
        /// </summary>
        public static ZapretVpnService Current { get; private set; }

        /// <summary>Прокси, который поднят внутри сервиса — чтобы UI видел счётчики.</summary>
        public static Socks5Proxy Running { get; private set; }

        // ------------------------------------ что ФАКТИЧЕСКИ применено к туннелю

        /// <summary>
        /// Режим приложений, применённый к РАБОТАЮЩЕМУ туннелю.
        ///
        /// ПОЧЕМУ ЭТО ОТДЕЛЬНОЕ ПОЛЕ, А НЕ ЧТЕНИЕ НАСТРОЕК.
        /// Правила VpnService фиксируются в момент `Establish()` и живут до
        /// перезапуска туннеля. Смена режима в настройках работающий туннель не
        /// меняет — это проверено на телефоне:
        ///   `ip route get 1.1.1.1 uid 10250` → всё ещё физическая сеть,
        ///   `ip route get 1.1.1.1 uid 2000`  → всё ещё tun0,
        /// то есть режим остался `except`, хотя в настройках уже стоял `all`.
        /// STATE при этом читал настройки и отвечал «режим приложений=all» —
        /// отчёт врал о том, что реально происходит с трафиком.
        ///
        /// Пустая строка — туннель не поднят, применять было нечего.
        /// </summary>
        public static string AppliedAppMode { get; private set; } = "";

        /// <summary>
        /// Список, фактически применённый к туннелю.
        ///
        /// Массив создаётся заново при каждом старте и после этого не меняется,
        /// поэтому читать его из другого потока (broadcast STATE) безопасно:
        /// присваивание ссылки атомарно, а содержимое не мутируется.
        /// </summary>
        public static string[] AppliedAppList { get; private set; } = new string[0];

        /// <summary>
        /// Причина, по которой последний запуск VPN не состоялся (пустой `only`,
        /// не удалось поднять туннель и т.п.). Живёт до следующего успешного
        /// старта: STATE обязан её называть, иначе «не включается» выглядит как
        /// немая кнопка.
        /// </summary>
        public static string LastStartProblem { get; private set; } = "";

        /// <summary>Куда писать строки лога для интерфейса (ставит MainActivity).</summary>
        public static Action<string> LogSink;

        /// <summary>
        /// Сообщить интерфейсу, что состояние изменилось (ставит MainActivity).
        ///
        /// Зачем: остановка идёт асинхронно — активность отправляет intent и
        /// сразу читает состояние, а сервис ещё не успел погасить прокси.
        /// Получалось «нажал выключить, кнопка осталась включённой»: экран
        /// показывал состояние ДО остановки, и второго сообщения не приходило.
        /// Теперь сервис сам говорит, когда действительно остановился.
        /// </summary>
        public static Action StateChanged;

        private static void NotifyState()
        {
            try
            {
                Action handler = StateChanged;

                if (handler != null) handler();
            }
            catch
            {
            }
        }

        public override void OnCreate()
        {
            base.OnCreate();

            Current = this;
        }

        public override StartCommandResult OnStartCommand(Intent intent, StartCommandFlags flags, int startId)
        {
            string action = intent == null ? ActionStart : intent.Action;

            if (action == ActionStop)
            {
                StopTunnel();
                return StartCommandResult.NotSticky;
            }

            if (action == ActionTgProxyStop)
            {
                StopTgProxy();

                // Если ничего другого не работает, сервис держать незачем:
                // висящее уведомление «включено» при выключенном прокси —
                // это ложь в шторке.
                if (_proxy == null && _tun == null)
                {
                    try { StopForeground(StopForegroundFlags.Remove); } catch { }
                    StopSelf();
                }

                return StartCommandResult.NotSticky;
            }

            if (action == ActionTgProxyStart)
            {
                // Свой foreground-режим: Telegram-прокси должен жить, даже если
                // VPN и SOCKS5 не включены. Без этого система прибьёт сервис,
                // и Telegram будет видеть «соединение…» до таймаута.
                try
                {
                    StartForeground(NotificationId, BuildNotification("Telegram-прокси включён"));
                }
                catch (Exception ex)
                {
                    LogLine("StartForeground (tg): " + ex.GetType().Name + ": " + ex.Message);
                }

                try
                {
                    ISharedPreferences prefs = GetSharedPreferences("autozapret", FileCreationMode.Private);
                    StartTgProxy(prefs);
                }
                catch (Exception ex)
                {
                    LogLine("запуск Telegram-прокси: " + ex.GetType().Name + ": " + ex.Message);
                }

                return StartCommandResult.NotSticky;
            }

            if (action == ActionProxyStop)
            {
                StopProxyMode();
                return StartCommandResult.NotSticky;
            }

            if (action == ActionProxyStart)
            {
                try
                {
                    StartForeground(NotificationId, BuildNotification("Обход включён (прокси)"));
                }
                catch (Exception ex)
                {
                    LogLine("StartForeground: " + ex.GetType().Name + ": " + ex.Message);
                }

                try
                {
                    StartProxyOnly();
                }
                catch (Exception ex)
                {
                    LogLine("запуск прокси: " + ex.GetType().Name + ": " + ex.Message);
                }

                return StartCommandResult.NotSticky;
            }

            // StartForeground может бросить SecurityException (тип сервиса,
            // разрешения, политика прошивки). Раньше это убивало процесс
            // целиком и выглядело как «приложение вылетело». Теперь — в лог и
            // всё равно пытаемся поднять туннель.
            try
            {
                StartForeground(NotificationId, BuildNotification());
            }
            catch (Exception ex)
            {
                LogLine("StartForeground: " + ex.GetType().Name + ": " + ex.Message);
            }

            try
            {
                StartTunnel();
            }
            catch (Exception ex)
            {
                LogLine("запуск VPN: " + ex.GetType().Name + ": " + ex.Message);
            }

            return StartCommandResult.NotSticky;
        }

        public override void OnRevoke()
        {
            // Пользователь отозвал разрешение VPN — обязаны остановиться сами
            LogLine("VPN: разрешение отозвано системой");
            StopTunnel();
            base.OnRevoke();
        }

        public override void OnDestroy()
        {
            LogLine("VPN: сервис уничтожается");
            StopTunnel();
            Current = null;
            base.OnDestroy();
        }

        /// <summary>
        /// Остановить по запросу извне (кнопка в уведомлении, headless-команда).
        ///
        /// Отдельный метод, а не повторный `startService`: для уже запущенного
        /// foreground-сервиса такой вызов система просто игнорирует, и кнопка
        /// «Выключить» не делает ничего. Проверено на телефоне.
        /// </summary>
        public void RequestStop()
        {
            try
            {
                StopTunnel();
            }
            catch (Exception ex)
            {
                LogLine("остановка по запросу: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        // ------------------------------------------------------------- запуск

        private void StartTunnel()
        {
            if (_running) return;

            // Старый поток туннеля не умер — начинать новый НЕЛЬЗЯ.
            //
            // `hev_socks5_tunnel_main` держит статические структуры hev
            // (`hev_task_system_init`, `lwip_init`, таблицу сессий). Второй
            // вызов поверх живого — это два `lwip_init` в одном процессе:
            // неопределённое поведение вплоть до SIGSEGV. Снаружи — «программа
            // падает при переподключении».
            //
            // `_thread` обнуляется в `StopTunnel` ТОЛЬКО если поток завершился
            // (проверка `Join`), поэтому здесь он непустой ровно в этом случае.
            if (_thread != null)
            {
                LastStartProblem = "предыдущий туннель ещё не завершился — " +
                                   "подождите пару секунд и попробуйте снова";

                LogLine(LastStartProblem);

                NotifyState();

                return;
            }

            // Предыдущий режим (прокси) должен быть полностью погашен, иначе
            // два прокси и два движка борются за порты и падают.
            if (_proxy != null)
            {
                try { _proxy.Stop(); } catch { }
                _proxy = null;
            }

            try { _engine.Stop(); } catch { }

            ISharedPreferences prefs = GetSharedPreferences("autozapret", FileCreationMode.Private);

            int port = prefs.GetInt("port", 1080);

            // ---- какие приложения пускать в туннель
            //
            // Читаем и ПРОВЕРЯЕМ ДО запуска прокси, прогрева и движка: отказ
            // должен стоить ноль. Иначе «не включили» успевает поднять SOCKS5,
            // снять ClientHello и запустить ciadpi, а потом всё это гасится —
            // снаружи это выглядит как мигание обхода.
            string mode = AppSelection.LoadMode(this);

            List<string> skipped = new List<string>();
            List<string> selected = mode == AppSelection.ModeAll
                ? new List<string>()
                : AppSelection.ResolveInstalled(this, AppSelection.LoadApps(this), skipped);

            foreach (string missing in skipped)
                LogLine("приложение " + missing + " не найдено, пропущено");

            // «Только выбранные» без единого применимого приложения — это НЕ
            // «весь телефон».
            //
            // Раньше здесь стояло `mode = ModeAll`, и человек, выбравший узкий
            // туннель и ещё не успевший отметить приложения, получал
            // противоположное: весь телефон шёл через VPN. Для split tunneling
            // это худший исход — именно ради «банк не пускать через обход»
            // режим и существует. Поэтому отказываемся включать VPN и говорим
            // причину: журнал, уведомление, STATE.
            if (mode == AppSelection.ModeOnly && selected.Count == 0)
            {
                int wanted = AppSelection.LoadApps(this).Count;

                AbortStart(wanted == 0
                    ? "режим «только выбранные», но ни одно приложение не выбрано"
                    : "режим «только выбранные», но ни одно из выбранных приложений не найдено");

                return;
            }

            _proxy = new Socks5Proxy();
            _proxy.Config.Port = port;
            _proxy.Config.DelayMs = prefs.GetInt("delay", 0);
            _proxy.Config.BlockQuic = prefs.GetBoolean("block_quic", true);

            // Та же привязка, что и в режиме прокси: при двух сетях маршрут
            // выбирает система, и обход может уйти через заблокированную.
            string networkMode = prefs.GetString("network_mode", NetworkBinding.ModeAuto);

            LogLine("сеть: " + NetworkBinding.BindProcess(this, networkMode));

            // Профиль, подобранный под ЭТУ сеть, важнее ручного выбора: TTL
            // фейка зависит от числа хопов до DPI, и один и тот же на Wi-Fi и
            // в мобильной сети не работает. Если для текущей сети профиль есть
            // — берём его, иначе ручную настройку.
            ApplyTechnique(prefs, _proxy.Config);

            // Движок byedpi запускается ПОСЛЕ Establish, а не здесь.
            //
            // Порядок критичен: если запустить до поднятия VPN, сокеты движка
            // создаются при старом маршруте, а после установки туннеля их
            // соединения уходят в никуда — в логе `connect: Connection timed
            // out` на настоящий адрес, хотя тот же UID через наш прокси
            // качает мегабайты. Проверено на телефоне.

            // Лог прокси — в тот же журнал, что видит человек. Раньше Say()
            // уходил в пустоту (Log никто не выставил), и в logcat было видно
            // только «VPN включён», а что происходит с соединениями — нет.
            _proxy.Log = LogLine;

            // Вывести исходящие сокеты прокси из-под VPN.
            //
            // Без этого приложение, исключённое из туннеля, вообще не имеет
            // маршрута наружу: в таблице `main` только локальная подсеть, а
            // `default` живёт в таблице физической сети, куда ведёт fwmark.
            // Симптом: connect падает за 6 мс с SocketException, ни одного
            // пакета не уходит. protect() ставит этот fwmark.
            Socks5Proxy.ProtectFd = delegate (int fd)
            {
                try { return Protect(fd); } catch { return false; }
            };

            // Прогреть кэш настоящих ClientHello для основных доменов.
            //
            // Зачем: первый запрос к домену уходит с синтетическим фейком, а он
            // отличается от настоящего по отпечатку — и на живой сети не
            // сработал, хотя тот же TTL у byedpi работал. Снятие занимает до
            // полутора секунд, поэтому делаем это в фоне ДО того, как пойдёт
            // трафик, а не в момент первого соединения.
            HelloCapture.WarmPopular();

            string error = _proxy.Start();

            if (error != null)
            {
                AbortStart("SOCKS5 не запустился: " + error);
                return;
            }

            VpnService.Builder builder = new VpnService.Builder(this);

            builder.SetSession("AutoZapret");
            builder.AddAddress(TunnelAddress, 32);
            builder.AddRoute("0.0.0.0", 0);

            // DNS-сервер, которого НЕТ в таблице DoH-провайдеров Chromium.
            //
            // ЗАЧЕМ ИМЕННО ТАКОЙ АДРЕС. Раньше здесь стояло "1.1.1.1", и это
            // тихо ломало весь обход. В Chromium есть таблица провайдеров
            // DoH (`net/dns/public/doh_provider_entry.cc`), где 1.1.1.1
            // привязан к шаблону `https://chrome.cloudflare-dns.com/dns-query`.
            // В режиме "automatic" Chrome видит знакомый адрес системного DNS
            // и сам апгрейдится на свой DoH — то есть резолвит имена В ОБХОД
            // нашего перехвата UDP:53.
            //
            // Проверено на живом телефоне (Infinix X6831, Android 13): в
            // hev.log появлялась сессия `tcp -> [162.159.61.3]:443`, а это
            // `chrome.cloudflare-dns.com`, а не сайт. На этой сети адрес
            // заблокирован, поэтому Chrome висел на своём DoH, а в журнале
            // движка это выглядело как `connect: Connection timed out`.
            // Снаружи — "discord не открывается при работающем обходе".
            //
            // ПОЧЕМУ ОТДЕЛЬНЫЙ АДРЕС, А НЕ АДРЕС ТУННЕЛЯ. Здесь стоял
            // `TunnelAddress` (10.10.10.10) — тот же адрес, что в
            // `AddAddress`. И это убивало ВЕСЬ интернет в VPN-режиме: hev
            // (lwIP) считал пакет адресованным своему netif, обрабатывал
            // локально и в SOCKS5 не отдавал. Наш перехват по порту 53 не
            // получал ни одной датаграммы, имена не разрешались.
            //
            // Замерено 05.12.2026 (Nothing A015, Android 16):
            //   ping 8.8.8.8     → 0.115 мс (hev отвечал сам, `icmp: reply`)
            //   ping example.com → `unknown host`
            //   в журнале        → НИ ОДНОЙ строки про DNS
            //
            // Наш перехват ловит порт 53 НЕЗАВИСИМО от адреса назначения
            // (см. Socks5Proxy.UdpRelay: проверка `targetPort == 53`), поэтому
            // адрес нужен только затем, чтобы пакет ушёл в tun и не совпал
            // с адресом интерфейса.
            builder.AddDnsServer(DnsAddress);

            // Маршрут к DNS-адресу. Формально он уже покрыт `0.0.0.0/0`, но
            // объявляем явно: если однажды появится split-туннель (маршрут
            // только на список), DNS обязан остаться внутри.
            builder.AddRoute(DnsAddress, 32);

            // Страховка от повторения: DNS-адрес НЕ имеет права совпасть с
            // адресом интерфейса. При совпадении hev обрабатывает датаграмму
            // локально, наш перехват по порту 53 её не видит, и в VPN-режиме
            // умирает ВЕСЬ интернет («включил VPN — пропала сеть»).
            //
            // Проверка стоит здесь, а не в тесте, потому что цена ошибки —
            // полностью неработающий телефон, а заметить её можно только
            // на устройстве.
            if (string.Equals(DnsAddress, TunnelAddress, StringComparison.Ordinal))
            {
                AbortStart("DNS-адрес совпал с адресом туннеля — DNS работать не будет");
                return;
            }

            // MTU обязан совпадать с тем, что прописан в конфиге hev.
            //
            // Раньше здесь стояло только AddAddress, то есть VpnService брал
            // MTU по умолчанию (1500), а hev в своём конфиге ждал 8500. Такое
            // расхождение ломает крупные пакеты: картинки и тела ответов
            // приходят битыми, страница рисует скелет и не заполняется, хотя
            // соединения устанавливаются.
            //
            // 1500 — значение мобильных сетей: больше даёт фрагментацию,
            // меньше — лишнюю нарезку.
            builder.SetMtu(TunnelMtu);

            // Подложная сеть: через неё ходит трафик приложений, ИСКЛЮЧЁННЫХ
            // из VPN (в том числе нашего собственного процесса и его дочерних).
            //
            // ВАЖНО: именно ФИЗИЧЕСКАЯ сеть, а не cm.ActiveNetwork. В момент
            // Establish активной сетью может оказаться сам VPN, и тогда
            // «подложной» станет наш же туннель: исключённый трафик уходит в
            // него по кругу, и дочерний byedpi получает
            // `connect: Connection timed out` на настоящий адрес, хотя наш
            // прокси в том же UID качает мегабайты.
            //
            // ПОЧЕМУ НАБОР, А НЕ ОДНА СЕТЬ. `setUnderlyingNetworks` принимает
            // массив в порядке убывания предпочтения (так в документации).
            // Телефон держит Wi-Fi и мобильную одновременно, и назвать одну из
            // них — значит соврать про метрованность, когда трафик пойдёт по
            // другой. Набор честнее: система сама возьмёт первую живую.
            //
            // ПОЧЕМУ СЛЕЖЕНИЕ ЗАВЕДЕНО ДО Establish. Между Establish и первым
            // событием ConnectivityManager система считает VPN сетью без
            // подложки, и смена сети в этот момент потерялась бы: мы остались
            // бы с набором, которого уже нет. Снаружи это «интернета нет» при
            // живом Wi-Fi.
            bool watch = StartUnderlyingWatch();

            if (watch)
            {
                global::Android.Net.Network[] physical =
                    NetworkBinding.PhysicalNetworks(this).ToArray();

                builder.SetUnderlyingNetworks(physical);

                LogLine(physical.Length == 0
                    ? "подложной сети нет (ни Wi-Fi, ни мобильной) — сообщаю это системе"
                    : "подложная сеть: " + NetworkBinding.DescribeNetworks(this, physical));
            }
            else
            {
                // Слежение не завелось — подложную сеть НЕ задаём вовсе. null
                // означает «VPN использует сеть по умолчанию, система сама за
                // ней следит»: это хуже точного набора (метрованность и учёт
                // трафика останутся неточными), но безопаснее зафиксированного
                // набора без слежения — тот оставил бы VPN привязанным к
                // ушедшей сети.
                LogLine("ВНИМАНИЕ: слежение за сетями недоступно — подложную сеть решает система");
            }

            // BindProcessToNetwork здесь НЕ вызываем, и это важно.
            //
            // Пробовали: привязка процесса к физической сети чинит дочерний
            // движок (YouTube через прокси даёт 975 КБ под VPN), но отрезает
            // сам VPN-сервис от его же туннеля — страница в браузере перестаёт
            // загружаться вовсе (чёрный экран без ошибки). Процессу нужны ОБА
            // пути: tun для hev и физическая сеть для движка.
            //
            // Поэтому выбор сети делаем только для движка — через его
            // собственный флаг -I, а не привязкой процесса.

            // IPv6 — целиком в туннель, но только если он в этой сети есть.
            // Без маршрута `::/0` весь IPv6-трафик приложений идёт мимо
            // обхода (утечка). С маршрутом, но без живого IPv6 у оператора —
            // hev сбрасывает такие соединения, и браузер на сброс не
            // откатывается на IPv4. Проверено на телефоне: wikipedia.org
            // перестал открываться. Поэтому решаем по факту, а не «на всякий».
            string tunnel6 = HasUsableIPv6() ? TunnelAddress6 : null;

            if (tunnel6 != null)
            {
                builder.AddAddress(TunnelAddress6, 128);
                builder.AddRoute("::", 0);
            }

            // ---- какие приложения пускать в туннель
            //
            // `mode` и `selected` уже проверены в начале старта: сюда доходят
            // только реально установленные приложения, а `only` без единого
            // применимого пакета до этой точки не доживает (см. AbortStart).
            //
            // `applied` — то, что Builder ПРИНЯЛ. Он может отказать и на
            // существующем пакете (например, пакет удалили между проверкой и
            // этим вызовом), поэтому применяемым считаем ровно добавленное, а
            // не «что было в настройках».
            List<string> applied = new List<string>();

            if (mode == AppSelection.ModeOnly)
            {
                // Белый список: разрешаем ровно выбранные. Себя не добавляем —
                // иначе SOCKS-соединение к 127.0.0.1 уйдёт в собственный туннель.
                foreach (string package in selected)
                {
                    try
                    {
                        builder.AddAllowedApplication(package);
                        applied.Add(package);
                    }
                    catch (Exception ex)
                    {
                        // Не падаем (пакет мог исчезнуть — это нормально), но и
                        // не молчим: иначе приложение тихо остаётся вне туннеля,
                        // и человек ищет причину в технике обхода.
                        LogLine("приложение " + package + " не добавлено в туннель: " + ex.GetType().Name);
                    }
                }
            }
            else
            {
                // Весь телефон или чёрный список: себя исключаем всегда, чтобы
                // не поймать петлю.
                try { builder.AddDisallowedApplication(PackageName); } catch { }

                if (mode == AppSelection.ModeExcept)
                {
                    foreach (string package in selected)
                    {
                        try
                        {
                            builder.AddDisallowedApplication(package);
                            applied.Add(package);
                        }
                        catch (Exception ex)
                        {
                            LogLine("приложение " + package + " не исключено из туннеля: " + ex.GetType().Name);
                        }
                    }
                }
            }

            // Белый список, из которого не удалось добавить ни одного пакета,
            // Android трактует как «ограничений нет» — то есть пустит в туннель
            // ВЕСЬ телефон. Это ровно та подмена смысла, от которой мы ушли на
            // входе; здесь ловим её повторно, потому что между проверкой и этим
            // местом пакет мог быть удалён.
            if (mode == AppSelection.ModeOnly && applied.Count == 0)
            {
                AbortStart("ни одно выбранное приложение не удалось добавить в туннель");
                return;
            }

            if (Build.VERSION.SdkInt >= BuildVersionCodes.Q)
                builder.SetMetered(false);

            _tun = builder.Establish();

            if (_tun == null)
            {
                // Причина та же, что и у остальных отказов: система не дала
                // поднять туннель (разрешение отозвано, политика прошивки).
                AbortStart("система не разрешила VPN (проверьте разрешение в настройках)");
                return;
            }

            // Теперь, когда туннель поднят, объявляем подложную сеть ещё раз —
            // уже боевым `VpnService.setUnderlyingNetworks`, а не только
            // конфигом Builder. Между сборкой конфига и Establish прошло время,
            // и сеть за него могла смениться (Wi-Fi отвалился, телефон ушёл в
            // мобильную). force: сравнивать не с чем, применить обязательно.
            if (_underlyingWatch != null) RefreshUnderlyingNetworks(true);

            // Только теперь, когда туннель поднят и UnderlyingNetworks задан,
            // запускаем движок. До Establish его сокеты создаются при старом
            // маршруте и после установки VPN уходят в никуда: `connect:
            // Connection timed out` на настоящий адрес, хотя тот же UID через
            // наш прокси качает мегабайты.
            StartEngineIfAvailable(prefs, port);

            if (_proxy.Config.YouTubeRules && _proxy.Config.ForwardPort == 0)
            {
                AbortStart("Для профиля YouTube нужен встроенный движок. Проверьте журнал запуска.");
                return;
            }

            // Уровень логов hev задаётся настройкой: при разборе поломок нужен
            // debug, в обычной работе — warn, иначе журнал забивается.
            HevTunnel.LogLevel = prefs.GetString("hev_log", "warn");

            // hev умеет писать только в файл или в stdout/stderr. В приложении
            // stdout — это /dev/null, поэтому единственный способ увидеть его
            // решения — файл, который мы сами и читаем.
            string hevLog = System.IO.Path.Combine(FilesDir.AbsolutePath, "hev.log");

            try { if (System.IO.File.Exists(hevLog)) System.IO.File.Delete(hevLog); } catch { }

            // Адрес для mapdns обязан совпадать с тем, что ушёл в
            // `builder.AddDnsServer` ВЫШЕ. Расхождение означает «приложение
            // спрашивает DNS на одном адресе, hev слушает другой», и имена
            // перестают разрешаться вовсе. Держим одно значение в одном месте.
            HevTunnel.MapDnsAddress = DnsAddress;

            string config = HevTunnel.BuildConfig(TunnelAddress, tunnel6, port, hevLog);
            _running = true;
            IsRunning = true;
            Running = _proxy;

            // Запоминаем ПРИМЕНЁННОЕ, а не прочитанное из настроек.
            //
            // С этого момента и до остановки туннеля это единственная правда о
            // том, что происходит с трафиком: правила VpnService зафиксированы
            // в Establish(). Настройки могут поменяться в любой момент, и STATE
            // обязан отличать «записано» от «действует» — иначе он говорит
            // «весь телефон», пока трафик идёт по старому режиму (проверено на
            // телефоне: `ip route get` показывал прежний маршрут).
            AppliedAppMode = mode;
            AppliedAppList = applied.ToArray();
            LastStartProblem = "";

            _thread = new Thread(delegate () { TunnelLoop(_tun.Fd, config); })
            {
                IsBackground = true,
                Name = "hev-tunnel"
            };

            _thread.Start();

            StartHevLogReader(hevLog);

            LogLine("VPN включён: tun → SOCKS5 127.0.0.1:" + port + ", " + _proxy.Config.Describe() +
                    ", режим приложений: " + AppSelection.DescribeMode(mode) +
                    (mode == AppSelection.ModeAll
                        ? ""
                        : ", применимо " + applied.Count + " из " + selected.Count) +
                    (tunnel6 != null ? ", IPv6 внутри туннеля" : ", IPv6 нет в сети — только IPv4"));

            // Telegram-прокси нужен и в режиме VPN: он решает другую задачу
            // (блокировка по адресу шлюзов Telegram), а не перехват трафика.
            // Апстрим проводим через тот же обход — иначе он уйдёт мимо обхода.
            // Порт движка предпочтительнее: он не добавляет второй слой
            // desync поверх своего (см. StartTgProxy).
            TgProxyHost.UpdateUpstreamSocks(UpstreamForTg(port));

            StartTgProxy(prefs);

            NotifyState();
        }

        /// <summary>
        /// Отказаться запускать VPN и назвать причину ВЕЗДЕ, где её ищут:
        /// журнал, уведомление (его видно в шторке), `STATE`, интерфейс.
        ///
        /// Зачем не просто `LogLine`. Раньше «не удалось» жило только в
        /// журнале, который никто не открывает: человек видел, что обход не
        /// включился, и не знал почему. Причина обязана дойти до поверхности.
        ///
        /// Почему сначала снимаем уведомление, а потом ставим новое: при
        /// отказе сервис обязан перестать быть foreground (иначе висит
        /// «Обход включён» при выключенном обходе), но причину всё равно надо
        /// показать — поэтому уведомление одно, с честным текстом.
        /// </summary>
        private void AbortStart(string reason)
        {
            LastStartProblem = reason;

            // Применять нечего: туннеля нет, значит и «применённого режима» нет.
            AppliedAppMode = "";
            AppliedAppList = new string[0];

            LogLine("VPN не включён: " + reason);

            try
            {
                StopUnderlyingWatch();
            }
            catch (Exception ex)
            {
                LogLine("остановка слежения за сетями: " + ex.GetType().Name);
            }

            try { if (_proxy != null) _proxy.Stop(); } catch { }

            try { _tun?.Close(); } catch { }
            _tun = null;
            Socks5Proxy.ProtectFd = null;
            _proxy = null;
            Running = null;
            IsRunning = false;
            _running = false;

            try { _engine.Stop(); } catch { }

            // Уведомление «VPN не включён: <причина>» — на одну строку, потому
            // что в шторке видно только начало текста: причина идёт первой.
            try
            {
                StartForeground(NotificationId, BuildNotification("Не включён: " + reason));
            }
            catch (Exception ex)
            {
                LogLine("уведомление об отказе: " + ex.GetType().Name);
            }

            NotifyState();

            StopSelf();
        }

        private void TunnelLoop(int fd, string config)
        {
            bool died = false;
            string error = null;

            try
            {
                error = HevTunnel.Run(fd, config);

                // Туннель вышел — это НЕ нормальный конец работы.
                //
                // Раньше здесь оставалось только `LogLine`, а `_running` и
                // `IsRunning` продолжали быть `true`. Снаружи это выглядело
                // так: `STATE: vpn=on`, tun0 поднят, а сессий ноль и все
                // сайты висят. Человек видел «обход включён» и искал причину
                // в стратегии.
                died = _running;
            }
            catch (Exception ex)
            {
                died = _running;

                error = "туннель упал: " + ex.GetType().Name + ": " + ex.Message;
            }
            finally
            {
                // ССЫЛКУ НА ПОТОК ОБНУЛЯЕМ ЗДЕСЬ, А НЕ В StopTunnel.
                //
                // `_thread` — это признак «туннель ещё жив». Раньше его
                // обнулял только `StopTunnel`, и если hev умирал САМ (ошибка
                // конфига, внутренний сбой), ссылка оставалась навсегда.
                //
                // Последствие было тяжёлым: `StartTunnel` отказывался
                // начинать новый туннель («предыдущий не завершился»),
                // причём ожидание не помогало — поток давно мёртв, а ссылка
                // жива. Включить обход можно было только перезапуском
                // приложения.
                //
                // Поток завершается здесь, значит ссылка больше не нужна.
                _thread = null;
            }

            if (!died)
            {
                // Штатная остановка: Run вернулся уже после Stop().
                if (error != null) LogLine(error);
                return;
            }

            _running = false;
            IsRunning = false;

            LogLine(error != null
                ? "туннель остановлен: " + error
                : "туннель остановлен сам (внешняя остановка)");

            NotifyState();

            // АВАРИЙНАЯ УБОРКА — ОТДЕЛЬНЫМ ПОТОКОМ.
            //
            // Если hev умер сам, одного `IsRunning = false` мало: tun остаётся
            // поднятым, и ВЕСЬ трафик телефона продолжает уходить в мёртвый
            // туннель. Снаружи это «пропал интернет у всех приложений», и
            // человек ищет причину в сети, а не в программе.
            //
            // `StopTunnel` звать прямо отсюда нельзя: он делает
            // `_thread.Join(...)`, то есть ждал бы сам себя. Отдельный поток
            // этого не боится, а `_thread` уже null — Join пропустится.
            Thread cleanup = new Thread(delegate ()
            {
                try { StopTunnel(); } catch { }
            })
            {
                IsBackground = true,
                Name = "tunnel-cleanup"
            };

            cleanup.Start();
        }

        /// <summary>
        /// Читать файл лога hev и отдавать строки в журнал приложения.
        ///
        /// Зачем это нужно: снаружи VPN-режим выглядит одинаково при десятке
        /// разных причин — «соединения есть, страница пустая». hev знает
        /// больше: он пишет, что прочитал из tun, какую сессию открыл и на
        /// чём именно споткнулся. Но писать он умеет только в файл или в
        /// stdout, а stdout в Android-приложении — /dev/null. Поэтому файл,
        /// а рядом этот поток.
        ///
        /// Чтение инкрементальное: запоминаем смещение, дочитываем только
        /// добавленное. Неполную последнюю строку держим до следующего круга.
        /// </summary>
        private void StartHevLogReader(string path)
        {
            _hevLogThread = new Thread(delegate ()
            {
                byte[] buffer = new byte[8192];
                long offset = 0;
                string pending = "";

                while (_running)
                {
                    bool readSomething = false;

                    try
                    {
                        if (System.IO.File.Exists(path))
                        {
                            using (System.IO.FileStream fs = new System.IO.FileStream(
                                path, System.IO.FileMode.Open,
                                System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite))
                            {
                                // Файл пересоздали — читаем с начала, старое не мешаем.
                                if (fs.Length < offset)
                                {
                                    offset = 0;
                                    pending = "";
                                }

                                if (fs.Length > offset)
                                {
                                    fs.Seek(offset, System.IO.SeekOrigin.Begin);

                                    int n;

                                    while ((n = fs.Read(buffer, 0, buffer.Length)) > 0)
                                    {
                                        offset += n;
                                        pending += System.Text.Encoding.UTF8.GetString(buffer, 0, n);
                                        readSomething = true;

                                        int nl;

                                        while ((nl = pending.IndexOf('\n')) >= 0)
                                        {
                                            string line = pending.Substring(0, nl).TrimEnd('\r');

                                            pending = pending.Substring(nl + 1);

                                            if (line.Length == 0) continue;

                                            // debug-строки hev пишутся по одной на
                                            // каждый шаг рукопожатия — их сотни, и
                                            // в logcat они вытесняют журнал самого
                                            // приложения (а он и нужен для разбора).
                                            // Поэтому в журнал идут только warn и
                                            // error; полный поток остаётся в файле.
                                            if (line.Contains(" [D] ")) continue;

                                            LogLine("hev: " + line);
                                        }

                                        // Строка без перевода строки не должна расти
                                        // бесконечно: hev пишет короткими строками,
                                        // значит это мусор — выбрасываем.
                                        if (pending.Length > 65536) pending = "";
                                    }
                                }
                            }
                        }
                    }
                    catch
                    {
                        // Файл могут удалить/пересоздать — это не повод падать.
                    }

                    Thread.Sleep(readSomething ? 100 : 300);
                }
            })
            {
                IsBackground = true,
                Name = "hev-log"
            };

            _hevLogThread.Start();
        }

        /// <summary>
        /// Поднять внешний движок byedpi и направить в него наш прокси.
        ///
        /// Порт движка внутренний (пользователь его не видит): снаружи слушает
        /// наш SOCKS5, он же отвечает за DoH и перехват DNS.
        /// </summary>
        /// <summary>
        /// Режим «только SOCKS5»: без tun, но в foreground-сервисе.
        ///
        /// Без сервиса система считает приложение фоновым и режет трафик
        /// (см. комментарий у ActionProxyStart), поэтому прокси обязан жить
        /// здесь, а не в активности.
        /// </summary>
        private void StartProxyOnly()
        {
            if (_proxy != null) return;

            // Гасим туннель и движок от предыдущего режима.
            try { if (_tun != null) { HevTunnel.Stop(); _tun.Close(); _tun = null; } } catch { }
            try { _engine.Stop(); } catch { }

            // Ждём завершения потока туннеля и только потом обнуляем ссылку.
            //
            // Без этого переключение «VPN → только прокси» оставляло `_thread`
            // непустым, и следующее включение VPN отклонялось «предыдущий
            // туннель ещё не завершился». Ожидание не помогало: поток уже
            // мёртв, а ссылка жива. Снаружи — «после переключения режимов VPN
            // больше не включается».
            try
            {
                if (_thread != null && _thread.Join(1500)) _thread = null;
            }
            catch { }

            _running = false;
            IsRunning = false;

            ISharedPreferences prefs = GetSharedPreferences("autozapret", FileCreationMode.Private);

            int port = prefs.GetInt("port", 1080);

            _proxy = new Socks5Proxy();
            _proxy.Config.Port = port;
            _proxy.Config.DelayMs = prefs.GetInt("delay", 0);
            _proxy.Config.BlockQuic = prefs.GetBoolean("block_quic", true);
            _proxy.Config.BindAddress = "";

            // Раньше здесь был свой разбор: только `technique`, без профилей
            // zapret. Из-за этого режим «только прокси» молча поднимал
            // `split1` там, где человек выбрал, например, ALT12: строка
            // `zapret_preset` игнорировалась, и замер показывал чужую технику.
            // `ApplyTechnique` содержит правильный порядок (профиль → авто →
            // ручная) и пишет в журнал, что именно применил.
            ApplyTechnique(prefs, _proxy.Config);

            _proxy.Log = LogLine;

            // В режиме «только SOCKS5» VPN нет, и protect() вызывать не на что:
            // сокеты и так идут через обычный маршрут. Явно снимаем делегат,
            // чтобы он не остался от предыдущего VPN-запуска.
            Socks5Proxy.ProtectFd = null;

            HelloCapture.WarmPopular();

            // Внешний движок: раньше он не работал из приложения, потому что
            // без foreground-сервиса система резала фоновый трафик
            // (effective=APP_BACKGROUND). Теперь сервис есть, и проверка
            // покажет, снялось ли ограничение.
            StartEngineIfAvailable(prefs, port);

            if (_proxy.Config.YouTubeRules && _proxy.Config.ForwardPort == 0)
            {
                AbortStart("Для профиля YouTube нужен встроенный движок. Проверьте журнал запуска.");
                return;
            }

            string error = _proxy.Start();

            if (error != null)
            {
                LogLine("SOCKS5 не запустился: " + error);
                _proxy = null;
                StopProxyMode();
                return;
            }

            Running = _proxy;
            LastStartProblem = "";
            // Running сообщает о локальном слушателе, IsRunning — о VPN.
            IsRunning = false;

            LogLine("прокси включён: " + _proxy.Config.Describe() + " на 127.0.0.1:" + _proxy.ActualPort);

            // Telegram-прокси, если уже запущен, должен начать ходить через
            // этот обход — иначе он останется с «напрямую» и не заработает
            // там, где Cloudflare блокируется.
            TgProxyHost.UpdateUpstreamSocks(UpstreamForTg(_proxy.ActualPort));

            // Telegram-прокси — отдельный слушатель, не связанный с SOCKS5:
            // он нужен, когда Telegram блокируют по адресу, и работает поверх
            // своего релея или публичного пула CfProxy.
            StartTgProxy(prefs);

            NotifyState();
        }

        /// <summary>
        /// Поднять Telegram MTProto-прокси, если человек его включил.
        ///
        /// Ошибку НЕ считаем поводом гасить обход: это независимая функция, и
        /// «Telegram-прокси не поднялся» не должно выключать SOCKS5/VPN,
        /// которым человек пользуется прямо сейчас.
        /// </summary>
        private void StartTgProxy(ISharedPreferences prefs)
        {
            if (!prefs.GetBoolean("tg_proxy_enabled", false)) return;

            if (TgProxyHost.IsRunning)
            {
                LogLine("Telegram-прокси уже запущен на 127.0.0.1:" + TgProxyHost.Port);
                return;
            }

            int port = prefs.GetInt("tg_proxy_port", TgProxyHost.DefaultPort);
            string relay = prefs.GetString("tg_proxy_relay", "") ?? "";
            bool cfProxy = prefs.GetBoolean("tg_proxy_cf", true);

            // Апстрим через локальный SOCKS5 обхода.
            //
            // На Android обход — это прокси внутри VPN-сервиса, а не
            // системный перехват. Без этого наши соединения уходят мимо
            // обхода: проверено на телефоне — TCP:443 до Cloudflare не
            // проходит, а на ПК с winws2 проходит. То есть без обхода пул
            // CfProxy недоступен, и прокси «не работает» именно из-за этого.
            //
            // Порт движка (byedpi) предпочтительнее нашего SOCKS5: он делает
            // ровно то же, но БЕЗ второго слоя desync. Два разреза подряд на
            // одном соединении дают заметно больше отказов — проверено:
            // через наш SOCKS5 пул отвечает редко, через движок напрямую —
            // чаще. Наш SOCKS5 остаётся запасным, когда движка нет.
            string upstream = "";

            if (_engine != null && _engine.IsRunning && _engine.Port > 0)
                upstream = "127.0.0.1:" + _engine.Port;
            else if (_proxy != null && _proxy.IsRunning)
                upstream = "127.0.0.1:" + _proxy.ActualPort;

            string error = TgProxyHost.Start(this, port, relay.Trim(), cfProxy, upstream);

            if (error != null)
            {
                LogLine("Telegram-прокси не запустился: " + error);
                NotifyState();
                return;
            }

            LogLine("Telegram-прокси включён на 127.0.0.1:" + TgProxyHost.Port +
                    (upstream.Length > 0 ? ", апстрим через обход " + upstream : ", апстрим напрямую"));

            NotifyState();
        }

        /// <summary>
        /// Куда Telegram-прокси ходить наружу: движок, если он есть, иначе наш SOCKS5.
        ///
        /// Один слой desync вместо двух. Проверено на телефоне: через наш SOCKS5
        /// (разрез) пул CfProxy отвечает редко, через движок напрямую — заметно
        /// чаще. Оба варианта рабочие, но лишний слой только портит поток.
        /// </summary>
        private string UpstreamForTg(int socksPort)
        {
            if (_engine != null && _engine.IsRunning && _engine.Port > 0)
                return "127.0.0.1:" + _engine.Port;

            return socksPort > 0 ? "127.0.0.1:" + socksPort : "";
        }

        /// <summary>
        /// Погасить Telegram-прокси. Безопасно при выключенном.
        /// </summary>
        private void StopTgProxy()
        {
            if (!TgProxyHost.IsRunning) return;

            try { TgProxyHost.Stop(); } catch { }

            LogLine("Telegram-прокси выключен");
            NotifyState();
        }

        private void StopProxyMode()
        {
            // Запоздалый PROXY_STOP не должен закрывать SOCKS5 работающего VPN.
            if (_tun != null || _running) { NotifyState(); return; }

            // Обхода больше нет — Telegram-прокси не должен ходить в мёртвый
            // SOCKS5, иначе каждое соединение будет ждать таймаут.
            TgProxyHost.UpdateUpstreamSocks("");

            try { if (_proxy != null) _proxy.Stop(); } catch { }
            _proxy = null;

            StopTgProxy();

            // Движок обязан умереть. `Destroy()` — это SIGTERM, и на телефоне
            // ciadpi его иногда не получает: процесс оставался жив, держал
            // порт и продолжал перехватывать трафик, а кнопка показывала
            // «выключено». Теперь Stop() добивает SIGKILL-ом, а KillStale()
            // подбирает остатки от прошлых запусков, у которых уже нет
            // дескриптора.
            try { _engine.Stop(); } catch { }

            int stale = CiadpiEngine.KillStale();

            if (stale > 0) LogLine("добито остатков движка: " + stale);

            Running = null;
            IsRunning = false;

            try { StopForeground(StopForegroundFlags.Remove); } catch { }

            LogLine("прокси выключен");
            NotifyState();
            StopSelf();
        }

        /// <summary>
        /// Выбрать технику и перенести её в конфигурацию прокси.
        ///
        /// ПОРЯДОК ВАЖЕН И ОДИН НА ВСЁ ПРИЛОЖЕНИЕ:
        ///   1. профиль zapret, если человек его выбрал;
        ///   2. автоподбор под текущую сеть (если включён режим «авто»);
        ///   3. ручная техника.
        ///
        /// Почему это отдельный метод. Раньше порядок был скопирован в двух
        /// местах (VPN и «только прокси»), и в обоих профиль zapret вообще не
        /// учитывался: человек выбирал `general (EXP)`, а сервис брал
        /// `technique` из настроек, где стояло «Без обхода» — и обход не
        /// включался вовсе. Снаружи это «выбрал профиль, ничего не произошло».
        /// </summary>
        private void ApplyTechnique(ISharedPreferences prefs, DesyncConfig config)
        {
            string technique = prefs.GetString("technique", DefaultTechnique);

            // Явный выбор профиля ВАЖНЕЕ автоподбора.
            //
            // Раньше порядок был «авто → профиль → техника», и при наличии
            // подобранного профиля сети выбор `general (EXP)` молча
            // игнорировался: человек выбирал набор, а работал старый
            // автоподбор. Снаружи — «выбор не действует».
            string presetId = prefs.GetString("zapret_preset", "");

            if (!string.IsNullOrEmpty(presetId))
            {
                ZapretPreset preset = ZapretPresets.ById(this, presetId);

                if (preset != null && preset.Works)
                {
                    preset.ApplyTo(config);
                    LogLine("техника: профиль zapret «" + preset.Describe() + "»");
                    return;
                }

                if (preset != null)
                    LogLine("профиль «" + preset.Name + "» не переносится: " + preset.Unsupported);
            }

            if (technique == "auto")
            {
                TuneProfile tuned = NetworkTuner.ForCurrent(this);

                if (tuned != null)
                {
                    tuned.ApplyTo(config);
                    LogLine("техника: авто, профиль сети — " + tuned.Describe());
                    return;
                }
            }

            DesyncPreset chosen = DesyncPreset.ById(technique);

            chosen.ApplyTo(config);
            LogLine("техника: " + chosen.Name);
        }

        /// <summary>
        /// Флаги byedpi из РАЗОБРАННОЙ конфигурации, а не из имени техники.
        ///
        /// Зачем: профиль zapret задаёт `Fake`/`Positions` напрямую, и если
        /// строить флаги по имени техники (`off` → пусто), движок получит
        /// «без обхода», хотя в настройках выбран рабочий профиль. Ровно это и
        /// было: `general (EXP)` + «Без обхода» → byedpi запускался без единого
        /// флага и просто пересылал трафик.
        /// </summary>
        internal static string EngineArgsFor(DesyncConfig config)
        {
            if (config == null || !config.Enabled) return "";

            // Для видео позиция отсчитывается от конца SNI: длина префикса
            // rr… меняется у каждого CDN. Для API — внутри метки youtubei.
            // Последняя пустая группа оставляет остальной трафик без изменений.
            if (config.YouTubeRules)
                return "-H :googlevideo.com -d -6+se -An " +
                       "-H :youtube.com -H :youtubei.googleapis.com -H :youtube.googleapis.com " +
                       "-H :youtu.be -H :youtube-nocookie.com -d 5+s -An";

            StringBuilder args = new StringBuilder();

            if (config.Fake)
            {
                args.Append("--fake -1 --ttl ");
                args.Append(config.FakeTtl > 0 ? config.FakeTtl : 8);
            }

            if (config.Disorder) args.Append(" --disorder 1");
            if (config.Oob) args.Append(" --oob 1");

            // UDP-фейк.
            //
            // Без него UDP через движок бесполезен: `main.c:124` объявляет
            // `-a, --udp-fake <count>`, по умолчанию 0, и `desync.c:713`
            // проверяет именно `udp_fake_count != 0`. То есть движок просто
            // перешлёт датаграмму, ничего не подставив.
            //
            // ЧЕГО МЫ СОЗНАТЕЛЬНО НЕ ДЕЛАЕМ
            //   `-K u` (proto=udp). В `main.c:770` все опции до `--auto`
            //   попадают в ОДНУ группу, а `check_proto_tcp`
            //   (`extend.c:259-273`) при `proto = IS_UDP` не находит ни
            //   IS_HTTP, ни IS_HTTPS и возвращает 0 — то есть группа
            //   перестаёт подходить к TCP. Одна буква в аргументах молча
            //   выключила бы весь TCP-обход, а снаружи это «фейк перестал
            //   работать». Поэтому группа остаётся общей (proto = 0), а
            //   `--udp-fake` действует только на UDP-путь.
            //
            //   `-V` (фильтр портов) по той же причине: он режет и TCP.
            //
            //   `-l/--fake-data`: `desync.c:715` берёт ОДИН и тот же
            //   `dp->fake_data` и для UDP, и для TCP (`desync.c:114`).
            //   Подставив QUIC-файл, мы заменили бы им TLS ClientHello —
            //   то есть сломали бы то, что сейчас работает. Раздельный фейк
            //   требует правки `desync.c`, а не флага.
            if (config.UdpThroughEngine && config.UdpFakeCount > 0)
                args.Append(" --udp-fake ").Append(config.UdpFakeCount);

            // Разрез. byedpi принимает несколько `--split`, поэтому позиции
            // передаём по одной: `--split 1 --split 5+s`.
            string hint = config.PositionHint ?? "";

            if (hint.Length > 0)
            {
                string mapped = ByedpiPosition(hint);

                if (mapped.Length > 0) args.Append(" --split ").Append(mapped);
                else if (config.Positions != null && config.Positions.Length > 0)
                    foreach (int p in config.Positions) args.Append(" --split ").Append(p);
                else args.Append(" --split 1");
            }
            else if (config.Positions != null)
            {
                foreach (int p in config.Positions) args.Append(" --split ").Append(p);
            }

            return args.ToString().Trim();
        }

        /// <summary>
        /// Динамическая позиция winws в терминах byedpi.
        ///
        /// `+s` у byedpi — позиция относительно SNI, `+m` — середина имени.
        /// Точного соответствия `midsld` у него нет, поэтому это ближайшее:
        /// лучше резать по середине домена, чем не резать вовсе.
        /// </summary>
        private static string ByedpiPosition(string hint)
        {
            string h = hint.ToLowerInvariant();

            if (h.StartsWith("sniext")) return "1+s";
            if (h.StartsWith("midsld")) return "1+m";

            return "";
        }

        private void StartEngineIfAvailable(ISharedPreferences prefs, int userPort)
        {
            try
            {
                // Движок не должен занять пользовательский порт.
                int enginePort = userPort == 1081 ? 1082 : 1081;

                string args = EngineArgsFor(_proxy.Config);

                // byedpi ВСЕГДА запускается с 0.0.0.0, без привязки к адресу
                // конкретной сети.
                //
                // Проверено на телефоне: с `-I 192.168.1.155` (адрес Wi-Fi)
                // движок стартует и не соединяется вообще — проверка движка
                // падает, и приложение откатывается на свой. С `-I 0.0.0.0`
                // тот же бинарь с теми же флагами работает.
                //
                // Причина та же, что у привязки сокета к локальному IP: пакет
                // с source-адресом одной сети попадает в таблицу маршрутов
                // другой и отбрасывается. Выбор сети поэтому делаем только
                // через BindProcessToNetwork для своего процесса, а движку
                // оставляем свободу.
                args = (args + " -I 0.0.0.0").Trim();

                if (!ShouldUseEngine(prefs, _proxy.Config)) return;

                string error = _engine.Start(this, enginePort, args, LogLine);

                if (error != null)
                {
                    LogLine("движок недоступен, работаю своим: " + error);
                    _proxy.Config.ForwardPort = 0;
                    return;
                }

                // OnStartCommand выполняется в главном потоке. Готовность
                // локального процесса не должна зависеть от запроса к 1.1.1.1.
                if (!_engine.IsRunning || !NetworkTuner.WaitListening(enginePort, CancellationToken.None) ||
                    !_engine.IsRunning)
                {
                    LogLine("движок не начал слушать локальный порт " + enginePort);
                    _engine.Stop();
                    return;
                }

                _proxy.Config.ForwardPort = enginePort;
                LogLine("обход через byedpi на 127.0.0.1:" + enginePort);
            }
            catch (Exception ex)
            {
                LogLine("движок: " + ex.GetType().Name + " — работаю своим");
                _proxy.Config.ForwardPort = 0;
            }
        }

        /// <summary>
        /// Нужен ли внешний движок для этой конфигурации.
        ///
        /// Режим auto (по умолчанию) выбирает по технике: `fake` наш движок
        /// выполнить не может — send() копирует байты в очередь ядра, и после
        /// отправки фейка их уже не переписать, а byedpi восстанавливает буфер
        /// и ретрансмиссия уносит настоящие байты. Поэтому для fake включаем
        /// byedpi, для split/disorder остаёмся на своём.
        ///
        /// Без этого правила выбор «Фейк + TTL 8» тихо не работал: движок был
        /// свой, fake в нём ломал TLS, и снаружи это выглядело как «обход
        /// перестал работать».
        /// </summary>
        internal static bool ShouldUseEngine(ISharedPreferences prefs, DesyncConfig config)
        {
            if (config != null && config.YouTubeRules) return true;
            string mode = prefs.GetString("engine_mode", "auto");

            if (mode == "own") return false;
            if (mode == "byedpi") return true;

            // auto
            return config != null && config.Fake;
        }


        /// <summary>
        /// Чем на самом деле идёт обход — для отчёта.
        ///
        /// Порядок тот же, что в `ApplyTechnique`: автоподбор под сеть, затем
        /// профиль zapret, затем ручная техника. Раньше отчёт смотрел ТОЛЬКО
        /// `technique` из настроек, и при выбранном профиле `general (EXP)`
        /// печатал «Без обхода» — то есть отчёт врал о том, чем идёт обход.
        /// Это тот же класс ошибки, что три разных дефолта техники: человек
        /// читает «Без обхода» и ищет поломку там, где всё работает.
        /// </summary>
        public static string DescribeTechnique(Context context, ISharedPreferences prefs)
        {
            string technique = prefs.GetString("technique", DefaultTechnique);

            // Порядок тот же, что в ApplyTechnique: явный профиль важнее
            // автоподбора. Иначе отчёт называет не то, чем идёт обход.
            string presetId = prefs.GetString("zapret_preset", "");

            if (!string.IsNullOrEmpty(presetId))
            {
                ZapretPreset preset = ZapretPresets.ById(context ?? Current, presetId);

                if (preset != null)
                {
                    return preset.Works
                        ? "профиль " + preset.Describe()
                        : "профиль " + preset.Name + " (не переносится: " + preset.Unsupported + ")";
                }
            }

            if (technique == "auto")
                return "авто (профиль сети)";

            return DesyncPreset.ById(technique).Name;
        }

        /// <summary>
        /// Остановить ВСЁ, что держит сервис: туннель, SOCKS5, движок.
        /// Идемпотентно, безопасно при частично поднятом.
        ///
        /// ПОЧЕМУ БЕЗ РАННЕГО ВЫХОДА.
        ///   Здесь стояла проверка `_running` и `_tun` с возвратом, а `_running`
        ///   поднимается ТОЛЬКО в `StartTunnel`. В режиме «только прокси»
        ///   (`StartProxyOnly`) он остаётся false, туннеля нет — и `StopTunnel`
        ///   возвращался на первой строке, не погасив ни SOCKS5, ни движок, ни
        ///   сервис. Снаружи это ровно то, на что жалуются: «кнопка выключить
        ///   не выключает обход», трафик продолжает идти, а в шторке висит
        ///   «включено».
        ///
        ///   Ранний выход защищал от повторной остановки, но повторная остановка
        ///   и так безопасна: каждое действие проверяет своё состояние.
        /// </summary>
        private void StopTunnel()
        {
            _running = false;
            IsRunning = false;
            Running = null;

            // Туннеля больше нет — «применённого режима» тоже. Оставлять здесь
            // прежнее значение нельзя: STATE после выключения печатал бы режим,
            // которого уже ни к чему не применено.
            AppliedAppMode = "";
            AppliedAppList = new string[0];

            // Слежение снимаем ПЕРВЫМ. Его событие о смене сети приходит из
            // чужого потока и иначе попытается объявить подложку VPN, которого
            // уже нет. И регистрация, не снятая здесь, держит сервис живым
            // после закрытия — та же грабля, что с NetworkChange на десктопе.
            StopUnderlyingWatch();

            HevTunnel.Stop();

            // Снимаем protect вместе с туннелем: после Stop() VPN больше нет, а
            // делегат остался бы ссылаться на мёртвый сервис.
            Socks5Proxy.ProtectFd = null;

            // Уведомление снимаем ПЕРВЫМ делом, а не в конце.
            //
            // Замерено на телефоне: туннель падал за 0.5 с, `tun0` исчезал,
            // VPN-ключ в статусбаре гас — а уведомление «Обход включён» с
            // кнопкой висело ещё ~16 секунд. Человек нажимал «Выключить»,
            // видел, что ничего не изменилось, и нажимал снова.
            //
            // Причина — порядок: `StopForeground` стоял после остановки
            // движка и потоков, а там `Join(1500)` + `proxy.Stop()` (ещё
            // 1500) + остановка `ciadpi`. Всё это время уведомление врало.
            //
            // Если Telegram-прокси остаётся жить, ниже выставляется НОВОЕ
            // уведомление с честным текстом — поэтому снимать заранее
            // безопасно.
            try { StopForeground(StopForegroundFlags.Remove); } catch { }

            // Результат Join ПРОВЕРЯЕМ, а не игнорируем.
            //
            // `hev_socks5_tunnel_main` — блокирующий вызов, который держит
            // статические структуры hev: `hev_task_system_init`, `lwip_init`,
            // таблицу сессий. Если поток не умер за 1,5 с, а мы пойдём
            // запускать новый туннель, второй `main_from_str` войдёт поверх
            // живого: два `lwip_init` на один процесс. Это не «подвисание»,
            // а неопределённое поведение вплоть до SIGSEGV — и снаружи оно
            // выглядит как «приложение вылетает при переподключении».
            //
            // Поэтому запоминаем факт и не начинаем новый туннель, пока
            // старый не умер.
            bool hevThreadStopped = true;

            try
            {
                if (_thread != null) hevThreadStopped = _thread.Join(1500);
            }
            catch { }

            if (!hevThreadStopped)
            {
                // Не врём «остановлено»: туннель ещё живёт, и следующий запуск
                // был бы вторым `main` поверх первого.
                LogLine("ВНИМАНИЕ: поток туннеля не завершился за 1,5 с — " +
                        "следующий запуск отложен, чтобы не войти в hev дважды");
            }

            try { if (_hevLogThread != null) _hevLogThread.Join(500); } catch { }
            try { if (_tun != null) _tun.Close(); } catch { }
            _tun = null;

            // Новый туннель поднимаем только когда старый действительно вышел.
            // `_thread` не обнуляем при неудаче: по нему видно, что запуск
            // запрещён, и `StartTunnel` откажется с внятной причиной.
            if (hevThreadStopped) _thread = null;

            try { if (_proxy != null) _proxy.Stop(); } catch { }
            _proxy = null;

            TgProxyHost.UpdateUpstreamSocks("");

            // Telegram-прокси НЕ гасим.
            //
            // Раньше здесь стоял безусловный `StopTgProxy()`, и это прямо
            // противоречило комментарию к `ActionTgProxyStart`: «выключить
            // обход не должно гасить Telegram-прокси у того, кто им
            // пользуется». Проверено на телефоне: `VPN.OFF` убил прокси,
            // который был включён отдельно, — человек выключил обход и потерял
            // связь в Telegram, не понимая, почему.
            //
            // Прокси живёт в том же сервисе, поэтому `StopSelf()` ниже всё
            // равно его завершит — но завершит ПОСЛЕ того, как туннель погашен,
            // и только если он не нужен сам по себе. Если нужен — сервис
            // остаётся жить ради него (см. `ShouldKeepAlive`).
            bool keepForProxy = TgProxyHost.IsRunning;

            try { _engine.Stop(); } catch { }

            int stale = CiadpiEngine.KillStale();

            if (stale > 0) LogLine("добито остатков движка: " + stale);

            if (keepForProxy)
            {
                // Туннель погашен, но прокси живёт. Уведомление обязано
                // сказать правду: иначе в шторке висит «обход включён» при
                // выключенном обходе — ровно та ложь, из-за которой человек
                // ищет причину в стратегии.
                try { StartForeground(NotificationId, BuildNotification("Telegram-прокси включён")); } catch { }

                LogLine("Telegram-прокси оставлен включённым");
                LogLine("VPN выключен");
                NotifyState();
                return;
            }

            LogLine("VPN выключен");
            NotifyState();
            StopSelf();
        }

        // ------------------------------------------- подложная сеть VPN

        /// <summary>
        /// Начать следить за физическими сетями. Возвращает true, если слежение
        /// работает — то есть подложную сеть поддерживаем мы, а не система.
        ///
        /// ПОЧЕМУ НЕ `RegisterDefaultNetworkCallback`. Он сообщает о сети,
        /// которой пользуются приложения, а после Establish это НАШ ЖЕ туннель:
        /// подложной сетью стал бы сам VPN, и метрованность с учётом трафика
        /// снова остались бы ни при чём. Поэтому обычный запрос с обязательной
        /// возможностью Internet и с NotVpn — VPN в выборку не попадает.
        ///
        /// ПОЧЕМУ РЕГИСТРАЦИЯ МОЖЕТ НЕ УДАСТЬСЯ. С Android 9 на приложение
        /// действует потолок обратных вызовов (TooManyRequestsException), а на
        /// урезанных прошивках ConnectivityManager бывает неполным. Тогда
        /// возвращаем false, и вызывающий не задаёт подложную сеть вовсе:
        /// `null` означает «сеть по умолчанию, система следит сама», а
        /// зафиксированный набор без слежения оставил бы VPN привязанным к
        /// ушедшей сети.
        /// </summary>
        private bool StartUnderlyingWatch()
        {
            // Повторный старт (двойной StartTunnel) не должен заводить второй
            // обратный вызов: старый никто не снимет, и он останется висеть
            // после остановки сервиса.
            if (_underlyingWatch != null) return true;

            try
            {
                _connectivity = GetSystemService(ConnectivityService) as global::Android.Net.ConnectivityManager;

                if (_connectivity == null) return false;

                global::Android.Net.NetworkRequest request =
                    new global::Android.Net.NetworkRequest.Builder()
                        .AddCapability(global::Android.Net.NetCapability.Internet)
                        .AddCapability(global::Android.Net.NetCapability.NotVpn)
                        .Build();

                UnderlyingNetworkCallback watch =
                    new UnderlyingNetworkCallback(delegate { RefreshUnderlyingNetworks(false); });

                _connectivity.RegisterNetworkCallback(request, watch);

                _underlyingWatch = watch;

                return true;
            }
            catch (Exception ex)
            {
                _underlyingWatch = null;
                LogLine("слежение за сетями: " + ex.GetType().Name + ": " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// Снять слежение. Идемпотентно: остановка вызывается и из `OnDestroy`,
        /// и по кнопке, и из `OnRevoke`.
        /// </summary>
        private void StopUnderlyingWatch()
        {
            lock (_underlyingLock)
            {
                UnderlyingNetworkCallback watch = _underlyingWatch;

                _underlyingWatch = null;
                _underlying = null;

                if (watch == null) return;

                try
                {
                    if (_connectivity != null) _connectivity.UnregisterNetworkCallback(watch);
                }
                catch
                {
                }

                try { watch.Dispose(); } catch { }
            }
        }

        /// <summary>
        /// Пересчитать набор подложных сетей и, если он изменился, сообщить
        /// системе.
        ///
        /// Вызывается из двух мест: сразу после Establish (force — сравнивать
        /// не с чем) и из обратного вызова ConnectivityManager при появлении и
        /// потере сети. Больше ниоткуда: каждый вызов `SetUnderlyingNetworks`
        /// пересчитывает маршруты для всех приложений.
        ///
        /// Если подложных сетей не осталось, отправляем ПУСТОЙ массив, а не
        /// null: по документации пустой массив — «подложной сети нет, трафик не
        /// отправляется и не принимается», и это правда (сети нет). null же
        /// означает «VPN использует сеть по умолчанию», а по умолчанию сейчас
        /// наш собственный туннель — система получила бы ссылку на саму себя.
        /// </summary>
        private void RefreshUnderlyingNetworks(bool force)
        {
            string report = null;

            lock (_underlyingLock)
            {
                // Слежение уже снято — событие пришло во время остановки.
                if (_underlyingWatch == null) return;

                // Туннеля нет (ещё не поднят или уже закрыт): объявлять нечего.
                if (_tun == null) return;

                global::Android.Net.Network[] next = NetworkBinding.PhysicalNetworks(this).ToArray();

                if (!force && !NetworkBinding.ShouldUpdateUnderlying(_underlying, next)) return;

                try
                {
                    // false — VPN уже не установлен. Это не ошибка, а гонка с
                    // остановкой: молча выходим, ничего не запоминая, чтобы
                    // следующее событие попробовало снова.
                    if (!SetUnderlyingNetworks(next)) return;
                }
                catch (Exception ex)
                {
                    report = "подложная сеть: " + ex.GetType().Name + ": " + ex.Message;
                }

                if (report == null)
                {
                    string before = NetworkBinding.DescribeNetworks(this, _underlying);

                    _underlying = next;
                    Engine.Doh.Clear();

                    report = "подложная сеть: " + before + " → " +
                             NetworkBinding.DescribeNetworks(this, next);
                }
            }

            // Журнал — уже без блокировки: он пишет в файл, а держать на этом
            // замок, который ждёт остановка сервиса, незачем.
            if (report != null) LogLine(report);
        }

        /// <summary>
        /// Обратный вызов ConnectivityManager: физическая сеть появилась или
        /// пропала.
        ///
        /// `OnCapabilitiesChanged` намеренно НЕ переопределён. Набор сетей от
        /// него не меняется (метрованность и скорость система берёт из самой
        /// сети, а не из нашего списка), а событий этого типа приходит по
        /// несколько в секунду на каждую сеть — на них мы бы только зря
        /// считали GetAllNetworks.
        /// </summary>
        private sealed class UnderlyingNetworkCallback : global::Android.Net.ConnectivityManager.NetworkCallback
        {
            private readonly Action _changed;

            public UnderlyingNetworkCallback(Action changed)
            {
                _changed = changed;
            }

            public override void OnAvailable(global::Android.Net.Network network)
            {
                RaiseChanged();
            }

            public override void OnLost(global::Android.Net.Network network)
            {
                RaiseChanged();
            }

            public override void OnUnavailable()
            {
                RaiseChanged();
            }

            /// <summary>
            /// Не `Notify`: у `Java.Lang.Object` есть свой `Notify()` (монитор
            /// java.lang.Object), и метод с тем же именем его скрывал.
            /// </summary>
            private void RaiseChanged()
            {
                try
                {
                    Action handler = _changed;

                    if (handler != null) handler();
                }
                catch
                {
                    // Исключение из чужого потока (binder) уронило бы процесс
                    // целиком, а повод может быть пустяковый — гонка с
                    // остановкой. Решение принимает RefreshUnderlyingNetworks.
                }
            }
        }

        /// <summary>
        /// Есть ли в сети настоящий IPv6. Спрашиваем именно активную сеть
        /// (ту, через которую телефон сейчас ходит в интернет), а не «любой
        /// интерфейс с адресом»: на телефоне одновременно живут Wi-Fi без
        /// IPv6 и мобильная сеть с ним, и по интерфейсам ответ был «да» —
        /// после чего сайты переставали открываться.
        ///
        /// Локальный `fe80::` и ULA `fc00::/7` не в счёт: с ними в интернет
        /// не выйти, а маршрут `::/0` в туннель уже навредит.
        /// </summary>
        private bool HasUsableIPv6()
        {
            try
            {
                global::Android.Net.ConnectivityManager manager =
                    GetSystemService(ConnectivityService) as global::Android.Net.ConnectivityManager;

                if (manager == null) return false;

                global::Android.Net.Network network = manager.ActiveNetwork;

                if (network == null) return false;

                global::Android.Net.LinkProperties properties = manager.GetLinkProperties(network);

                if (properties == null) return false;

                foreach (global::Android.Net.LinkAddress link in properties.LinkAddresses)
                {
                    Java.Net.InetAddress address = link == null ? null : link.Address;

                    if (address == null) continue;

                    byte[] raw = address.GetAddress();

                    if (raw == null || raw.Length != 16) continue;   // 16 байт = IPv6

                    // fe80::/10 — только локальный сегмент
                    if (raw[0] == 0xFE && (raw[1] & 0xC0) == 0x80) continue;

                    // fc00::/7 — уникальные локальные адреса, тоже не выход
                    if ((raw[0] & 0xFE) == 0xFC) continue;

                    return true;
                }
            }
            catch
            {
                // не смогли узнать — считаем, что IPv6 нет: молча не ломаем
            }

            return false;
        }

        // ------------------------------------------------------------ уведомление

        private Notification BuildNotification()
        {
            return BuildNotification("Обход включён");
        }

        private Notification BuildNotification(string text)
        {
            if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
            {
                NotificationManager manager = GetSystemService(NotificationService) as NotificationManager;
                NotificationChannel channel = new NotificationChannel(ChannelId, "AutoZapret VPN",
                    NotificationImportance.Low);

                if (manager != null) manager.CreateNotificationChannel(channel);
            }

            Intent open = new Intent(this, typeof(MainActivity));
            PendingIntent pending = PendingIntent.GetActivity(this, 0, open,
                Build.VERSION.SdkInt >= BuildVersionCodes.M ? PendingIntentFlags.Immutable : 0);

            // Кнопка «Выключить» прямо в уведомлении. Зачем: заходить в
            // приложение ради одного нажатия — лишние три шага, а выключают
            // обход чаще, чем включают (сайт не открылся, банк ругается).
            //
            // Через broadcast, а не PendingIntent.GetService: для уже
            // запущенного foreground-сервиса система такой intent не
            // доставляет, и кнопка молча не работает. Приёмник живёт в этом же
            // процессе и дёргает RequestStop напрямую.
            Intent stop = new Intent(ActionStopBroadcast);
            stop.SetPackage(PackageName);

            PendingIntent stopPending = PendingIntent.GetBroadcast(this, 1, stop,
                Build.VERSION.SdkInt >= BuildVersionCodes.M ? PendingIntentFlags.Immutable : 0);

            Notification.Action stopAction = new Notification.Action.Builder(
                global::Android.Graphics.Drawables.Icon.CreateWithResource(this, Resource.Drawable.ic_stat_shield),
                new Java.Lang.String("Выключить"), stopPending).Build();

            Notification.Builder builder = new Notification.Builder(this, ChannelId)
                .SetContentTitle("AutoZapret")
                .SetContentText(text)
                .SetSmallIcon(Resource.Drawable.ic_stat_shield)
                .SetContentIntent(pending)
                .SetOngoing(true)
                .AddAction(stopAction);

            // Действие видно сразу, без разворота уведомления: у нас ровно
            // одно действие, и прятать его в «развернуть» незачем.
            if (Build.VERSION.SdkInt >= BuildVersionCodes.N)
                builder.SetCustomBigContentView(null);

            return builder.Build();
        }

        /// <summary>
        /// Строка журнала сервиса: в logcat, в файл и в окно.
        ///
        /// ПОЧЕМУ В ФАЙЛ ОБЯЗАТЕЛЬНО. Раньше здесь были только logcat и UI,
        /// и в файл попадали лишь сообщения из переносимого кода (`Log.Info`).
        /// Собственный ZIP для поддержки собирает именно файлы — то есть в нём
        /// не было ни выбранной техники, ни запуска движка, ни причины отказа.
        /// Человек отправлял архив, а в нём только строки прокси.
        /// </summary>
        private static void LogLine(string line)
        {
            // В logcat пишем ТОЛЬКО когда активность не слушает.
            //
            // `PushLog` в активности тоже зовёт `Log.Info("AutoZapret")`, поэтому
            // при живом экране каждая строка сервиса попадала в logcat дважды:
            // сначала отсюда, потом из sink. Замерено на телефоне — пары с
            // разницей 1–2 мс. Побочный эффект был не косметический: кольцевой
            // буфер журнала (800 строк) держал 400 реальных, то есть половина
            // архива поддержки состояла из копий.
            //
            // Когда экрана нет (свернули, убили активность), sink == null —
            // и logcat остаётся единственным местом, где строку можно увидеть
            // через adb. Поэтому ветка не убирается, а становится запасной.
            Action<string> sink = LogSink;

            if (sink == null)
            {
                global::Android.Util.Log.Info("AutoZapret", line);
            }
            else
            {
                try { sink(line); } catch { }
            }

            try { Log.Info("APP", line); } catch { }
        }
    }
}
