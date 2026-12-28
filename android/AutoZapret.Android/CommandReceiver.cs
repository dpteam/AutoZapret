using System;
using System.Collections.Generic;
using System.Threading;
using Android.App;
using Android.Content;
using Android.Net;
using Android.OS;
using AutoZapret.Android.Engine;

namespace AutoZapret.Android
{
    /// <summary>
    /// Управление приложением из adb, без единого тапа по экрану.
    ///
    /// Зачем это нужно. Тап по координатам — плохой способ проверять: при
    /// малейшем сдвиге верстки он попадает в соседнюю строку списка, и
    /// «проверка» показывает не то, что задумано. За сегодня так дважды
    /// выбиралась не та техника, и выводы приходилось переделывать.
    ///
    /// Как пользоваться (всё одной строкой, без открытия приложения):
    ///
    ///   adb shell am broadcast -a ru.autozapret.android.SET --es technique fake8
    ///   adb shell am broadcast -a ru.autozapret.android.STATE
    ///   adb shell am broadcast -a ru.autozapret.android.CHECK
    ///
    /// VPN включается и выключается напрямую через сервис:
    ///
    ///   adb shell am broadcast -a ru.autozapret.android.VPN.ON
    ///   adb shell am broadcast -a ru.autozapret.android.VPN.OFF
    ///
    /// Команды работают и при закрытом приложении: без активности VPN
    /// поднимается через `StartVpnHeadless` (тот же путь, что у плитки в
    /// шторке). Два ограничения, о которых команда честно пишет в logcat:
    /// если система ещё не спрашивала согласие на VPN (диалог требует
    /// активности) и если Android 12+ запретил старт foreground-сервиса из
    /// фона — из шторки такого запрета нет, там нажатие считается действием
    /// человека.
    ///
    /// Осторожно с `-n пакет/класс`: .NET Android генерирует Java-имена с
    /// префиксом crc64, поэтому `-n ru.autozapret.android/.ZapretVpnService`
    /// НЕ находит класс («Requires permission not exported» или «не существует»).
    /// Проще звать по действию, как выше, — компонент не нужен.
    ///
    /// Всё, что делает приёмник, дублируется в logcat с тегом AutoZapret —
    /// оттуда результат и забирается.
    /// </summary>
#if DEBUG
    // Debug: приёмник открыт, без разрешения.
    //
    // Почему не «на всякий случай тоже закрыть». Вся headless-проверка
    // (adb shell am broadcast ...) идёт от uid 2000 (shell). Подписи нашего
    // приложения у shell нет, поэтому signature-разрешение ему не выдаётся,
    // и система выбрасывает такой broadcast МОЛЧА: `am` печатает
    // `Broadcast completed: result=0`, а OnReceive не вызывается вообще.
    // Молчаливый отказ — худший вид поломки: проверка «ничего не показала»
    // неотличима от «обход сломался», и искать причину будут в стратегии.
    // Проверено фактом на живом телефоне (см. отчёт).
    //
    // Безопасность Debug-сборки от этого не страдает: она debuggable, то
    // есть любой, у кого есть adb, и так может сделать `run-as` и менять
    // настройки напрямую — broadcast не даёт ему ничего нового. А то, что
    // отдаётся людям, собирается в Release, где приёмник закрыт.
    [BroadcastReceiver(Enabled = true, Exported = true)]
#else
    // Release: только приложения с нашей подписью.
    [BroadcastReceiver(Enabled = true, Exported = true,
                       Permission = "ru.autozapret.android.permission.CONTROL")]
#endif
    [IntentFilter(new[] { ActionSet, ActionState, ActionCheck, ActionApps, ActionVpnOn, ActionVpnOff, ActionStopVpn, ActionDns, ActionTry, ActionProxy, ActionTgProxy, ActionTune, ActionInvoke })]
    public sealed class CommandReceiver : BroadcastReceiver
    {
        public const string ActionSet = "ru.autozapret.android.SET";
        public const string ActionState = "ru.autozapret.android.STATE";
        public const string ActionCheck = "ru.autozapret.android.CHECK";
        public const string ActionApps = "ru.autozapret.android.APPS";
        public const string ActionVpnOn = "ru.autozapret.android.VPN.ON";
        public const string ActionVpnOff = "ru.autozapret.android.VPN.OFF";
        public const string ActionTune = "ru.autozapret.android.TUNE";

        /// <summary>Проверка DNS: что отдаёт системный резолвер и что DoH.</summary>
        public const string ActionDns = "ru.autozapret.android.DNS";

        /// <summary>Проверка обхода одним соединением до указанного хоста.</summary>
        public const string ActionTry = "ru.autozapret.android.TRY";

        /// <summary>Включить/выключить локальный SOCKS5 без VPN (для сравнения техник).</summary>
        public const string ActionProxy = "ru.autozapret.android.PROXY";

        /// <summary>
        /// Включить/выключить Telegram MTProto-прокси.
        ///
        /// Идёт напрямую в сервис, без активности: прокси не требует ни VPN,
        /// ни разрешений диалогом, поэтому команда должна работать из adb на
        /// заблокированном экране — это и есть способ проверить её на телефоне.
        /// </summary>
        public const string ActionTgProxy = "ru.autozapret.android.TGPROXY";

        /// <summary>Кнопка «Выключить» в уведомлении VPN-сервиса.</summary>
        public const string ActionStopVpn = ZapretVpnService.ActionStopBroadcast;

        /// <summary>
        /// Вызвать ЛЮБОЕ действие моста из adb, без интерфейса:
        /// <c>am broadcast -a ru.autozapret.android.INVOKE --es json '{"action":"diag.deep"}'</c>
        ///
        /// Зачем. Диагностика — это десяток действий, и каждое надо проверить на
        /// живом телефоне. Через интерфейс это значит «нажать кнопку и посмотреть
        /// глазами»: медленно, и результат не сравнить между прогонами. Через
        /// broadcast — одна команда и вывод в logcat, то есть проверяемо и
        /// повторяемо.
        /// </summary>
        public const string ActionInvoke = "ru.autozapret.android.INVOKE";

        /// <summary>Приёмник JSON-сообщения моста. Ставится активностью.</summary>
        public static Action<string> InvokeBridge;

        /// <summary>
        /// Сюда активность кладёт свой обработчик, пока она жива.
        ///
        /// Зачем: VPN-сервис защищён `BIND_VPN_SERVICE`, и снаружи (из adb)
        /// его запустить нельзя — система отвечает «Requires permission not
        /// exported». А приложение имеет право. Поэтому команда идёт в
        /// активность, а она уже поднимает сервис.
        /// </summary>
        public static Action<string, Intent> Forward;

        public override void OnReceive(Context context, Intent intent)
        {
            if (context == null || intent == null) return;

            string action = intent.Action;

            try
            {
                // Кнопка в уведомлении и плитка в шторке: останавливаем сервис
                // напрямую. Активность при этом закрыта (человек в шторке),
                // поэтому Forward здесь не годится — нужен сам экземпляр
                // сервиса.
                if (action == ActionStopVpn)
                {
                    if (ZapretVpnService.Current == null)
                    {
                        Say("VPN: уже выключен");
                        RefreshTile(context);
                        return;
                    }

                    Say("VPN: выключаю (уведомление или плитка)");

                    string stopError = StopVpnHeadless(context);

                    if (stopError != null) Say("VPN: " + stopError);

                    RefreshTile(context);
                    return;
                }

                // VPN из интерфейса — через активность: только она умеет
                // показать системный диалог согласия и получить его результат.
                if (action == ActionVpnOn || action == ActionVpnOff)
                {
                    Action<string, Intent> forward = Forward;

                    if (forward != null)
                    {
                        forward(action, intent);
                        RefreshTile(context);
                        return;
                    }

                    // Приложение закрыто (плитка в шторке, команда из adb).
                    // Раньше здесь был отказ «откройте приложение», и такая
                    // команда выглядела как мёртвая кнопка. Теперь включаем и
                    // выключаем сами — тем же путём, что и активность.
                    string error = action == ActionVpnOn
                        ? StartVpnHeadless(context)
                        : StopVpnHeadless(context);

                    if (error != null)
                        Say("VPN: " + error);
                    else
                        Say("VPN: " + (action == ActionVpnOn ? "включаю" : "выключаю") + " без активности");

                    RefreshTile(context);
                    return;
                }

                if (action == ActionInvoke)
                {
                    // Единственный путь, которым диагностику можно прогнать
                    // из adb. Результат уходит в logcat (PushLog) и на экран,
                    // поэтому проверка повторяема и сравниваема.
                    string json = intent.GetStringExtra("json") ?? "";

                    // JSON в base64 — рабочий путь.
                    //
                    // ПОЧЕМУ. `am broadcast --es json '{"action":"x","host":"y"}'`
                    // не доходит целым: `am` разбирает аргументы собственным
                    // парсером, и кавычки внутри значения ломают разбор. В
                    // журнале это видно как `Intent { act=... dat="host": ... }`
                    // — часть JSON уехала в URI, а до приложения дошёл обрезок.
                    // Проверено трижды, разными формами экранирования.
                    //
                    // В base64 нет ни кавычек, ни пробелов, ни запятых — только
                    // буквы, цифры, `+`, `/`, `=`. Такой аргумент проходит через
                    // adb, shell и `am` без единого искажения.
                    string packed = intent.GetStringExtra("json64") ?? "";

                    if (packed.Length > 0)
                    {
                        try
                        {
                            json = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(packed));
                        }
                        catch (Exception ex)
                        {
                            Say("INVOKE: --es json64 не разбирается как base64: " + ex.Message);
                            return;
                        }
                    }

                    Action<string> invoke = InvokeBridge;

                    if (invoke == null)
                    {
                        Say("INVOKE: приложение не запущено (откройте его)");
                        return;
                    }

                    if (json.Length == 0)
                    {
                        Say("INVOKE: пустой --es json");
                        return;
                    }

                    // Проверяем, что это вообще JSON-объект с полем action.
                    //
                    // Без этого провал квотирования в `am broadcast --es json`
                    // доходил до разбора как строка, `JSONObject` бросал
                    // исключение, его ловил общий catch — и команда исчезала
                    // без ответа. На телефоне это воспроизвелось дважды:
                    //   ОШИБКА разбора сообщения: Unterminated string at
                    //   character 43 of {"action\":\"diag.dns\",...}
                    // Снаружи: «диагностика не работает» без причины.
                    string problem = null;

                    try
                    {
                        Org.Json.JSONObject probe = new Org.Json.JSONObject(json);

                        if (string.IsNullOrEmpty(probe.OptString("action", "")))
                            problem = "в JSON нет поля action";
                    }
                    catch (Exception ex)
                    {
                        problem = "не разобрать JSON: " + ex.Message;
                    }

                    if (problem != null)
                    {
                        // Показываем ровно то, что пришло: чаще всего это
                        // лишние экранирующие слеши, и по тексту это видно.
                        Say("INVOKE: " + problem);
                        Say("INVOKE: получено: " + json);
                        return;
                    }

                    invoke(json);
                    return;
                }

                if (action == ActionSet) HandleSet(context, intent);
                else if (action == ActionState) HandleState(context);
                else if (action == ActionTgProxy) HandleTgProxy(context, intent);
                else if (action == ActionCheck) HandleCheck(context);
                else if (action == ActionApps) HandleApps(context, intent);
                else if (action == ActionDns) HandleDns(context);
                else if (action == ActionTry) HandleTry(context, intent);
                else if (action == ActionProxy)
                {
                    Action<string, Intent> forward = Forward;

                    if (forward == null)
                    {
                        Say("PROXY: активность не создана, откройте приложение");
                        return;
                    }

                    forward(action, intent);
                }
                else if (action == ActionTune)
                {
                    Action<string, Intent> forward = Forward;

                    if (forward == null)
                    {
                        Say("TUNE: откройте приложение и повторите");
                        return;
                    }

                    forward(action, intent);
                }
            }
            catch (Exception ex)
            {
                Say("команда " + action + " упала: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        // ------------------------------------------------------------ настройки

        private static void HandleSet(Context context, Intent intent)
        {
            ISharedPreferences prefs = context.GetSharedPreferences("autozapret", FileCreationMode.Private);

            int port = prefs.GetInt("port", 1080);
            string technique = prefs.GetString("technique", ZapretVpnService.DefaultTechnique);
            string zapretPreset = prefs.GetString("zapret_preset", "");
            int delay = prefs.GetInt("delay", 0);
            bool blockQuic = prefs.GetBoolean("block_quic", true);
            string networkMode = prefs.GetString("network_mode", NetworkBinding.ModeAuto);

            bool changed = false;

            int newPort = intent.GetIntExtra("port", 0);
            if (newPort >= 1024 && newPort <= 65535) { port = newPort; changed = true; }

            string newTechnique = intent.GetStringExtra("technique");
            if (!string.IsNullOrEmpty(newTechnique))
            {
                technique = DesyncPreset.ById(newTechnique).Id;
                changed = true;

                // Ручной выбор техники снимает профиль zapret: иначе старый
                // профиль молча перекрывает выбор, и «выбрал fake8, а работает
                // ALT12» выглядит как поломка выбора.
                zapretPreset = "";
            }

            // Профиль zapret. Отдельный ключ, потому что пустая строка —
            // это законное «никакого профиля», и отличить её от «не передали»
            // через GetStringExtra нельзя. Раньше команда SET профиль вообще
            // не принимала: выбрать его можно было только пальцем в интерфейсе,
            // и проверка на телефоне шла не тем набором, что задумано.
            if (intent.HasExtra("zapretPreset"))
            {
                zapretPreset = (intent.GetStringExtra("zapretPreset") ?? "").Trim();
                changed = true;

                // Профиль перекрывает ручную технику: иначе в настройках
                // остаётся «Без обхода», и отчёт врёт о том, чем идёт обход.
                if (zapretPreset.Length > 0) technique = DesyncPreset.Off.Id;
            }

            int newDelay = intent.GetIntExtra("delay", -1);
            if (newDelay >= 0) { delay = newDelay; changed = true; }

            // Boolean нельзя отличить от «не передали» одним GetBooleanExtra,
            // поэтому отдельный ключ-признак.
            if (intent.HasExtra("blockQuic"))
            {
                blockQuic = intent.GetBooleanExtra("blockQuic", blockQuic);
                changed = true;
            }

            string requestedMode = intent.GetStringExtra("networkMode");
            if (!string.IsNullOrEmpty(requestedMode))
            {
                if (requestedMode != NetworkBinding.ModeWifi &&
                    requestedMode != NetworkBinding.ModeMobile)
                {
                    requestedMode = NetworkBinding.ModeAuto;
                }

                networkMode = requestedMode;
                changed = true;
            }

            string requestedHevLog = intent.GetStringExtra("hevLog");

            // Уровень логов hev — самостоятельная настройка. Раньше он
            // сохранялся только внутри `if (changed)`, поэтому команда
            // `SET --es hevLog debug` без других параметров молча ничего не
            // делала: `changed` оставался false, и значение не записывалось.
            if (!string.IsNullOrEmpty(requestedHevLog))
            {
                if (requestedHevLog != "debug" && requestedHevLog != "info" &&
                    requestedHevLog != "warn" && requestedHevLog != "error")
                {
                    requestedHevLog = "warn";
                }

                changed = true;
            }

            string engineMode = intent.GetStringExtra("engineMode");
            if (engineMode != null) changed = true;

            if (changed)
            {
                using (ISharedPreferencesEditor editor = prefs.Edit())
                {
                    editor.PutInt("port", port);
                    editor.PutString("technique", technique);
                    editor.PutString("zapret_preset", zapretPreset);
                    editor.PutInt("delay", delay);
                    editor.PutBoolean("block_quic", blockQuic);
                    editor.PutString("network_mode", networkMode);

                    string engineExtra = intent.GetStringExtra("engineExtra");

                    if (engineExtra != null) editor.PutString("engine_extra", engineExtra);

                    if (engineMode != null)
                        editor.PutString("engine_mode", ZapretVpnService.NormalizeEngineMode(engineMode));

                    if (!string.IsNullOrEmpty(requestedHevLog))
                        editor.PutString("hev_log", requestedHevLog);

                    editor.Apply();
                }
                Forward?.Invoke(ActionSet, intent);
            }

            Say("SET: техника=" + DesyncPreset.ById(technique).Name +
                " (" + technique + "), порт=" + port +
                ", сеть=" + NetworkBinding.ModeName(networkMode) +
                ", пауза=" + delay + " мс, QUIC " + (blockQuic ? "закрыт" : "открыт"));

            if (ZapretVpnService.IsRunning)
                Say("SET: VPN работает — перезапустите сервис, чтобы применить");
        }

        // -------------------------------------------------------------- состояние

        /// <summary>
        /// Включить/выключить Telegram MTProto-прокси.
        ///
        /// Параметры через extras: `enabled` (bool), `port` (int),
        /// `relay` (string), `cf` (bool). Всё пишется в prefs, чтобы сервис
        /// увидел настройки при старте — иначе команда меняла бы файл, а
        /// работающий прокси продолжал со старыми значениями.
        /// </summary>
        private static void HandleTgProxy(Context context, Intent intent)
        {
            bool enabled = intent != null && intent.GetBooleanExtra("enabled", false);

            ISharedPreferences prefs = context.GetSharedPreferences("autozapret", FileCreationMode.Private);
            ISharedPreferencesEditor editor = prefs.Edit();

            editor.PutBoolean("tg_proxy_enabled", enabled);

            if (intent != null)
            {
                int port = intent.GetIntExtra("port", 0);
                if (port > 0) editor.PutInt("tg_proxy_port", port);

                string relay = intent.GetStringExtra("relay");
                if (relay != null) editor.PutString("tg_proxy_relay", relay.Trim());

                string host = intent.GetStringExtra("host");
                if (host != null)
                    editor.PutString("tg_proxy_host", AutoZapret.Core.Settings.NormalizeHost(host));

                string secret = intent.GetStringExtra("secret");
                if (secret != null)
                {
                    string normalized = AutoZapret.Core.Settings.NormalizeSecret(secret);
                    if (normalized.Length == 32) editor.PutString("tg_proxy_secret", normalized);
                }

                if (intent.HasExtra("cf")) editor.PutBoolean("tg_proxy_cf", intent.GetBooleanExtra("cf", true));
            }

            editor.Apply();

            Intent service = new Intent(context, typeof(ZapretVpnService));
            service.SetAction(enabled ? ZapretVpnService.ActionTgProxyStart : ZapretVpnService.ActionTgProxyStop);

            try
            {
                if (enabled && Build.VERSION.SdkInt >= BuildVersionCodes.O)
                {
                    context.StartForegroundService(service);
                }
                else
                {
                    // Остановка — обычным StartService: StartForegroundService
                    // требует, чтобы сервис в течение 5 секунд вызвал
                    // StartForeground, а обработчик остановки этого не делает,
                    // и система убила бы приложение с ANR.
                    context.StartService(service);
                }

                Say("TGPROXY: " + (enabled ? "запускаю" : "останавливаю"));
            }
            catch (Exception ex)
            {
                Say("TGPROXY: не удалось " + (enabled ? "запустить" : "остановить") +
                    ": " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        private static void HandleState(Context context)
        {
            ISharedPreferences prefs = context.GetSharedPreferences("autozapret", FileCreationMode.Private);

            Socks5Proxy active = ZapretVpnService.Running;

            // Дефолт ОДИН на всё приложение: ZapretVpnService.DefaultTechnique.
            //
            // Здесь стояло "split1", в сервисе — "fake8", в интерфейсе —
            // Split1.Id. Три разных дефолта означали, что отчёт «техника=»
            // показывал не то, чем реально работает обход: prefs пуст, сервис
            // взял fake8, а STATE напечатал «Разрез 1». По такому отчёту нельзя
            // понять, что происходит, — а он для этого и нужен.
            Say("STATE: vpn=" + (ZapretVpnService.IsRunning ? "on" : "off") +
                ", техника=" + (active?.Config.Describe() ?? ZapretVpnService.DescribeTechnique(context, prefs)) +
                ", выбор движка=" + ZapretVpnService.NormalizeEngineMode(prefs.GetString("engine_mode", "auto")) +
                ", работает=" + (active == null ? "выключен" : ZapretVpnService.ActiveEngineName));

            // ---- режим приложений: ДВЕ строки, применённое и записанное.
            //
            // ПОЧЕМУ ДВЕ, А НЕ ОДНА. Правила VpnService фиксируются в момент
            // `Establish()`: смена режима в настройках работающий туннель не
            // меняет. Прежний STATE читал настройки и отвечал «режим
            // приложений=all», хотя на телефоне `ip route get` показывал
            // старый маршрут — то есть отчёт врал именно о том, ради чего его
            // читают. Теперь применённое берётся из сервиса, а расхождение с
            // настройками называется вслух.
            string savedMode = AppSelection.LoadMode(context);
            int savedCount = AppSelection.LoadApps(context).Count;

            string appliedMode = ZapretVpnService.AppliedAppMode;
            string[] appliedList = ZapretVpnService.AppliedAppList ?? new string[0];

            if (ZapretVpnService.IsRunning && appliedMode.Length > 0)
            {
                Say("STATE: режим приложений (применён)=" + appliedMode +
                    " (" + AppSelection.DescribeMode(appliedMode) + ")" +
                    ", приложений в правиле=" + appliedList.Length);

                // Сравниваем с настройками ПО ТОМУ ЖЕ ПРАВИЛУ, по которому их
                // применял сервис: неустановленные пакеты в правило не попадают
                // (и это не расхождение — их просто нет на телефоне), а в
                // режиме `all` список не участвует вовсе. Без этой оговорки
                // отчёт объявлял перезапуск нужным там, где режим уже тот.
                HashSet<string> savedForCompare = new HashSet<string>(
                    AppSelection.ResolveInstalled(context, AppSelection.LoadApps(context), null),
                    StringComparer.Ordinal);

                bool same = savedMode == appliedMode &&
                            (appliedMode == AppSelection.ModeAll ||
                             SameSet(appliedList, savedForCompare));

                if (!same)
                {
                    // Прямо говорим, что настройка НЕ действует: человек иначе
                    // считает её применённой и ищет причину в стратегии.
                    Say("STATE: pendingRestart=true — в настройках " + savedMode +
                        " (" + AppSelection.DescribeMode(savedMode) + "), приложений " +
                        savedCount + "; применится после перезапуска VPN");
                }
                else
                {
                    Say("STATE: pendingRestart=false");
                }
            }
            else
            {
                // VPN не работает — применять нечего, и единственная правда это
                // настройки. Отдельно называем их, чтобы не путать с
                // применёнными: следующий запуск возьмёт именно эти.
                Say("STATE: режим приложений=" + savedMode +
                    " (" + AppSelection.DescribeMode(savedMode) + ")" +
                    ", выбранных приложений=" + savedCount +
                    " (не применено: VPN выключен)");
            }

            // Почему VPN не включился в прошлый раз. Без этой строки отказ
            // (например, пустой «только выбранные») выглядит как немая кнопка.
            if (!ZapretVpnService.IsRunning && ZapretVpnService.LastStartProblem.Length > 0)
                Say("STATE: последний отказ — " + ZapretVpnService.LastStartProblem);

            if (active != null)
            {
                Say("STATE: соединений=" + active.Connections +
                    ", активных=" + active.Active +
                    ", вверх=" + active.BytesUp +
                    ", вниз=" + active.BytesDown +
                    ", мёртвых адресов=" + active.Reroutes +
                    ", hello снято=" + HelloCapture.CachedCount);

                // Статистика hev: читал ли он tun вообще.
                //
                // Без неё «пакеты есть, сессий нет» неотличимо от «hev мёртв»:
                // `tun0 RX` растёт и в том случае, когда читателя нет — счётчик
                // увеличивает отправляющая сторона. `tx` — это сколько hev
                // ПРОЧИТАЛ из tun. Ноль при растущем `RX` означает «насос не
                // качает», и тогда искать надо не в стратегии.
                string stats = HevTunnel.DescribeStats();

                if (stats.Length > 0) Say("STATE: hev " + stats);
            }

            // Ссылка содержит секрет, поэтому в журнале только состояние и порт.
            Say("STATE: tgproxy=" + (TgProxyHost.IsRunning ? "on" : "off") +
                ", порт=" + (TgProxyHost.Port > 0 ? TgProxyHost.Port : 0));
        }

        /// <summary>
        /// Совпадают ли применённый список и текущие настройки — как МНОЖЕСТВА.
        ///
        /// Порядок сравнивать нельзя: `AppSelection.Save` сортирует, а
        /// применённый список отсортирован отдельно, и «те же приложения в
        /// другом порядке» — это не повод объявлять перезапуск нужным.
        /// </summary>
        private static bool SameSet(string[] applied, HashSet<string> saved)
        {
            if (saved == null) saved = new HashSet<string>();

            if (applied.Length != saved.Count) return false;

            foreach (string item in applied)
                if (!saved.Contains(item)) return false;

            return true;
        }

        // ---------------------------------------------------------------- проверка

        private static void HandleCheck(Context context)
        {
            Say("CHECK: старт, 6 провайдеров по IP");

            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    List<BlockCheckResult> results = BlockCheck.ProbeAll(BlockCheck.Targets(), 6000, 4);

                    foreach (BlockCheckResult r in results)
                        Say("CHECK: " + r.Provider + " (" + r.Ip + ") = " + r.Short());

                    Say("CHECK: ВЕРДИКТ " + BlockCheck.Verdict(results));
                }
                catch (Exception ex)
                {
                    Say("CHECK: ошибка " + ex.GetType().Name + ": " + ex.Message);
                }
            });
        }

        // ------------------------------------------------------------- приложения

        private static void HandleApps(Context context, Intent intent)
        {
            string mode = intent.GetStringExtra("mode");
            string package = intent.GetStringExtra("package");

            HashSet<string> selected = AppSelection.LoadApps(context);

            if (!string.IsNullOrEmpty(mode))
            {
                AppSelection.Save(context, mode, selected);
                Say("APPS: режим -> " + mode + " (" + AppSelection.DescribeMode(AppSelection.LoadMode(context)) + ")");
            }

            if (!string.IsNullOrEmpty(package))
            {
                if (selected.Contains(package)) selected.Remove(package);
                else selected.Add(package);

                AppSelection.Save(context, AppSelection.LoadMode(context), selected);
                Say("APPS: " + package + " -> " + (selected.Contains(package) ? "включено" : "выключено"));
            }

            string finalMode = AppSelection.LoadMode(context);
            int finalCount = AppSelection.LoadApps(context).Count;

            Say("APPS: режим=" + finalMode +
                " (" + AppSelection.DescribeMode(finalMode) + ")" +
                ", выбрано=" + finalCount +
                (ZapretVpnService.IsRunning ? " — перезапустите VPN, чтобы применить" : ""));

            // Пустой «только выбранные» — не «весь телефон».
            //
            // Раньше сервис молча превращал этот случай в `all`, и человек,
            // выбравший узкий туннель, получал противоположное. Теперь запуск
            // VPN откажется, и об этом надо сказать ЗДЕСЬ, в момент выбора, а
            // не когда человек нажмёт «включить» и не поймёт, что случилось.
            if (finalMode == AppSelection.ModeOnly && finalCount == 0)
            {
                Say("APPS: ВНИМАНИЕ — «только выбранные» с пустым списком. " +
                    "VPN не включится, пока не отмечено хотя бы одно приложение " +
                    "(весь телефон в туннель не пойдёт)");
            }
        }

        // ---------------------------------------------------------------- DNS

        /// <summary>
        /// Сравнить системный резолвер и DoH по нескольким именам.
        ///
        /// Это первое, что надо смотреть, когда «обход не работает»: если DoH
        /// тоже отдаёт подлог, дальше проверять нечего — мы стучимся в чёрную
        /// дыру, и никакая техника не поможет.
        /// </summary>
        private static void HandleDns(Context context)
        {
            string[] hosts = { "www.youtube.com", "discord.com", "twitch.tv", "ya.ru" };

            foreach (string host in hosts)
            {
                string system = "нет";

                try
                {
                    System.Net.IPAddress[] addresses = System.Net.Dns.GetHostAddresses(host);

                    if (addresses != null && addresses.Length > 0)
                    {
                        system = addresses[0].ToString();

                        if (Doh.IsPoisoned(addresses[0])) system += " ПОДЛОГ";
                    }
                }
                catch (Exception ex)
                {
                    system = "ошибка " + ex.GetType().Name;
                }

                List<System.Net.IPAddress> doh = Doh.Resolve(host);

                string dohText = doh.Count > 0 ? doh[0].ToString() : "НЕ РАЗРЕШИЛОСЬ";

                Say("DNS: " + host + " | системный " + system + " | DoH " + dohText);
            }

            Say("DNS: сервер DoH = " + (Doh.LastServer.Length > 0 ? Doh.LastServer : "не ответил ни один"));
        }

        // ------------------------------------------------------------- проба

        /// <summary>
        /// Проверить обход одним настоящим соединением: SOCKS5 → TLS.
        ///
        /// Идёт через работающий VPN-прокси, то есть ровно тем путём, которым
        /// ходит трафик приложений. Результат в лог, чтобы можно было сравнить
        /// техники без единого тапа.
        /// </summary>
        private static void HandleTry(Context context, Intent intent)
        {
            string host = intent.GetStringExtra("host");

            if (string.IsNullOrEmpty(host)) host = "www.youtube.com";

            string captured = host;

            ThreadPool.QueueUserWorkItem(delegate
            {
                Socks5Proxy proxy = ZapretVpnService.Running;

                if (proxy == null)
                {
                    Say("TRY: VPN не запущен");
                    return;
                }

                int port = proxy.ActualPort;

                Say("TRY: " + captured + " через 127.0.0.1:" + port + " (" + proxy.Config.Describe() + ")");

                bool ok = Trial(port, captured, out string detail);

                Say("TRY: " + captured + " = " + (ok ? "ОК" : "НЕ ПРОШЛО") + " (" + detail + ")");
            });
        }

        private static bool Trial(int port, string host, out string detail)
        {
            detail = "";

            System.Net.Sockets.TcpClient client = null;

            try
            {
                client = new System.Net.Sockets.TcpClient();
                client.NoDelay = true;

                IAsyncResult ar = client.BeginConnect(System.Net.IPAddress.Loopback, port, null, null);

                if (!ar.AsyncWaitHandle.WaitOne(5000))
                {
                    detail = "прокси не принял";
                    return false;
                }

                client.EndConnect(ar);

                client.ReceiveTimeout = 8000;
                client.SendTimeout = 8000;

                System.Net.Sockets.NetworkStream stream = client.GetStream();

                stream.Write(new byte[] { 5, 1, 0 }, 0, 3);

                byte[] hello = ReadExact(stream, 2);

                if (hello == null || hello[1] != 0)
                {
                    detail = "SOCKS5 приветствие";
                    return false;
                }

                byte[] name = System.Text.Encoding.ASCII.GetBytes(host);
                byte[] request = new byte[7 + name.Length];

                request[0] = 5;
                request[1] = 1;
                request[2] = 0;
                request[3] = 3;
                request[4] = (byte)name.Length;

                Buffer.BlockCopy(name, 0, request, 5, name.Length);

                request[5 + name.Length] = 0x01;
                request[6 + name.Length] = 0xBB;

                stream.Write(request, 0, request.Length);

                byte[] reply = ReadExact(stream, 10);

                if (reply == null || reply[1] != 0)
                {
                    detail = "CONNECT отказан, код " + (reply == null ? "?" : reply[1].ToString());
                    return false;
                }

                using (System.Net.Security.SslStream ssl =
                       new System.Net.Security.SslStream(stream, false, delegate { return true; }))
                {
                    ssl.AuthenticateAsClient(host);

                    detail = "TLS " + ssl.SslProtocol;

                    return ssl.IsAuthenticated;
                }
            }
            catch (Exception ex)
            {
                detail = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
            finally
            {
                try { if (client != null) client.Close(); } catch { }
            }
        }

        private static byte[] ReadExact(System.Net.Sockets.NetworkStream stream, int count)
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

        // ------------------------------------------------- VPN без активности

        /// <summary>
        /// Включить VPN, не открывая приложение.
        ///
        /// Зачем отдельный путь. Раньше VPN поднимался только из активности
        /// (`Forward`), поэтому всё, что запускалось без неё — плитка в
        /// шторке, команда из adb — получало отказ «приложение закрыто».
        /// Снаружи это выглядело как мёртвая кнопка, причём самая заметная:
        /// именно плиткой и хотят включить обход, не открывая приложение.
        ///
        /// Логика здесь ОДНА и для плитки, и для adb: копия в двух местах
        /// разошлась бы на первой же правке (так уже было с дефолтной
        /// техникой в трёх местах).
        ///
        /// Возвращает null при успехе, иначе причину отказа строкой.
        /// </summary>
        public static string StartVpnHeadless(Context context)
        {
            if (context == null) return "нет контекста";

            // Согласие на VPN выдаётся системным диалогом, а диалог требует
            // активности: `Prepare` возвращает intent, который запускается
            // через startActivityForResult. Отсюда его не показать, поэтому
            // честно называем причину — вызывающий сам решит, что делать
            // (плитка открывает приложение, adb пишет это в logcat).
            Intent prepare = VpnService.Prepare(context);

            if (prepare != null) return "нужно разрешение на VPN — оно выдаётся в приложении";

            Intent intent = new Intent(context, typeof(ZapretVpnService));
            intent.SetAction(ZapretVpnService.ActionStart);

            try
            {
                // Сервис обязан быть foreground: без этого система ставит
                // приложению APP_BACKGROUND и режет ему весь фоновый трафик,
                // то есть обход «включён» и не работает.
                if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
                    context.StartForegroundService(intent);
                else
                    context.StartService(intent);

                return null;
            }
            catch (Exception ex)
            {
                // Android 12+ умеет отказать в foreground-старте из фона
                // (ForegroundServiceStartNotAllowedException). Молчать об этом
                // нельзя: нажатие выглядело бы как «ничего не произошло».
                return ex.GetType().Name + ": " + ex.Message;
            }
        }

        /// <summary>
        /// Выключить VPN. Возвращает null, если останавливать нечего или
        /// остановка запрошена, иначе причину отказа.
        ///
        /// Останавливаем через живой экземпляр, а не `StartService` с
        /// `STOP`: для уже запущенного foreground-сервиса такой intent
        /// доставляется не всегда (проверено, в logcat тишина), и кнопка
        /// «выключить» молча не работала.
        /// </summary>
        public static string StopVpnHeadless(Context context)
        {
            ZapretVpnService running = ZapretVpnService.Current;

            if (running == null) return null;

            try
            {
                running.RequestStop();
                return null;
            }
            catch (Exception ex)
            {
                return ex.GetType().Name + ": " + ex.Message;
            }
        }

        /// <summary>
        /// Попросить SystemUI перечитать состояние плитки в шторке.
        ///
        /// Зачем: пока шторка закрыта, SystemUI держит у себя последнюю
        /// картинку плитки. Если обход включили или выключили не из шторки
        /// (adb-командой, кнопкой в уведомлении), без этого вызова шторка
        /// покажет старое — «выключил, а плитка горит».
        ///
        /// Отдельная просьба к приложению: вызов нужен и там, где состояние
        /// меняется из интерфейса. Пока такого вызова нет (MainActivity не
        /// трогали), плитка всё равно показывает правду при каждом открытии
        /// шторки — за счёт OnStartListening.
        /// </summary>
        public static void RefreshTile(Context context)
        {
            if (context == null) return;

            try
            {
                ComponentName tile = new ComponentName(context,
                    Java.Lang.Class.FromType(typeof(TileService)));

                // global:: — иначе компилятор ищет Android.Service… внутри
                // нашего пространства имён AutoZapret.Android (та же ловушка,
                // что с Android.Net.Uri).
                global::Android.Service.QuickSettings.TileService.RequestListeningState(context, tile);
            }
            catch (Exception ex)
            {
                Say("плитка: состояние не обновить — " + ex.GetType().Name);
            }
        }

        private static void Say(string line)
        {
            global::Android.Util.Log.Info("AutoZapret", line);
        }    }
}
