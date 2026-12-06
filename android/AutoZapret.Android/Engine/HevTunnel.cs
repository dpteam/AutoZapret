using System;
using System.Runtime.InteropServices;

namespace AutoZapret.Android.Engine
{
    /// <summary>
    /// tun2socks: hev-socks5-tunnel (MIT, github.com/heiher/hev-socks5-tunnel).
    ///
    /// Зачем он: VpnService отдаёт нам поток IP-пакетов (tun), а не сокеты.
    /// Чтобы этот поток дошёл до нашего SOCKS5 (где и делается desync), нужен
    /// user-space TCP/IP. Писать его самому — недели, а hev это уже умеет и
    /// работает в ByeByeDPI.
    ///
    /// Почему P/Invoke, а не JNI-обёртка: библиотека экспортирует обычные
    /// C-функции, а .NET умеет звать их напрямую. Ноль Java-кода, ноль JNI.
    ///
    /// ВАЖНО про порядок вызовов. Сначала я звал `hev_socks5_tunnel_init` и
    /// `hev_socks5_tunnel_run` напрямую — и получил SIGSEGV внутри
    /// `hev_task_new`: этим функциям нужен уже инициализированный
    /// hev-task-system и lwip. Правильная точка входа — `..._main_from_str`:
    /// она сама делает логгер, `hev_task_system_init`, `lwip_init`, затем
    /// init, блокирующий run и уборку. Это и есть контракт библиотеки.
    /// </summary>
    internal static class HevTunnel
    {
        private const string Lib = "hev-socks5-tunnel";

        /// <summary>
        /// MTU туннеля.
        ///
        /// 8500 — не опечатка и не «оптимизация». Это ровно то значение,
        /// с которым работает ByeByeDPI (см. refs/byebyedpi
        /// NativeSession.kt: `appendLine("  mtu: 8500")`).
        ///
        /// Почему это принципиально. ClientHello современного Chrome —
        /// 1991 байт (снято с этого телефона: `split cancel: ... n=1991`).
        /// При MTU 1500 он не влезает в один сегмент (1991 + 40 = 2031) и
        /// уходит двумя: 1460 + 531. DPI собирает их обратно и видит SNI,
        /// а все техники byedpi рассчитаны на целый hello в одном куске —
        /// в логе это `split cancel`, то есть разрез ОТМЕНЁН. Снаружи
        /// выглядит так: мелкие запросы (curl, hello 296 Б) проходят
        /// мегабайтами, а браузер висит до ERR_TIMED_OUT.
        ///
        /// Значение обязано совпадать с builder.SetMtu и с конфигом hev.
        /// </summary>
        public const int Mtu = 8500;

        /// <summary>
        /// Размер стека задачи hev, байт.
        ///
        /// Минимум hev считает сам (hev-config.c, `hev_config_parse_doc`):
        /// `TASK_STACK_SIZE + tcp_buffer_size`, где TASK_STACK_SIZE = 20480,
        /// а tcp_buffer_size = 65536, выровненный вниз по `TCP_MSS = 8191`,
        /// то есть 65528. Итого минимум 20480 + 65528 = 86008, и всё, что
        /// меньше, hev молча поднимает до него — прежние 81920 не работали
        /// вообще, в конфиге стояло число, которого движок не видел.
        ///
        /// 86016 — ровно дефолт самого hev (`hev_config_reset`), на 8 байт
        /// выше минимума. Пишем явно, а не полагаемся на дефолт: если в
        /// следующей версии hev дефолт уменьшат под экономию памяти, наше
        /// поведение не поедет молча вместе с ним. Стек задачи — mmap с
        /// ленивой отдачей страниц (`hev-task-stack-mmap.c`), поэтому 86 КБ
        /// на сессию это виртуальная память, а не занятая.
        /// </summary>
        public const int TaskStackSize = 86016;

        /// <summary>
        /// Потолок одновременных сессий hev. 0 (дефолт) — без потолка вовсе.
        ///
        /// Зачем потолок: один голосовой звонок Discord — это 10 UDP-ассоциаций
        /// по 3 сокета, то есть около 30 сессий на один звонок. Без потолка
        /// `session_set` растёт неограниченно, и упирается это не в сеть,
        /// а в память и в лимит дескрипторов процесса.
        ///
        /// Почему нельзя занижать. При достижении потолка hev не отказывает
        /// новым соединениям, а ВЫТЕСНЯЕТ самую давнюю по активности сессию
        /// (hev-socks5-tunnel.c, `hev_socks5_tunnel_insert_session`:
        /// `while (session_count >= max) evict(hev_list_first(...))`).
        /// Значит низкий потолок не «отсечёт лишние», а оборвёт ЖИВОЙ звонок
        /// или скачивание — снаружи это «связь пропала на ровном месте».
        /// 1200 — рекомендация hev для телефонов: с запасом на несколько
        /// звонков, браузинг и фоновую синхронизацию одновременно.
        /// </summary>
        public const int MaxSessionCount = 1200;

        /// <summary>
        /// Таймаут установки соединения до нашего SOCKS5, мс.
        ///
        /// Дефолт hev — 10000 (`hev_config_reset`). Наш прокси локальный и
        /// отвечает за миллисекунды, поэтому 10 секунд означают только одно:
        /// при мёртвом апстриме приложение 10 секунд показывает
        /// «Соединение…», прежде чем вообще получит ошибку. 5 секунд —
        /// верхняя граница разумного ожидания для локального хопа.
        /// </summary>
        public const int ConnectTimeoutMs = 5000;

        /// <summary>
        /// Таймаут простоя UDP-сессии, мс.
        ///
        /// Дефолт hev — 60000. Голос в паузах (тишина в звонке, выключенный
        /// экран) не шлёт пакетов, и через минуту ассоциация пересоздаётся:
        /// новый handshake, новый сокет, слышимая пауза в разговоре.
        /// 120 секунд перекрывают типичные паузы и при этом не держат
        /// мёртвые ассоциации дольше, чем нужно.
        /// </summary>
        public const int UdpReadWriteTimeoutMs = 120000;

        /// <summary>
        /// Запустить туннель. Блокирует поток до Stop(). 0 — успех, иначе -1.
        /// </summary>
        [DllImport(Lib, EntryPoint = "hev_socks5_tunnel_main_from_str", CallingConvention = CallingConvention.Cdecl)]
        private static extern int MainFromStr(byte[] config, uint length, int tunFd);

        /// <summary>Остановить из другого потока (run вернётся сам).</summary>
        [DllImport(Lib, EntryPoint = "hev_socks5_tunnel_quit", CallingConvention = CallingConvention.Cdecl)]
        private static extern void Quit();

        [DllImport(Lib, EntryPoint = "hev_socks5_tunnel_stats", CallingConvention = CallingConvention.Cdecl)]
        private static extern void Stats(out IntPtr txPackets, out IntPtr txBytes,
                                         out IntPtr rxPackets, out IntPtr rxBytes);

        /// <summary>Собрать YAML ровно в том виде, который ждёт hev (логи в /dev/null).</summary>
        public static string BuildConfig(string tunIpv4, string tunIpv6, int socksPort)
        {
            return BuildConfig(tunIpv4, tunIpv6, socksPort, "/dev/null");
        }

        /// <summary>Собрать YAML ровно в том виде, который ждёт hev.</summary>
        public static string BuildConfig(string tunIpv4, string tunIpv6, int socksPort, string logPath)
        {
            // tunnel.ipv4/ipv6 обязаны совпадать с адресами, которые выдан
            // VpnService. mtu — ровно тот же, что в builder.SetMtu.
            //
            // Почему это критично: hev выставляет MTU интерфейсу сам, через
            // ioctl(SIOCSIFMTU), и его значение перекрывает builder.SetMtu.
            // Если здесь 8500, а канал 1500, приложения шлют сегменты по
            // 8500 байт, и крупные пакеты рвутся: страница рисует скелет и
            // зависает при живых соединениях.
            //
            // ipv6 передаётся только когда у сети действительно есть IPv6:
            // если его нет, а маршрут `::/0` завернут в туннель, ответ «не
            // подключиться» приходит сбросом, и браузер не откатывается на
            // IPv4 — сайт просто не открывается. Проверено на телефоне.
            string ipv6Line = string.IsNullOrEmpty(tunIpv6) ? "" : "  ipv6: '" + tunIpv6 + "'\n";

            return
                "tunnel:\n" +
                "  name: tun0\n" +
                "  mtu: " + Mtu + "\n" +
                "  ipv4: " + tunIpv4 + "\n" +
                ipv6Line +
                // icmp НЕ включаем: с `reply` hev отвечает на ping САМ, от
                // имени любого адреса, и `ping 8.8.8.8` показывает 0.1 мс при
                // полностью мёртвом канале. Замерено 05.12.2026: при
                // неработающем DNS ping «проходил» за 0.115 мс, и это
                // отправляло искать причину не там.
                //
                // Без него ping честно молчит или получает port unreachable —
                // и сразу видно, что канал не работает.
                // offload НЕ задаём намеренно: у ByeByeDPI его тоже нет, и
                // jumbo остаётся включённым по умолчанию. Вместе с mtu 8500
                // это и есть рабочая комбинация: супер-сегмент уходит в tun
                // целиком, а не дробится на 1460+531.
                "socks5:\n" +
                "  port: " + socksPort + "\n" +
                "  address: 127.0.0.1\n" +
                "  udp: 'udp'\n" +
                // pipeline: true — hev пишет `methods` и сразу за ним `request`,
                // не дожидаясь ответа на выбор метода. Это минус один
                // round-trip на КАЖДУЮ сессию, а сессий у голосового звонка
                // десятки. Дедлока нет по двум причинам, обе проверены по
                // исходникам: (1) без user/pass
                // `hev_socks5_client_write_auth_creds` выходит на первой
                // проверке, то есть лишних байтов не шлётся; (2) наш
                // Socks5Proxy.Handshake читает ровно 2 + methods байт, а
                // ReadRequest — ровно 4 + адрес + 2, поэтому «приехавший
                // заранее» запрос остаётся в потоке, а не съедается вместе
                // с приветствием. Ответы тоже разложены по той же
                // последовательности: 2 байта на метод, 10 на результат.
                "  pipeline: true\n" +
                // ---- mapdns: hev сам отвечает на DNS, подставляя ИМЯ в SOCKS5
                //
                // ЗАЧЕМ ЭТО ГЛАВНОЕ ИЗМЕНЕНИЕ.
                // Без mapdns hev отдаёт нам готовый IP из пакета, и имя сайта
                // приходится выковыривать из ClientHello: `ReadFirstBlock`
                // ждёт до 1500 мс на КАЖДОЕ соединение, потом ещё до 5 с
                // переразбора, если адрес из кеша приложения мёртв.
                //
                // Замерено 05.12.2026 (Nothing A015, Android 16): при 27
                // активных соединениях это давало «соединений=91, вверх=28 КБ,
                // вниз=13 КБ» — то есть почти всё время уходило на ожидание,
                // а не на данные.
                //
                // С mapdns приложение получает от hev ФЕЙКОВЫЙ адрес
                // (`198.18.x.x`), hev запоминает «фейк-IP → имя», и в
                // SOCKS5-запросе приходит уже ИМЯ (`ATYP=3`). Тогда:
                //   * `ReadFirstBlock` не нужен вовсе — имя известно сразу;
                //   * `HelloCapture` и `ConnectBySni` на горячем пути не
                //     участвуют;
                //   * мёртвый PoP из кеша приложения невозможен: приложение
                //     вообще не видит настоящих адресов.
                //
                // Механизм: `hev-socks5-tunnel.c:339-347` перехватывает
                // датаграмму на `mapdns.address:mapdns.port` и отвечает сам
                // (`hev_mapped_dns_handle`), а `hev_socks5_addr_from_lwip`
                // подставляет имя вместо адреса.
                //
                // Диапазон `198.18.0.0/15` выбран осознанно: это
                // зарезервированный под тесты блок (RFC 2544), он не
                // маршрутизируется и не встречается у провайдера.
                "mapdns:\n" +
                "  address: " + MapDnsAddress + "\n" +
                "  port: 53\n" +
                "  network: 198.18.0.0\n" +
                "  netmask: 255.254.0.0\n" +
                "  cache-size: 10000\n" +
                "misc:\n" +
                // Логи hev в файл, а не в stdout: в Android-приложении stdout
                // уходит в /dev/null, и «log-file: stdout» означает «логов нет».
                // Файл потом читает фоновый поток и отдаёт в журнал приложения.
                "  log-file: " + logPath + "\n" +
                // Стек задачи под 64-КБ супер-сегмент: значение и почему
                // именно 86016 — в комментарии к TaskStackSize.
                "  task-stack-size: " + TaskStackSize + "\n" +
                "  max-session-count: " + MaxSessionCount + "\n" +
                "  connect-timeout: " + ConnectTimeoutMs + "\n" +
                "  udp-read-write-timeout: " + UdpReadWriteTimeoutMs + "\n" +
                "  log-level: " + LogLevel + "\n";
        }

        /// <summary>
        /// Уровень логов hev: debug / info / warn / error.
        ///
        /// debug включается флагом приложения и нужен для разбора поломок:
        /// видно каждый прочитанный из tun пакет и каждое открытие сессии.
        /// </summary>
        public static string LogLevel = "warn";

        /// <summary>
        /// Адрес, на который hev сам отвечает как DNS (`mapdns.address`).
        ///
        /// Обязан совпадать с тем, что отдан в `builder.AddDnsServer`, иначе
        /// приложение будет спрашивать DNS на одном адресе, а hev слушать
        /// другой — имена перестанут разрешаться вовсе.
        /// </summary>
        public static string MapDnsAddress = "10.10.10.11";

        /// <summary>
        /// Туннель реально работает прямо сейчас.
        ///
        /// ЗАЧЕМ ЭТОТ ФЛАГ, А НЕ ПРОСТО `Quit()` ВСЛЕПУЮ.
        /// `hev_socks5_tunnel_stop()` ставит бит `SYNC_STOP` ТОЛЬКО в ветке
        /// «туннель уже не работает» (`hev-socks5-tunnel.c:917-919`). Если
        /// позвать `Quit()` после того, как `Run` уже вернулся, бит встанет —
        /// и следующий запуск выйдет на первой строке.
        ///
        /// Наша сборка этот бит сбрасывает в `init()` (`tools\patch-hev.ps1`),
        /// поэтому повторный запуск работает даже при лишнем `Quit()`. Но
        /// полагаться только на патч нельзя: если однажды соберём hev без
        /// правки (или upstream перепишет `init`), лишний `Quit()` снова
        /// сделает туннель мёртвым. Флаг убирает саму возможность.
        /// </summary>
        private static volatile bool _alive;

        /// <summary>
        /// Блокирующий запуск. Возвращает текст ошибки или null.
        /// Вызывать только из фонового потока.
        /// </summary>
        public static string Run(int tunFd, string config)
        {
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(config);

            int result;

            _alive = true;

            try
            {
                result = MainFromStr(bytes, (uint)bytes.Length, tunFd);
            }
            catch (Exception ex)
            {
                return "hev: " + ex.GetType().Name + ": " + ex.Message;
            }
            finally
            {
                // Снимаем ДО возврата: с этого момента `Quit()` не нужен и
                // вреден — туннеля уже нет.
                _alive = false;
            }

            return result == 0 ? null : "hev: туннель завершился с кодом " + result;
        }

        /// <summary>Работает ли туннель прямо сейчас (для решения, звать ли Stop).</summary>
        public static bool IsAlive { get { return _alive; } }

        public static void Stop()
        {
            // `Quit()` только когда туннель действительно работает.
            //
            // Иначе `stop()` в hev уходит в ветку `else` и ставит `SYNC_STOP`
            // (`hev-socks5-tunnel.c:917-919`), из-за которого следующий `run()`
            // выходит мгновенно. Патч в `tools\patch-hev.ps1` это лечит, но
            // звать `Quit()` «на всякий случай» всё равно нельзя: это работа
            // с чужим состоянием без нужды.
            if (!_alive) return;

            try { Quit(); } catch { }
        }

        public static string DescribeStats()
        {
            try
            {
                IntPtr txPackets, txBytes, rxPackets, rxBytes;

                Stats(out txPackets, out txBytes, out rxPackets, out rxBytes);

                // Пакеты печатаем наравне с байтами, и это не украшение.
                //
                // `tun0 RX` растёт и когда hev мёртв: счётчик увеличивает
                // отправляющая сторона. Единственное честное «hev читает tun» —
                // его собственный `tx` в ПАКЕТАХ. Ноль пакетов при растущем
                // `tun0 RX` означает «насос не качает», и тогда причину ищут
                // не в стратегии, а в туннеле.
                return "tx " + txPackets.ToInt64() + " пакт/" + txBytes.ToInt64() + " Б, " +
                       "rx " + rxPackets.ToInt64() + " пакт/" + rxBytes.ToInt64() + " Б";
            }
            catch
            {
                return "";
            }
        }
    }
}