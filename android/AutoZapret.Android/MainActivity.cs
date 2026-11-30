using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using Android.App;
using Android.Content;
using Android.Net;
using Android.OS;
using Android.Webkit;
using Android.Widget;
using AutoZapret.Android.Engine;
using Java.Interop;

namespace AutoZapret.Android
{
    /// <summary>
    /// Единственный экран Android-версии.
    ///
    /// Внутри — WebView с обычной HTML-страницей, как и на десктопе: интерфейс
    /// остаётся тем же по духу и переиспользует вёрстку/палитру, а мост между
    /// Java и JS — одна функция `azDeliver` и один метод `post`.
    ///
    /// Движок сейчас — локальный SOCKS5 с разрезом TLS-рукопожатия. Он не
    /// требует ни root, ни VPN: Telegram умеет SOCKS5 сам.
    /// </summary>
    [Activity(Label = "AutoZapret", MainLauncher = true,
              Theme = "@android:style/Theme.Material.NoActionBar")]
    public sealed partial class MainActivity : Activity
    {
        private WebView _web;
        private Socks5Proxy _proxy;
        private readonly CiadpiEngine _engine = new CiadpiEngine();
        private System.Threading.Timer _timer;

        private int _port = 1080;
        private string _technique = DesyncPreset.Split1.Id;
        private string _zapretPreset = "";
        private string _networkMode = NetworkBinding.ModeAuto;
        private int _delay;
        private bool _blockQuic = true;

        private volatile bool _busy;
        private volatile bool _checking;
        private volatile bool _tuning;

        /// <summary>
        /// Эта копия активности — владелец статических обработчиков.
        ///
        /// Нужно потому, что при смене конфигурации Android создаёт НОВУЮ
        /// активность, а старую уничтожает ПОСЛЕ того, как новая уже
        /// зарегистрировала свои обработчики. Если `OnDestroy` старой копии
        /// слепо обнулит `LogSink`/`StateChanged`/`Forward`, новая останется
        /// без журнала и без состояния — снаружи это «панель логов замолчала».
        /// Поэтому обнуляет только владелец.
        /// </summary>
        private bool _ownsStatics;

        private const int VpnRequestCode = 1001;
        private const int NotificationRequestCode = 1002;

        protected override void OnCreate(Bundle savedInstanceState)
        {
            base.OnCreate(savedInstanceState);
            LoadSettings();

            _web = new WebView(this);
            _web.Settings.JavaScriptEnabled = true;
            _web.Settings.DomStorageEnabled = true;
            _web.SetBackgroundColor(global::Android.Graphics.Color.ParseColor("#0D0F1A"));

            // file:///android_asset — единственный источник страницы, наружу
            // доступ не нужен; переходы по ссылкам запрещены
            _web.Settings.AllowFileAccess = true;
            _web.Settings.AllowContentAccess = false;
            _web.Settings.AllowFileAccessFromFileURLs = false;
            _web.Settings.AllowUniversalAccessFromFileURLs = false;
            _web.Settings.SetSupportZoom(false);

            _web.AddJavascriptInterface(new Bridge(this), "Android");

            SetContentView(_web);

            _web.LoadUrl("file:///android_asset/mobile.html");

            // Раз в секунду — свежие счётчики. UI-поток не трогаем: Deliver
            // сам переходит в него через RunOnUiThread.
            //
            // Таймер СОЗДАЁТСЯ здесь, но не запускается: его включает
            // `OnResume` и гасит `OnPause`. Раньше он тикал до `OnDestroy`,
            // то есть и в фоне — замерено на телефоне: 2–3 % одного ядра в
            // простое, при том что экрана человек не видит, и постоянная
            // работа WebView-рендерера. Счётчики в фоне никому не нужны.
            _timer = new System.Threading.Timer(delegate { PushState(); }, null,
                                                Timeout.Infinite, Timeout.Infinite);

            // Лог сервиса (VPN) показываем в том же окне, что и лог SOCKS5:
            // иначе «VPN включён» есть только в logcat, а человек видит пусто.
            ZapretVpnService.LogSink = PushLog;

            // С этого момента именно эта копия владеет статическими
            // обработчиками — и только она имеет право их обнулить в OnDestroy.
            _ownsStatics = true;

            // Сервис сам говорит, когда состояние изменилось. Без этого экран
            // показывал состояние ДО остановки: человек жмёт «выключить», а
            // кнопка остаётся включённой, потому что активность прочитала
            // состояние раньше, чем сервис успел погасить движок.
            ZapretVpnService.StateChanged = delegate
            {
                RunOnUiThread(delegate
                {
                    _busy = false;

                    PushState();
                    PushTgProxy();
                });
            };

            DescribeEnvironment();

            RequestNotificationPermission();

            // Обработчик headless-команд живёт, пока жив процесс, а не пока
            // виден экран. Иначе `adb ... VPN.ON` работает только при открытом
            // приложении: стоит экрану погаснуть, OnPause обнуляет Forward, и
            // команда отвечает «приложение закрыто» — хотя оно живо.
            CommandReceiver.Forward = delegate (string action, Intent intent)
            {
                RunOnUiThread(delegate
                {
                    if (action == CommandReceiver.ActionVpnOn) PrepareVpn();
                    else if (action == CommandReceiver.ActionVpnOff) StopVpn();
                    else if (action == CommandReceiver.ActionProxy)
                    {
                        bool enabled = intent != null && intent.GetBooleanExtra("enabled", false);

                        if (enabled) StartProxy();
                        else StopProxy();
                    }
                    else if (action == CommandReceiver.ActionTune) RunTune();

                    PushLog("headless: " + action);
                });
            };

            // Приёмник для adb-вызова любого действия моста. Нужен, чтобы
            // диагностику можно было прогнать одной командой и прочитать
            // результат в logcat, а не «нажать кнопку и посмотреть глазами».
            CommandReceiver.InvokeBridge = delegate (string json)
            {
                RunOnUiThread(delegate
                {
                    try { OnMessage(json); }
                    catch (Exception ex) { PushLog("INVOKE: " + ex.GetType().Name + ": " + ex.Message); }
                });
            };
        }

        /// <summary>
        /// Спросить разрешение на уведомления (Android 13+).
        ///
        /// Без него система ставит приложению importance=NONE, и уведомление
        /// сервиса не показывается вообще — вместе с кнопкой «Выключить».
        /// Объявления в манифесте недостаточно: с API 33 это разрешение
        /// рантаймовое. Проверено на телефоне: канал создавался, а в шторке
        /// ничего не было.
        /// </summary>
        private void RequestNotificationPermission()
        {
            try
            {
                if (Build.VERSION.SdkInt < BuildVersionCodes.Tiramisu) return;

                const string permission = "android.permission.POST_NOTIFICATIONS";

                if (CheckSelfPermission(permission) == global::Android.Content.PM.Permission.Granted) return;

                RequestPermissions(new[] { permission }, NotificationRequestCode);
            }
            catch
            {
            }
        }

        public override void OnRequestPermissionsResult(int requestCode, string[] permissions,
                                                       global::Android.Content.PM.Permission[] grantResults)
        {
            base.OnRequestPermissionsResult(requestCode, permissions, grantResults);

            if (requestCode != NotificationRequestCode) return;

            bool granted = grantResults != null && grantResults.Length > 0 &&
                           grantResults[0] == global::Android.Content.PM.Permission.Granted;

            PushLog(granted
                ? "уведомления разрешены: в шторке будет кнопка «Выключить»"
                : "уведомления запрещены: кнопка «Выключить» в шторке не появится");
        }

        // --------------------------------------------------------- состояние

        private void LoadSettings()
        {
            ISharedPreferences prefs = GetSharedPreferences("autozapret", FileCreationMode.Private);

            _port = prefs.GetInt("port", 1080);

            // Дефолт ОДИН и он же у сервиса: см. ZapretVpnService.
            //
            // Раньше здесь стоял `DesyncPreset.Split1.Id`, а сервис по умолчанию
            // брал `fake8`. Два разных дефолта — это не «мелочь»: при первом
            // запуске интерфейс показывал «Разрез 1», человек соглашался, и
            // сервис получал именно разрез. На MTS LTE разрез не пробивает ни
            // YouTube, ни Discord, а fake пробивает всё — то есть приложение
            // выглядело нерабочим ровно из-за расхождения дефолтов.
            //
            // Проверено на Nothing A015 (Android 16, MTS LTE):
            //   split1  -> example.com ок, youtube/discord таймаут
            //   fake8   -> example.com, youtube, discord, google, cdn.discord — ок
            _technique = DesyncPreset.ById(
                prefs.GetString("technique", ZapretVpnService.DefaultTechnique)).Id;

            _zapretPreset = prefs.GetString("zapret_preset", "");
            _delay = prefs.GetInt("delay", 0);
            _blockQuic = prefs.GetBoolean("block_quic", true);
        }

        private void SaveSettings()
        {
            ISharedPreferences prefs = GetSharedPreferences("autozapret", FileCreationMode.Private);

            using (ISharedPreferencesEditor editor = prefs.Edit())
            {
                editor.PutInt("port", _port);
                editor.PutString("technique", _technique);
                editor.PutString("zapret_preset", _zapretPreset);
                editor.PutString("network_mode", _networkMode);
                editor.PutInt("delay", _delay);
                editor.PutBoolean("block_quic", _blockQuic);
                editor.Apply();
            }
        }

        private void StartProxy()
        {
            if (_proxy != null && _proxy.IsRunning) return;

            _busy = true;
            PushState();

            // Прокси живёт в foreground-сервисе, а не здесь. Без сервиса
            // система считает приложение фоновым и режет трафик
            // (effective=APP_BACKGROUND) — любое соединение висит до таймаута.
            Intent intent = new Intent(this, typeof(ZapretVpnService));
            intent.SetAction(ZapretVpnService.ActionProxyStart);

            if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
                StartForegroundService(intent);
            else
                StartService(intent);

            _busy = false;
            PushState();
        }

        private static string NormalizeMode(string mode)
        {
            if (mode == NetworkBinding.ModeWifi) return NetworkBinding.ModeWifi;
            if (mode == NetworkBinding.ModeMobile) return NetworkBinding.ModeMobile;

            return NetworkBinding.ModeAuto;
        }

        /// <summary>Перенести выбранную технику в конфигурацию прокси.</summary>
        private void ApplyTechnique(Socks5Proxy proxy)
        {
            // Настройки читаем из SharedPreferences, а не из полей в памяти.
            // Иначе headless-команда SET (adb) меняет файл, но запущенный
            // прокси продолжает работать со старым значением из поля — и в
            // логе видно «фейк TTL 8» в настройках и «разрез 1» в работе.
            ISharedPreferences prefs = GetSharedPreferences("autozapret", FileCreationMode.Private);

            _port = prefs.GetInt("port", _port);
            _technique = DesyncPreset.ById(prefs.GetString("technique", _technique)).Id;
            _zapretPreset = prefs.GetString("zapret_preset", _zapretPreset);
            _networkMode = NormalizeMode(prefs.GetString("network_mode", _networkMode));
            _delay = prefs.GetInt("delay", _delay);
            _blockQuic = prefs.GetBoolean("block_quic", _blockQuic);

            proxy.Config.Port = _port;
            proxy.Config.DelayMs = _delay;
            proxy.Config.BlockQuic = _blockQuic;

            // При двух активных сетях (Wi-Fi + мобильная) маршрут выбирает
            // система, и не всегда тот, что нужен. Привязываем процесс.
            string bindResult = NetworkBinding.BindProcess(this, _networkMode);

            PushLog("сеть: " + bindResult +
                    " · доступно: " + string.Join(", ", NetworkBinding.Describe(this).ToArray()));

            // Порядок важности:
            //   1. профиль zapret, если выбран — это ЯВНЫЙ выбор человека;
            //   2. профиль, подобранный под ЭТУ сеть — только если техника
            //      явно «auto»;
            //   3. ручная техника.
            //
            // Раньше автошный профиль стоял первым и молча перекрывал выбор:
            // человек выбирал `general (EXP)`, а работал старый автоподбор —
            // снаружи «выбор не действует».
            if (!string.IsNullOrEmpty(_zapretPreset))
            {
                ZapretPreset preset = ZapretPresets.ById(this, _zapretPreset);

                if (preset != null && preset.Works)
                {
                    preset.ApplyTo(proxy.Config);
                    PushLog("техника: профиль zapret «" + preset.Describe() + "»");
                    return;
                }
            }

            if (_technique == "auto")
            {
                TuneProfile tuned = NetworkTuner.ForCurrent(this);

                if (tuned != null)
                {
                    tuned.ApplyTo(proxy.Config);
                    PushLog("техника: авто, профиль сети «" +
                            NetworkTuner.NameOf(NetworkTuner.CurrentKey(this)) + "» — " + tuned.Describe());
                    return;
                }
            }
            DesyncPreset chosen = DesyncPreset.ById(_technique);

            chosen.ApplyTo(proxy.Config);
            PushLog("техника: " + chosen.Name);
        }

        /// <summary>Поднять движок byedpi и направить в него прокси.</summary>
        private void StartEngine(Socks5Proxy proxy)
        {
            try
            {
                ISharedPreferences prefs = GetSharedPreferences("autozapret", FileCreationMode.Private);

                if (!ZapretVpnService.ShouldUseEngine(prefs, proxy.Config))
                {
                    PushLog("движок: свой");
                    return;
                }

                int enginePort = _port == 1081 ? 1082 : 1081;

                // Флаги строим из РАЗОБРАННОЙ конфигурации: профиль zapret
                // задаёт fake/позиции напрямую, а имя техники может при этом
                // остаться «Без обхода» — и движок получал пустой набор флагов.
                string args = ZapretVpnService.EngineArgsFor(proxy.Config);

                // Всегда 0.0.0.0: привязка к адресу конкретной сети ломает
                // byedpi — движок стартует и не соединяется вообще. Подробности
                // в ZapretVpnService.StartEngineIfAvailable.
                args = (args + " -I 0.0.0.0").Trim();

                string error = _engine.Start(this, enginePort, args, PushLog);

                if (error != null)
                {
                    PushLog("движок недоступен, работаю своим: " + error);
                    return;
                }

                // Проба — предупреждение, а не приговор: если техника требует
                // fake, откат на свой движок гарантирует провал, потому что
                // fake в нём невозможен.
                EngineProbe probe = EngineWorks(enginePort);

                if (probe == EngineProbe.NotResponding)
                    PushLog("ВНИМАНИЕ: движок не отвечает на SOCKS5, но оставляю его — техника требует fake");
                else if (probe == EngineProbe.NoRoute)
                    PushLog("движок отвечает, но тестовое соединение не прошло — это сеть или DPI, а не движок");
                else
                    PushLog("движок проверен: соединение проходит");

                proxy.Config.ForwardPort = enginePort;
                PushLog("обход через byedpi на 127.0.0.1:" + enginePort);
            }
            catch (Exception ex)
            {
                PushLog("движок: " + ex.GetType().Name + " — работаю своим");
            }
        }

        /// <summary>Проверка движка — общая для активности и сервиса.</summary>
        /// <summary>Чем закончилась проба движка.</summary>
        internal enum EngineProbe
        {
            /// <summary>Полный успех: SOCKS5 отвечает и тестовое соединение проходит.</summary>
            Works,

            /// <summary>
            /// Движок жив, но тестовое соединение не установилось.
            ///
            /// Это НЕ признак поломки движка: тест идёт на 1.1.1.1:443, а дойти
            /// туда может помешать сеть, DPI или ещё не поднятый туннель.
            /// Раньше оба случая сливались в один bool, и в лог попадало
            /// «проба движка не прошла» при полностью рабочем движке — а такое
            /// предупреждение приучает не читать предупреждения.
            /// </summary>
            NoRoute,

            /// <summary>Движок не отвечает: порт закрыт или рукопожатие не разобрано.</summary>
            NotResponding
        }

        internal static bool EngineWorksFor(int port)
        {
            return EngineWorks(port) == EngineProbe.Works;
        }

        /// <summary>Прочитать ровно count байт. null — соединение закрылось.</summary>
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

        /// <summary>
        /// Проверить, что движок действительно соединяется.
        ///
        /// Берём 1.1.1.1:443 — он доступен почти всегда и не зависит от
        /// блокировок. Если движок не может до него достучаться, он не годится
        /// для трафика вообще.
        /// </summary>
        private static EngineProbe EngineWorks(int port)
        {
            System.Net.Sockets.TcpClient client = null;

            try
            {
                client = new System.Net.Sockets.TcpClient();
                client.NoDelay = true;

                IAsyncResult ar = client.BeginConnect(System.Net.IPAddress.Loopback, port, null, null);

                if (!ar.AsyncWaitHandle.WaitOne(2000)) return EngineProbe.NotResponding;

                client.EndConnect(ar);

                client.ReceiveTimeout = 6000;
                client.SendTimeout = 6000;

                System.Net.Sockets.NetworkStream stream = client.GetStream();

                stream.Write(new byte[] { 5, 1, 0 }, 0, 3);

                // ReadExact, а не Read: сокет вправе вернуть один байт из двух,
                // и тогда проверка ложно решает «движок не работает». Из-за
                // этого рабочий byedpi отбрасывался и приложение уходило на
                // свой движок, где fake не работает вообще.
                byte[] hello = ReadExact(stream, 2);

                if (hello == null || hello[1] != 0) return EngineProbe.NotResponding;

                // CONNECT 1.1.1.1:443
                stream.Write(new byte[] { 5, 1, 0, 1, 1, 1, 1, 1, 0x01, 0xBB }, 0, 10);

                byte[] reply = ReadExact(stream, 10);

                // Рукопожатие разобрано — движок жив. Дальше уже вопрос сети:
                // не пустили, DPI оборвал, туннель ещё не поднят. Признавать
                // движок сломанным из-за этого нельзя.
                if (reply == null) return EngineProbe.NoRoute;

                return reply[1] == 0 ? EngineProbe.Works : EngineProbe.NoRoute;
            }
            catch
            {
                return EngineProbe.NotResponding;
            }
            finally
            {
                try { if (client != null) client.Close(); } catch { }
            }
        }

        private void StopProxy()
        {
            // Кнопка должна остаться в «Останавливаю…», пока сервис реально не
            // погасит прокси. Раньше здесь сразу снимался _busy и отправлялось
            // состояние ДО остановки: экран показывал «включено», а через
            // мгновение уже ничего не приходило. Снаружи — «не выключается».
            _busy = true;
            PushState();

            Intent intent = new Intent(this, typeof(ZapretVpnService));
            intent.SetAction(ZapretVpnService.ActionProxyStop);

            try { StartService(intent); } catch { }

            try { if (_proxy != null) _proxy.Stop(); } catch { }
            _proxy = null;

            // Страховка: если сервис почему-то не ответил (убит системой,
            // исключение при остановке), экран не должен остаться в вечном
            // «Останавливаю…».
            new Handler(Looper.MainLooper).PostDelayed(delegate
            {
                if (!_busy) return;

                _busy = false;
                PushState();
            }, 5000);
        }

        /// <summary>
        /// Остановить только прокси, не трогая VPN. Используется кнопкой
        /// «Включить обход», когда поднят VPN: иначе остановка прокси убивает
        /// сервис вместе с туннелем.
        /// </summary>
        private void StopProxyOnly()
        {
            Intent intent = new Intent(this, typeof(ZapretVpnService));
            intent.SetAction(ZapretVpnService.ActionProxyStop);

            try { StartService(intent); } catch { }
        }

        // ------------------------------------------------------------- VPN

        /// <summary>
        /// Спросить у системы разрешение VPN и запустить сервис.
        ///
        /// Разрешение выдаётся один раз на приложение; повторно диалог появится
        /// только после отзыва. Если система разрешение уже дала, Prepare
        /// возвращает null и мы стартуем сразу.
        /// </summary>
        private void PrepareVpn()
        {
            // НЕ останавливаем прокси отсюда: раньше здесь вызывался StopProxy(),
            // который отправляет PROXY_STOP в сервис, а сервис делает StopSelf
            // и убивает только что запущенный VPN. Гонка выглядела так: «VPN
            // включён» в логе, следом «прокси выключен» и «VPN выключен».
            // Сервис сам гасит прокси-режим в StartTunnel.

            Intent prepare = VpnService.Prepare(this);

            if (prepare != null)
            {
                PushLog("система спрашивает разрешение VPN…");
                StartActivityForResult(prepare, VpnRequestCode);
                return;
            }

            StartVpnService();
        }

        private void StartVpnService()
        {
            PushLog("запускаю VPN…");

            Intent intent = new Intent(this, typeof(ZapretVpnService));
            intent.SetAction(ZapretVpnService.ActionStart);

            if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
                StartForegroundService(intent);
            else
                StartService(intent);

            PushState();
        }

        private void StopVpn()
        {
            // Сначала напрямую через живой экземпляр: `StartService` для уже
            // запущенного foreground-сервиса доставляется не всегда, и тогда
            // кнопка «выключить» не делает ничего. Приём тот же, что у кнопки
            // в уведомлении (см. ZapretVpnService.RequestStop).
            ZapretVpnService live = ZapretVpnService.Current;

            if (live != null)
            {
                try
                {
                    live.RequestStop();
                    PushState();
                    return;
                }
                catch (Exception ex)
                {
                    PushLog("остановка VPN: " + ex.GetType().Name + ": " + ex.Message);
                }
            }

            Intent intent = new Intent(this, typeof(ZapretVpnService));
            intent.SetAction(ZapretVpnService.ActionStop);

            try { StartService(intent); } catch { }
            PushState();
        }

        protected override void OnResume()
        {
            base.OnResume();

            // Экран виден — счётчики нужны. Сразу один тик, чтобы после
            // возврата из фона не ждать секунду на устаревших цифрах.
            try { if (_timer != null) _timer.Change(0, 1000); } catch { }
        }

        protected override void OnPause()
        {
            base.OnPause();

            // Экран ушёл — тикать незачем. Раньше здесь было пусто, и таймер
            // молотил до `OnDestroy`: замерено 2–3 % ядра в простое и живой
            // WebView-рендерер, которого человек не видит.
            //
            // Состояние всё равно не теряется: сервис зовёт `StateChanged`,
            // а `OnResume` при возврате сразу запрашивает свежие цифры.
            try { if (_timer != null) _timer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
        }

        protected override void OnActivityResult(int requestCode, Result resultCode, Intent data)
        {
            base.OnActivityResult(requestCode, resultCode, data);

            if (requestCode != VpnRequestCode) return;

            if (resultCode == Result.Ok) StartVpnService();
            else PushLog("разрешение VPN не выдано — режим остался выключенным");

            PushState();
        }

        // ------------------------------------------------------------- мост

        /// <summary>Один метод наружу: страница присылает JSON, как и на десктопе.</summary>
        private void OnMessage(string json)
        {
            if (string.IsNullOrEmpty(json)) return;

            try
            {
                Org.Json.JSONObject msg = new Org.Json.JSONObject(json);
                string action = msg.OptString("action", "");

                switch (action)
                {
                    case "ready":
                        SendTechniques();
                        PushState();
                        SendTuneState();
                        PushTgProxy();
                        PushLog("Android-версия " + PackageManager.GetPackageInfo(PackageName, 0).VersionName);
                        break;

                    case "proxy.toggle":
                        if (msg.OptBoolean("enabled", false))
                        {
                            StartProxy();
                        }
                        else
                        {
                            // «Выключить обход» обязано гасить то, что реально
                            // работает. В VPN-режиме это туннель, а не SOCKS5:
                            // остановка одного прокси оставила бы туннель без
                            // выхода, и снаружи это «выключил, а не выключилось».
                            if (ZapretVpnService.IsRunning) StopVpn();
                            else StopProxy();
                        }
                        break;

                    case "vpn.toggle":
                        if (msg.OptBoolean("enabled", false)) PrepareVpn();
                        else StopVpn();
                        break;

                    case "proxy.state":
                        PushState();
                        break;

                    // ---- Telegram-прокси
                    //
                    // Управляется через тот же сервис, что и обход: прокси
                    // живёт там, иначе система прибьёт его как фоновый.
                    case "tgproxy.toggle":
                        {
                            bool enable = msg.OptBoolean("enabled", false);

                            ISharedPreferences prefs = GetSharedPreferences("autozapret", FileCreationMode.Private);
                            ISharedPreferencesEditor editor = prefs.Edit();
                            editor.PutBoolean("tg_proxy_enabled", enable);
                            editor.Apply();

                            Intent service = new Intent(this, typeof(ZapretVpnService));
                            service.SetAction(enable ? ZapretVpnService.ActionTgProxyStart
                                                     : ZapretVpnService.ActionTgProxyStop);

                            try
                            {
                                if (enable && Build.VERSION.SdkInt >= BuildVersionCodes.O)
                                    StartForegroundService(service);
                                else
                                    StartService(service);
                            }
                            catch (Exception ex)
                            {
                                PushLog("Telegram-прокси: " + ex.GetType().Name + ": " + ex.Message);
                            }

                            // Состояние придёт от сервиса; но если сервис не
                            // поднялся, экран должен выйти из «Включаю…» —
                            // поэтому отдаём сразу и ещё раз через паузу.
                            PushTgProxy();

                            new Handler(Looper.MainLooper).PostDelayed(
                                delegate { PushTgProxy(); }, 2500);

                            break;
                        }

                    case "tgproxy.state":
                        PushTgProxy();
                        break;

                    case "tgproxy.open":
                        {
                            string link = TgProxyHost.BuildLink(this);

                            try
                            {
                                // global:: — потому что `Android` в этом файле
                                // может означать и пространство имён проекта
                                // (`AutoZapret.Android`), и платформу. Без
                                // префикса компилятор ищет `AutoZapret.Android.Net`.
                                StartActivity(new Intent(Intent.ActionView,
                                    global::Android.Net.Uri.Parse(link)));
                            }
                            catch (Exception ex)
                            {
                                PushLog("не удалось открыть Telegram: " + ex.Message);
                            }

                            break;
                        }

                    case "tgproxy.copy":
                        {
                            string link = TgProxyHost.BuildLink(this);

                            try
                            {
                                ClipboardManager clipboard =
                                    (ClipboardManager)GetSystemService(ClipboardService);
                                clipboard.PrimaryClip = ClipData.NewPlainText("Telegram-прокси", link);
                                PushLog("ссылка скопирована");
                            }
                            catch (Exception ex)
                            {
                                PushLog("не удалось скопировать: " + ex.Message);
                            }

                            break;
                        }

                    case "settings.set":
                        {
                            int port = msg.OptInt("port", _port);
                            string technique = msg.OptString("technique", _technique);
                            string zapret = msg.OptString("zapretPreset", _zapretPreset);
                            int delay = msg.OptInt("delay", _delay);
                            bool blockQuic = msg.OptBoolean("blockQuic", _blockQuic);
                            string networkMode = NormalizeMode(msg.OptString("networkMode", _networkMode));

                            if (port < 1024 || port > 65535) port = 1080;
                            if (delay < 0) delay = 0;

                            technique = DesyncPreset.ById(technique).Id;

                            // Техника и профиль zapret — взаимоисключающие.
                            //
                            // Раньше они жили рядом, и профиль молча выигрывал:
                            // в настройках было «Фейк + TTL 8», а работал
                            // general-alt12 из выпадающего списка zapret.
                            // Снаружи это выглядело как «обход не работает» и
                            // «выбор не действует». Теперь выбор одного сбрасывает
                            // другое, и в конфигурации всегда ровно один источник.
                            bool techniqueChanged = technique != _technique;
                            bool zapretChanged = (zapret ?? "") != _zapretPreset;

                            if (zapretChanged && !string.IsNullOrEmpty(zapret))
                            {
                                technique = DesyncPreset.Off.Id;
                                techniqueChanged = technique != _technique;
                            }
                            else if (techniqueChanged)
                            {
                                zapret = "";
                                zapretChanged = true;
                            }

                            bool changed = port != _port || techniqueChanged || zapretChanged ||
                                           networkMode != _networkMode ||
                                           delay != _delay || blockQuic != _blockQuic;

                            _port = port;
                            _technique = technique;
                            _zapretPreset = zapret ?? "";
                            _networkMode = networkMode;
                            _delay = delay;
                            _blockQuic = blockQuic;
                            SaveSettings();

                            // Настройки применяются к новому запуску: менять
                            // разрез на ходу — значит мешать уже открытым
                            // соединениям.
                            if (changed && ZapretVpnService.IsRunning)
                                PushLog("настройки сохранены: перезапустите VPN, чтобы применить");
                            else if (changed && _proxy != null && _proxy.IsRunning)
                                PushLog("настройки сохранены: перезапустите обход, чтобы применить");
                            else if (changed)
                                PushLog("техника: " + DesyncPreset.ById(_technique).Name +
                                        ", порт " + _port +
                                        (_delay > 0 ? ", пауза " + _delay + " мс" : "") +
                                        (_blockQuic ? ", QUIC закрыт" : ""));

                            break;
                        }

                    case "check.run":
                        RunBlockCheck();
                        break;

                    case "tune.run":
                        RunTune();
                        break;

                    case "tune.list":
                        SendTuneState();
                        break;

                    case "tune.auto":
                        {
                            bool enabled = msg.OptBoolean("enabled", NetworkTuner.AutoApplyEnabled(this));

                            NetworkTuner.SetAutoApply(this, enabled);
                            PushLog("автопрофиль: " + (enabled ? "включён" : "выключен"));
                            SendTuneState();

                            break;
                        }

                    case "bundle.share":
                        ShareSupportBundle();
                        break;

                    case "bundle.log":
                        {
                            // Голова списка техник для headless-режима.
                            //
                            // В ФОНОВОМ потоке. `AppInfo.Describe()` внутри зовёт
                            // `DnsState()` → 3 × `Dns.GetHostAddresses` + 3 ×
                            // `Doh.Resolve`, а у DoH таймаут 4 с на соединение и
                            // 4 с на чтение. На главном потоке это до 20+ секунд
                            // заморозки: человек нажал «сводка для отчёта» и
                            // получил ANR (замерено: ANR был, 26.11 21:26,
                            // `Input dispatching timed out`).
                            Thread worker = new Thread(delegate ()
                            {
                                try
                                {
                                    StringBuilder sb = new StringBuilder();
                                    sb.AppendLine("--- сводка для отчёта ---");
                                    sb.Append(AppInfo.Describe());

                                    RunOnUiThread(delegate { PushLog(sb.ToString()); });
                                }
                                catch (Exception ex)
                                {
                                    string text = "сводка: " + ex.GetType().Name + ": " + ex.Message;
                                    RunOnUiThread(delegate { PushLog(text); });
                                }
                            });

                            worker.IsBackground = true;
                            worker.Name = "bundle-log";
                            worker.Start();

                            break;
                        }

                    case "apps.list":
                        SendApps();
                        break;

                    case "apps.mode":
                        {
                            string mode = msg.OptString("mode", AppSelection.ModeAll);

                            AppSelection.Save(this, mode, AppSelection.LoadApps(this));
                            PushState();

                            PushLog("режим приложений: " + ModeLabel(mode) +
                                    (ZapretVpnService.IsRunning ? " — перезапустите VPN" : ""));

                            break;
                        }

                    case "apps.toggle":
                        {
                            string package = msg.OptString("package", "");
                            if (package.Length == 0) break;

                            System.Collections.Generic.HashSet<string> selected = AppSelection.LoadApps(this);

                            if (selected.Contains(package)) selected.Remove(package);
                            else selected.Add(package);

                            AppSelection.Save(this, AppSelection.LoadMode(this), selected);
                            PushState();

                            break;
                        }

                    default:
                        // Расширения живут в отдельных файлах (Diag/*Bridge.cs),
                        // чтобы новая диагностика не правила этот switch.
                        // Пока обработчика нет — честное «не поддерживается»,
                        // а не тишина.
                        if (Diag.DiagBridge.TryHandle(this, action, msg)) break;

                        PushLog("не поддерживается на Android: " + action);
                        break;
                }
            }
            catch (Exception ex)
            {
                PushLog("ОШИБКА разбора сообщения: " + ex.Message);
            }
        }

        // -------------------------------------------------------- отправка в JS

        /// <summary>Список установленных приложений плюс текущий выбор — для экрана.</summary>
        private void SendApps()
        {
            Org.Json.JSONArray items = new Org.Json.JSONArray();
            System.Collections.Generic.HashSet<string> selected = AppSelection.LoadApps(this);

            foreach (AppEntry entry in AppSelection.Installed(this))
            {
                Org.Json.JSONObject item = new Org.Json.JSONObject();
                item.Put("package", entry.Package);
                item.Put("label", entry.Label);
                item.Put("on", selected.Contains(entry.Package));

                items.Put(item);
            }

            Org.Json.JSONObject msg = new Org.Json.JSONObject();
            msg.Put("type", "apps");
            msg.Put("mode", AppSelection.LoadMode(this));
            msg.Put("items", items);

            Deliver(msg.ToString());
        }

        private static string ModeLabel(string mode)
        {
            if (mode == AppSelection.ModeOnly) return "только выбранные";
            if (mode == AppSelection.ModeExcept) return "все, кроме выбранных";
            return "весь телефон";
        }

        /// <summary>Список техник — из движка, а не из разметки.</summary>
        private void SendTechniques()
        {
            Org.Json.JSONArray items = new Org.Json.JSONArray();

            foreach (DesyncPreset preset in DesyncPreset.All)
            {
                Org.Json.JSONObject item = new Org.Json.JSONObject();
                item.Put("id", preset.Id);
                item.Put("name", preset.Name);
                item.Put("hint", preset.Hint);

                items.Put(item);
            }

            Org.Json.JSONObject msg = new Org.Json.JSONObject();
            msg.Put("type", "techniques");
            msg.Put("items", items);

            Deliver(msg.ToString());

            // Профили zapret — отдельным списком: это не наши пресеты, а
            // переведённые стратегии winws. Смешивать их в один список нельзя:
            // у них разная природа, и человек должен видеть, откуда что.
            Org.Json.JSONArray zapret = new Org.Json.JSONArray();

            foreach (ZapretPreset preset in ZapretPresets.All(this))
            {
                Org.Json.JSONObject item = new Org.Json.JSONObject();
                item.Put("id", preset.Id);
                item.Put("name", preset.Name);
                item.Put("source", preset.Source);
                item.Put("note", preset.Note);
                item.Put("works", preset.Works);
                item.Put("reason", preset.Unsupported);
                item.Put("describe", preset.Describe());

                zapret.Put(item);
            }

            Org.Json.JSONObject zmsg = new Org.Json.JSONObject();
            zmsg.Put("type", "zapret-presets");
            zmsg.Put("items", zapret);

            Deliver(zmsg.ToString());
        }

        /// <summary>
        /// Прогнать тест «обрыв на 16–20 КБ» в фоне и отдать результат в UI.
        ///
        /// В фоновом потоке, потому что проба идёт секунды: если делать её в
        /// UI-потоке, кнопка «проверить» замирает и выглядит как зависание.
        /// </summary>
        private void RunBlockCheck()
        {
            if (_checking) return;

            _checking = true;
            PushLog("проверка блокировки: 6 провайдеров, до 40 КБ на соединение…");

            ThreadPool.QueueUserWorkItem(delegate
            {
                List<BlockCheckResult> results;

                try
                {
                    results = BlockCheck.ProbeAll(BlockCheck.Targets(), 6000, 4);
                }
                catch (Exception ex)
                {
                    _checking = false;

                    PushLog("проверка не удалась: " + ex.GetType().Name + ": " + ex.Message);
                    SendCheckError(ex.Message);

                    return;
                }

                _checking = false;

                string verdict = BlockCheck.Verdict(results);

                PushLog("проверка: " + verdict);

                SendCheck(results, verdict);
            });
        }

        private void SendCheck(List<BlockCheckResult> results, string verdict)
        {
            Org.Json.JSONArray items = new Org.Json.JSONArray();

            foreach (BlockCheckResult r in results)
            {
                Org.Json.JSONObject item = new Org.Json.JSONObject();
                item.Put("provider", r.Provider);
                item.Put("ip", r.Ip);
                item.Put("bytes", r.BytesSent);
                item.Put("survived", r.Survived);
                item.Put("blocked", r.LooksBlocked);
                item.Put("detail", r.Short());

                items.Put(item);
            }

            Org.Json.JSONObject msg = new Org.Json.JSONObject();
            msg.Put("type", "check");
            msg.Put("verdict", verdict);
            msg.Put("items", items);

            Deliver(msg.ToString());
        }

        private void SendCheckError(string error)
        {
            Org.Json.JSONObject msg = new Org.Json.JSONObject();
            msg.Put("type", "check");
            msg.Put("verdict", "ошибка: " + error);
            msg.Put("items", new Org.Json.JSONArray());

            Deliver(msg.ToString());
        }

        /// <summary>
        /// Заполнить сведения об устройстве и сети — они попадут в архив
        /// поддержки. Собираем при старте, а сеть — ещё и по запросу: она
        /// меняется (Wi-Fi, мобильная, VPN).
        /// </summary>
        private void DescribeEnvironment()
        {
            try
            {
                AppInfo.Version = PackageManager.GetPackageInfo(PackageName, 0).VersionName;
                AppInfo.AndroidVersion = Build.VERSION.Release;
                AppInfo.Sdk = (int)Build.VERSION.SdkInt;
                AppInfo.Device = Build.Device;
                AppInfo.Model = Build.Model;
                AppInfo.Abi = Build.SupportedAbis != null && Build.SupportedAbis.Count > 0
                    ? Build.SupportedAbis[0]
                    : "?";
            }
            catch { }

            AppInfo.Settings = delegate
            {
                return "техника: " + DesyncPreset.ById(_technique).Name + " (" + _technique + ")" +
                       "\nпорт SOCKS5: " + _port +
                       "\nпауза: " + _delay + " мс" +
                       "\nQUIC: " + (_blockQuic ? "закрыт" : "открыт") +
                       "\nрежим приложений: " + AppSelection.LoadMode(this) +
                       "\nвыбрано приложений: " + AppSelection.LoadApps(this).Count +
                       "\nVPN: " + (ZapretVpnService.IsRunning ? "включён" : "выключен");
            };

            AppInfo.Network = delegate { return DescribeNetwork(); };
            AppInfo.DnsState = delegate { return DescribeDns(); };
        }

        private string DescribeNetwork()
        {
            try
            {
                global::Android.Net.ConnectivityManager manager =
                    GetSystemService(ConnectivityService) as global::Android.Net.ConnectivityManager;

                if (manager == null) return "нет доступа к сведениям о сети";

                global::Android.Net.Network network = manager.ActiveNetwork;

                if (network == null) return "активной сети нет";

                global::Android.Net.NetworkCapabilities caps = manager.GetNetworkCapabilities(network);
                global::Android.Net.LinkProperties props = manager.GetLinkProperties(network);

                string transport = "?";

                if (caps != null)
                {
                    if (caps.HasTransport(global::Android.Net.TransportType.Wifi)) transport = "Wi-Fi";
                    else if (caps.HasTransport(global::Android.Net.TransportType.Cellular)) transport = "мобильная";
                    else if (caps.HasTransport(global::Android.Net.TransportType.Ethernet)) transport = "Ethernet";
                }

                string addresses = "";

                if (props != null)
                {
                    foreach (global::Android.Net.LinkAddress link in props.LinkAddresses)
                    {
                        if (link == null || link.Address == null) continue;
                        if (addresses.Length > 0) addresses += ", ";
                        addresses += link.Address.HostAddress;
                    }
                }

                return "тип: " + transport +
                       "\nадреса: " + (addresses.Length > 0 ? addresses : "нет") +
                       "\nIPv6 в сети: " + (HasGlobalIPv6(props) ? "есть" : "нет");
            }
            catch (Exception ex)
            {
                return "ошибка чтения сети: " + ex.GetType().Name;
            }
        }

        /// <summary>Есть ли у активной сети глобальный IPv6 (тот же критерий, что в сервисе).</summary>
        private static bool HasGlobalIPv6(global::Android.Net.LinkProperties props)
        {
            if (props == null) return false;

            try
            {
                foreach (global::Android.Net.LinkAddress link in props.LinkAddresses)
                {
                    Java.Net.InetAddress address = link == null ? null : link.Address;

                    if (address == null) continue;

                    byte[] raw = address.GetAddress();

                    if (raw == null || raw.Length != 16) continue;
                    if (raw[0] == 0xFE && (raw[1] & 0xC0) == 0x80) continue;   // fe80::/10
                    if ((raw[0] & 0xFE) == 0xFC) continue;                      // fc00::/7

                    return true;
                }
            }
            catch { }

            return false;
        }

        /// <summary>
        /// Что отдаёт системный DNS по нашим «показательным» именам.
        ///
        /// Это самая важная строка отчёта: если тут 198.18.x.x, значит у
        /// человека подлог DNS, и «не работает YouTube» — не про наш обход.
        /// </summary>
        private string DescribeDns()        {
            StringBuilder text = new StringBuilder();

            string[] hosts = { "www.youtube.com", "discord.com", "twitch.tv" };

            foreach (string host in hosts)
            {
                try
                {
                    System.Net.IPAddress[] system = System.Net.Dns.GetHostAddresses(host);

                    string systemText = system != null && system.Length > 0
                        ? system[0].ToString()
                        : "нет";

                    if (Doh.HasPoison(system)) systemText += " (ПОДЛОГ)";

                    List<System.Net.IPAddress> ours = Doh.Resolve(host);

                    string ourText = ours.Count > 0 ? ours[0].ToString() : "нет";

                    text.AppendLine(host + ": системный " + systemText + ", через DoH " + ourText);
                }
                catch (Exception ex)
                {
                    text.AppendLine(host + ": ошибка " + ex.GetType().Name);
                }
            }

            text.AppendLine("DoH: " + (Doh.LastServer.Length > 0 ? Doh.LastServer : "не использовался") +
                            ", в кэше " + Doh.CachedCount + " имён");

            return text.ToString();
        }

        /// <summary>
        /// Собрать ZIP для поддержки и открыть системный «поделиться».
        ///
        /// Именно «поделиться», а не «сохранить»: человек должен иметь
        /// возможность сразу отправить файл в мессенджер, не ища его в
        /// файловом менеджере.
        /// </summary>
        private void ShareSupportBundle()
        {
            PushLog("собираю архив для поддержки…");

            ThreadPool.QueueUserWorkItem(delegate
            {
                string path = null;
                string error = null;

                try
                {
                    string dir = GetExternalFilesDir(null) != null
                        ? GetExternalFilesDir(null).AbsolutePath
                        : FilesDir.AbsolutePath;

                    path = SupportBundle.Build(dir, delegate (string line) { PushLog(line); });
                }
                catch (Exception ex)
                {
                    error = ex.GetType().Name + ": " + ex.Message;
                }

                if (path == null)
                {
                    PushLog("архив не собрался: " + (error ?? "неизвестная причина"));
                    SendBundle(null, null);
                    return;
                }

                long size = 0;

                try { size = new System.IO.FileInfo(path).Length; } catch { }

                PushLog("архив готов: " + path + " (" + (size / 1024) + " КБ)");

                SendBundle(path, null);
            });
        }

        private void SendBundle(string path, string error)
        {
            Org.Json.JSONObject msg = new Org.Json.JSONObject();
            msg.Put("type", "bundle");
            msg.Put("path", path ?? "");
            msg.Put("error", error ?? "");

            Deliver(msg.ToString());

            if (string.IsNullOrEmpty(path)) return;

            // Открываем системное «поделиться» — человек должен сразу отправить
            // файл в мессенджер, а не искать его в файловом менеджере.
            RunOnUiThread(delegate { ShareFile(path); });
        }

        private void ShareFile(string path)
        {
            try
            {
                // FileProvider требует AndroidX, а сторонние библиотеки у нас
                // запрещены. MediaStore есть в системе с API 29 (наш минимум):
                // кладём файл в «Загрузки» и делимся его content:// адресом.
                global::Android.Net.Uri uri = CopyToDownloads(path);

                if (uri == null)
                {
                    PushLog("файл готов, но положить в «Загрузки» не вышло: " + path);
                    return;
                }

                Intent share = new Intent(Intent.ActionSend);
                share.SetType("application/zip");
                share.PutExtra(Intent.ExtraStream, uri);
                share.PutExtra(Intent.ExtraSubject, "AutoZapret — лог для поддержки");
                share.AddFlags(ActivityFlags.GrantReadUriPermission);

                StartActivity(Intent.CreateChooser(share, "Отправить архив"));
            }
            catch (Exception ex)
            {
                PushLog("поделиться не вышло: " + ex.GetType().Name + " — файл лежит: " + path);
            }
        }

        /// <summary>Положить ZIP в общие «Загрузки» и вернуть content:// адрес.</summary>
        private global::Android.Net.Uri CopyToDownloads(string path)
        {
            try
            {
                global::Android.Content.ContentValues values = new global::Android.Content.ContentValues();

                string name = System.IO.Path.GetFileName(path);

                values.Put(global::Android.Provider.MediaStore.IMediaColumns.DisplayName, name);
                values.Put(global::Android.Provider.MediaStore.IMediaColumns.MimeType, "application/zip");
                values.Put(global::Android.Provider.MediaStore.IMediaColumns.RelativePath,
                           global::Android.OS.Environment.DirectoryDownloads + "/AutoZapret");

                global::Android.Net.Uri collection =
                    global::Android.Provider.MediaStore.Downloads.GetContentUri(
                        global::Android.Provider.MediaStore.VolumeExternalPrimary);

                global::Android.Net.Uri uri = ContentResolver.Insert(collection, values);

                if (uri == null) return null;

                using (System.IO.Stream input = System.IO.File.OpenRead(path))
                using (System.IO.Stream output = ContentResolver.OpenOutputStream(uri))
                {
                    if (output == null) return null;

                    input.CopyTo(output);
                }

                return uri;
            }
            catch (Exception ex)
            {
                PushLog("MediaStore: " + ex.GetType().Name + ": " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// Подобрать технику под текущую сеть.
        ///
        /// В фоне: перебор занимает до минуты (14 кандидатов × до 3,5 с), и
        /// делать это в UI-потоке нельзя — кнопка замрёт и всё выглядит как
        /// поломка.
        /// </summary>
        private void RunTune()
        {
            // Ранний выход обязан ОТВЕТИТЬ, а не промолчать.
            //
            // Если предыдущий перебор не дошёл до `_tuning = false` (процесс
            // приостановили, `NetworkTuner.Tune` завис), повторное нажатие
            // раньше выходило молча: кнопка уже была серая из JS, ответа нет,
            // и человек видел мёртвую кнопку до перезапуска приложения —
            // при этом перебора не шло. Это ровно грабля «ранний return в
            // фоновой операции» из AGENTS.md.
            if (_tuning)
            {
                PushLog("подбор: уже идёт — дождитесь окончания");
                SendTune(null, "перебор уже идёт, дождитесь окончания");
                return;
            }

            _tuning = true;

            PushLog("подбор профиля: перебираю техники под текущую сеть…");

            ThreadPool.QueueUserWorkItem(delegate
            {
                TuneOutcome outcome = null;
                Exception failure = null;

                try
                {
                    outcome = NetworkTuner.Tune(this, delegate (string line) { PushLog(line); });
                }
                catch (Exception ex)
                {
                    failure = ex;
                }

                _tuning = false;

                if (failure != null)
                {
                    PushLog("подбор не удался: " + failure.GetType().Name + ": " + failure.Message);
                    SendTune(null, "ошибка: " + failure.Message);
                    return;
                }

                PushLog("подбор: " + outcome.Detail);

                SendTune(outcome, outcome.Detail);
            });
        }

        private void SendTune(TuneOutcome outcome, string detail)
        {
            Org.Json.JSONObject msg = new Org.Json.JSONObject();
            msg.Put("type", "tune");
            msg.Put("detail", detail ?? "");
            msg.Put("ok", outcome != null && outcome.Ok);

            Org.Json.JSONArray rows = new Org.Json.JSONArray();

            if (outcome != null)
            {
                foreach (string row in outcome.Rows) rows.Put(row);
            }

            msg.Put("rows", rows);

            Deliver(msg.ToString());

            SendTuneState();
        }

        /// <summary>Что уже подобрано для каждой сети — для карточки в интерфейсе.</summary>
        private void SendTuneState()
        {
            Org.Json.JSONObject msg = new Org.Json.JSONObject();
            msg.Put("type", "tune-state");
            msg.Put("current", NetworkTuner.CurrentKey(this));
            msg.Put("currentName", NetworkTuner.NameOf(NetworkTuner.CurrentKey(this)));
            msg.Put("auto", NetworkTuner.AutoApplyEnabled(this));

            Org.Json.JSONArray networks = new Org.Json.JSONArray();

            foreach (string key in new[] { "wifi", "mobile" })
            {
                TuneProfile profile = NetworkTuner.Load(this, key);

                Org.Json.JSONObject item = new Org.Json.JSONObject();
                item.Put("key", key);
                item.Put("name", NetworkTuner.NameOf(key));
                item.Put("profile", profile == null ? "" : profile.Describe());
                item.Put("at", NetworkTuner.LoadedAt(this, key));

                networks.Put(item);
            }

            msg.Put("networks", networks);

            Deliver(msg.ToString());
        }

        /// <summary>
        /// Состояние Telegram-прокси для экрана: работает ли, порт и ссылка.
        ///
        /// Ссылку отдаём только когда прокси запущен: мёртвая ссылка в
        /// Telegram даёт «соединение…» до таймаута, и человек решает, что
        /// сломан Telegram, а не прокси.
        /// </summary>
        private void PushTgProxy()
        {
            Org.Json.JSONObject state = new Org.Json.JSONObject();

            bool running = TgProxyHost.IsRunning;

            state.Put("type", "tgproxy");
            state.Put("running", running);
            state.Put("port", running ? TgProxyHost.Port : 0);
            state.Put("link", running ? TgProxyHost.BuildLink(this) : "");

            // Через обход или напрямую — видно в состоянии, потому что это
            // ровно та разница, из-за которой на телефоне не работало.
            state.Put("viaSocks", ZapretVpnService.IsRunning);

            string error = TgProxyHost.LastError;
            state.Put("error", error ?? "");

            Deliver(state.ToString());
        }

        private void PushState()
        {
            Socks5Proxy active = _proxy != null && _proxy.IsRunning ? _proxy : ZapretVpnService.Running;

            bool running = active != null;
            bool vpn = ZapretVpnService.IsRunning;

            Org.Json.JSONObject state = new Org.Json.JSONObject();
            state.Put("type", "state");
            state.Put("running", running);
            state.Put("vpn", vpn);
            state.Put("busy", _busy);
            state.Put("port", _port);
            state.Put("technique", _technique);
            state.Put("zapretPreset", _zapretPreset);
            state.Put("networkMode", _networkMode);
            state.Put("delay", _delay);
            state.Put("blockQuic", _blockQuic);
            state.Put("appMode", AppSelection.LoadMode(this));

            if (running)
            {
                state.Put("connections", active.Connections);
                state.Put("active", active.Active);
                state.Put("bytesUp", active.BytesUp);
                state.Put("bytesDown", active.BytesDown);
            }

            Deliver(state.ToString());
        }

        private void PushLog(string line)
        {
            if (string.IsNullOrEmpty(line)) return;

            // В кольцевой буфер: он уйдёт в архив поддержки. Без этого в ZIP
            // остался бы только logcat, который обычному приложению недоступен.
            AppLog.Add(line);

            // И в logcat тоже. Раньше строка уходила только в WebView, из-за
            // чего при разборе с adb было видно сообщения сервиса, но НЕ
            // сообщения прокси — а именно там причина отказа. Полчаса
            // диагностики ушли на то, чтобы понять: логов просто нет.
            global::Android.Util.Log.Info("AutoZapret", line);

            Org.Json.JSONObject msg = new Org.Json.JSONObject();
            msg.Put("type", "log");
            msg.Put("line", line);

            Deliver(msg.ToString());
        }

        private void Deliver(string json)
        {
            if (_web == null) return;

            string quoted = Org.Json.JSONObject.Quote(json);
            string script = "(window.azDeliver && window.azDeliver(" + quoted + "))";

            RunOnUiThread(delegate
            {
                try { _web.EvaluateJavascript(script, null); } catch { }
            });
        }

        // ------------------------------------------------- точки расширения
        //
        // Мосты в Diag/*Bridge.cs живут отдельными файлами: у них своя
        // диагностика, свои проверки и свой владелец. Общий switch в OnMessage
        // они не правят — иначе каждый новый экран давал бы конфликт в одном
        // файле на 68 КБ, и правки терялись бы при слиянии.
        //
        // Эти две обёртки — единственное, что им нужно от активности: отдать
        // строку в журнал и отдать объект на экран.

        /// <summary>Строка в журнал (кольцевой буфер + logcat + экран).</summary>
        internal void EmitLog(string line)
        {
            PushLog(line);
        }

        /// <summary>Сообщение на экран — тем же путём, что и остальные.</summary>
        internal void EmitMessage(Org.Json.JSONObject msg)
        {
            if (msg == null) return;

            Deliver(msg.ToString());
        }

        /// <summary>
        /// Ответ на запрос: `type` = action + ".result", плюс поля из payload.
        ///
        /// Отдельный помощник, потому что терминальное сообщение обязательно:
        /// если обработчик выйдет, не отправив его, кнопка в интерфейсе
        /// останется в «…» навсегда — и это выглядит как «программа зависла».
        /// </summary>
        internal void EmitResult(string action, Org.Json.JSONObject payload)
        {
            Org.Json.JSONObject msg = payload ?? new Org.Json.JSONObject();
            msg.Put("type", action + ".result");

            Deliver(msg.ToString());
        }

        // ----------------------------------------------------------- жизненный цикл

        protected override void OnDestroy()
        {
            // Снимаем ВСЁ, что держит статическую ссылку на эту активность.
            //
            // Раньше здесь обнулялись только два поля из четырёх, и
            // `CommandReceiver.Forward` продолжал указывать на уничтоженную
            // активность. После поворота экрана (или перезапуска из-за смены
            // конфигурации) `adb ... VPN.ON` попадал в мёртвый объект:
            // `RunOnUiThread` выполнялся, `PrepareVpn()` звал
            // `StartActivityForResult` на destroyed activity, исключение никем
            // не ловилось — и это необработанное исключение на главном потоке,
            // то есть FATAL EXCEPTION, а не просто «команда не сработала».
            //
            // Обнуляем ТОЛЬКО если владелец — мы. При схеме relaunch (на
            // телефоне она и идёт: три «Android-версия» в одном процессе)
            // новая копия уже могла поставить свои обработчики, и затирать их
            // нельзя — иначе панель логов и состояние кнопок замолкают.
            if (_ownsStatics)
            {
                ZapretVpnService.LogSink = null;
                ZapretVpnService.StateChanged = null;
                CommandReceiver.Forward = null;
                CommandReceiver.InvokeBridge = null;
            }

            try { if (_timer != null) _timer.Dispose(); } catch { }
            try { if (_proxy != null) _proxy.Dispose(); } catch { }

            base.OnDestroy();
        }

        /// <summary>Объект, который видит JavaScript как `window.Android`.</summary>
        private sealed class Bridge : Java.Lang.Object
        {
            private readonly WeakReference<MainActivity> _owner;

            public Bridge(MainActivity owner)
            {
                _owner = new WeakReference<MainActivity>(owner);
            }

            [JavascriptInterface]
            [Export("post")]
            public void Post(string json)
            {
                MainActivity owner;

                if (_owner.TryGetTarget(out owner))
                    owner.OnMessage(json);
            }
        }
    }
}