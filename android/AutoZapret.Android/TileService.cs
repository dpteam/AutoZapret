using System;
using Android.App;
using Android.Content;
using Android.Graphics.Drawables;
using Android.Net;
using Android.OS;
using Android.Service.QuickSettings;
using Android.Widget;

namespace AutoZapret.Android
{
    /// <summary>
    /// Плитка в шторке: включить и выключить обход одним касанием, не открывая
    /// приложение.
    ///
    /// Почему отдельный сервис, а не «кнопка в активности». Шторка живёт в
    /// другом процессе (SystemUI) и общается с нами только через
    /// `TileService`. Активности в этот момент может не быть вовсе — человек
    /// как раз и хочет не открывать её.
    ///
    /// Состояние берём из ЖИВОГО сервиса (`ZapretVpnService.IsRunning`), а не
    /// из собственной догадки вроде «я же сам её включал». Догадка расходится
    /// с правдой в трёх случаях из трёх: обход выключили кнопкой в уведомлении,
    /// сервис упал, или система убила процесс. Плитка, которая показывает
    /// «включено» при выключенном обходе, хуже отсутствия плитки: по ней
    /// человек решает, что защита есть.
    ///
    /// Запуск и остановку НЕ дублируем: оба действия живут в
    /// `CommandReceiver.StartVpnHeadless` / `StopVpnHeadless` — тот же путь,
    /// которым пользуются adb-команда и кнопка «Выключить» в уведомлении.
    /// </summary>
    [Service(Exported = true,
             Permission = "android.permission.BIND_QUICK_SETTINGS_TILE",
             Label = "Обход",
             Icon = "@drawable/ic_stat_shield")]
    [IntentFilter(new[] { ActionTile })]
    [MetaData(ToggleableTile, Value = "true")]
    public sealed class TileService : global::Android.Service.QuickSettings.TileService
    {
        /// <summary>Действие, по которому SystemUI находит плитку.</summary>
        public const string ActionTile = "android.service.quicksettings.action.QS_TILE";

        /// <summary>
        /// Признак «плитка переключает состояние», а не открывает приложение.
        ///
        /// Без него SystemUI считает плитку кнопкой запуска: в режиме
        /// специальных возможностей она объявляется как «нажмите, чтобы
        /// открыть», а не как переключатель «вкл/выкл». Состояние при этом
        /// всё равно приходит из `Tile.State`, но человек с TalkBack слышит
        /// неправду о том, что произойдёт.
        ///
        /// `META_DATA_ACTIVE_TILE` намеренно НЕ ставим. По документации он
        /// означает «плитка сама следит за состоянием в своём процессе, и
        /// система привяжется к ней только по нажатию». Это было бы верно,
        /// если бы приложение умело проталкивать изменения
        /// (`RequestListeningState`) в момент включения обхода из интерфейса.
        /// Пока такого вызова нет (см. отчёт), активный режим означал бы
        /// «система не перечитывает состояние» — то есть ровно устаревшую
        /// плитку. Обычный режим заставляет SystemUI привязываться к сервису,
        /// когда шторка открыта, и тогда `OnStartListening` каждый раз читает
        /// настоящее состояние.
        /// </summary>
        public const string ToggleableTile = "android.service.quicksettings.TOGGLEABLE_TILE";

        /// <summary>
        /// Как часто перечитывать состояние, пока шторка открыта.
        ///
        /// Нужно на время переключения: старт и остановка асинхронные, и
        /// мгновенное обновление покажет ещё старое состояние. Полторы
        /// секунды — это дешево (плитка видна считанные секунды) и достаточно,
        /// чтобы «включаю…» сменилось на «включено» на глазах.
        /// </summary>
        private const int TickMs = 1500;

        /// <summary>
        /// Сколько ждать, прежде чем считать, что запуск не удался.
        ///
        /// Иначе плитка навсегда осталась бы в «включаю…»: сервис мог не
        /// подняться (нет разрешения, система запретила foreground-старт), и
        /// признак «занято» никто бы не снял.
        /// </summary>
        private const int StartGraceMs = 6000;

        private const string LabelName = "Обход";
        private const string LabelBusy = "Включаю…";
        private const string LabelConsent = "Разрешить VPN";

        private Handler _handler;
        private Icon _icon;

        /// <summary>Шторка открыта и SystemUI слушает плитку — только тогда есть смысл обновлять.</summary>
        private bool _listening;

        /// <summary>Система ещё не спрашивала согласие на VPN (или его отозвали).</summary>
        private bool _needsConsent;

        /// <summary>Момент (ElapsedRealtime), до которого ждём подъёма сервиса.</summary>
        private long _pendingUntil;

        private Handler TickHandler
        {
            get
            {
                if (_handler == null)
                {
                    // CreateAsync, а не `new Handler(...)`: конструктор с Looper
                    // объявлен устаревшим, а поведение нам нужно ровно то же.
                    _handler = Handler.CreateAsync(Looper.MainLooper);
                }

                return _handler;
            }
        }

        // ------------------------------------------------------------ жизненный цикл

        public override void OnDestroy()
        {
            _listening = false;
            StopTick();

            base.OnDestroy();
        }

        public override void OnTileAdded()
        {
            base.OnTileAdded();

            // Плитку только что перетащили в шторку: сразу показываем правду,
            // иначе до первого открытия она серая и выглядит сломанной.
            UpdateConsent();
            Refresh();
        }

        public override void OnStartListening()
        {
            base.OnStartListening();

            _listening = true;

            UpdateConsent();

            if (_pendingUntil > 0 && SystemClock.ElapsedRealtime() > _pendingUntil) _pendingUntil = 0;

            Refresh();
            StartTick();
        }

        public override void OnStopListening()
        {
            _listening = false;
            StopTick();

            base.OnStopListening();
        }

        // ---------------------------------------------------------------- нажатие

        public override void OnClick()
        {
            try
            {
                Toggle();
            }
            catch (Exception ex)
            {
                _pendingUntil = 0;

                // Молчащий обработчик — это «нажал и ничего». Любая ошибка
                // обязана дойти до человека: тост плюс запись в журнал.
                Say("нажатие упало: " + ex.GetType().Name + ": " + ex.Message);
                ShowToast("Плитка не сработала: " + ex.GetType().Name);
            }

            Refresh();
            StartTick();
        }

        private void Toggle()
        {
            if (ZapretVpnService.IsRunning)
            {
                _pendingUntil = 0;

                // Остановка не требует ни активности, ни разрешений — идём
                // тем же путём, что кнопка «Выключить» в уведомлении.
                string error = CommandReceiver.StopVpnHeadless(this);

                if (error != null)
                {
                    Say("выключить не удалось: " + error);
                    ShowToast("Не удалось выключить обход: " + error);
                }
                else
                {
                    Say("обход выключаю из шторки");
                }

                return;
            }

            // Второе нажатие во время запуска не должно поднимать второй
            // сервис: получаются две гонки за порт и драйвер, а снаружи это
            // «плитка включает через раз».
            if (_pendingUntil > SystemClock.ElapsedRealtime())
            {
                Say("ещё включается — повторное нажатие пропускаю");
                return;
            }

            _pendingUntil = 0;

            Intent prepare = VpnService.Prepare(this);

            if (prepare != null)
            {
                // Согласие на VPN выдаётся СИСТЕМНЫМ диалогом, а диалог
                // открывается только из активности: `Prepare` возвращает
                // intent, который надо запустить через startActivityForResult.
                // Из сервиса результата не получить — а без него непонятно,
                // разрешил человек или нет, и включать VPN вслепую нельзя.
                //
                // Поэтому открываем приложение: там разрешение спрашивается
                // штатным путём (MainActivity.OnActivityResult → старт
                // сервиса). Молча ничего не делать в этом случае нельзя —
                // плитку сочтут мёртвой. Человек видит три сигнала: тост,
                // подпись плитки «Разрешить VPN» и само приложение.
                _needsConsent = true;

                Say("нужно разрешение на VPN — открываю приложение");
                ShowToast("Нужно разрешение на VPN — оно выдаётся в приложении");

                OpenApp();
                return;
            }

            _needsConsent = false;
            _pendingUntil = SystemClock.ElapsedRealtime() + StartGraceMs;

            string startError = CommandReceiver.StartVpnHeadless(this);

            if (startError != null)
            {
                _pendingUntil = 0;

                Say("включить не удалось: " + startError);
                ShowToast("Не удалось включить обход: " + startError);

                return;
            }

            Say("обход включаю из шторки");
        }

        // ------------------------------------------------------------- состояние

        /// <summary>
        /// Узнать, выдано ли системе согласие на VPN.
        ///
        /// Спрашиваем при открытии шторки и при добавлении плитки, а не на
        /// каждое обновление: `Prepare` — вызов системного сервиса, и дёргать
        /// его каждые полторы секунды незачем.
        ///
        /// Исключение глушим сознательно: если системный вызов почему-то не
        /// ответил, это не повод ронять привязку плитки — считаем, что
        /// согласие есть, и пусть решение принимает `StartVpnHeadless`
        /// (он вернёт причину отказа и её увидят).
        /// </summary>
        private void UpdateConsent()
        {
            try
            {
                _needsConsent = !ZapretVpnService.IsRunning && VpnService.Prepare(this) != null;
            }
            catch
            {
                _needsConsent = false;
            }
        }

        private void Refresh()
        {
            Tile tile = QsTile;

            // Плитка может быть недоступна (сервис ещё не привязан) — это не
            // ошибка, обновлять просто нечего.
            if (tile == null) return;

            try
            {
                if (_icon == null) _icon = Icon.CreateWithResource(this, Resource.Drawable.ic_stat_shield);

                tile.Icon = _icon;

                if (ZapretVpnService.IsRunning)
                {
                    tile.State = TileState.Active;
                    tile.Label = LabelName;
                    Subtitle(tile, Technique());
                    Describe(tile, "Обход включён");
                }
                else if (_pendingUntil > SystemClock.ElapsedRealtime())
                {
                    // Серый цвет вместо «выключено»: обход не работает, но и
                    // нажимать второй раз незачем.
                    tile.State = TileState.Unavailable;
                    tile.Label = LabelBusy;
                    Subtitle(tile, "");
                    Describe(tile, "Обход включается");
                }
                else if (_needsConsent)
                {
                    tile.State = TileState.Inactive;
                    tile.Label = LabelConsent;
                    Subtitle(tile, "");
                    Describe(tile, "Нужно разрешение на VPN: нажатие откроет приложение");
                }
                else
                {
                    tile.State = TileState.Inactive;
                    tile.Label = LabelName;
                    Subtitle(tile, "");
                    Describe(tile, "Обход выключен");
                }

                tile.UpdateTile();
            }
            catch (Exception ex)
            {
                Say("обновить плитку не удалось: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        /// <summary>
        /// Вторая строка плитки: какой техникой идёт обход.
        ///
        /// Зачем. Подпись «Обход» одинаково выглядит и при `fake TTL 8`, и при
        /// разрезе, и при сломанной технике. Человек, у которого не открывается
        /// YouTube, не может из шторки понять, что вообще включено, — и идёт
        /// в приложение искать это в логе.
        ///
        /// `Tile.Subtitle` есть с Android 10 (API 29), то есть на нашем
        /// minSdk проверка версии не нужна. Но подпись НЕ заменяет
        /// `StateDescription`: TalkBack читает состояние оттуда, а не отсюда.
        /// </summary>
        private static void Subtitle(Tile tile, string text)
        {
            try
            {
                tile.Subtitle = text ?? "";
            }
            catch
            {
                // Слишком старый API или прошивка без subtitle — не повод
                // ронять обновление плитки.
            }
        }

        /// <summary>
        /// Чем сейчас идёт обход — короткой строкой для плитки.
        ///
        /// Берём из настроек, а не из работающего прокси: плитка живёт в другом
        /// процессе и до внутреннего состояния сервиса не достаёт. Настройка
        /// совпадает с тем, чем сервис запущен, потому что он читает её же.
        /// </summary>
        private string Technique()
        {
            try
            {
                ISharedPreferences prefs = GetSharedPreferences("autozapret", FileCreationMode.Private);

                string technique = prefs.GetString("technique", "");

                if (string.IsNullOrEmpty(technique)) return "";

                // Идентификатор пресета (`fake8`, `split1`) в шторке читается
                // как код. Переводим в короткие слова.
                switch (technique)
                {
                    case "off": return "без обхода";
                    case "youtube": return "YouTube";
                    case "split1": return "разрез";
                    case "split2": return "разрез 2";
                    case "multisplit": return "мультиразрез";
                    case "disorder": return "disorder";
                    case "oob": return "oob";
                    case "fake-split": return "фейк + разрез";
                    case "fake-disorder": return "фейк + disorder";
                }

                if (technique.StartsWith("fake"))
                {
                    int colon = technique.IndexOf(':');
                    string ttl = colon > 0 ? technique.Substring(colon + 1) : "";

                    return ttl.Length > 0 ? "фейк TTL " + ttl : "фейк";
                }

                return technique;
            }
            catch
            {
                return "";
            }
        }

        /// <summary>
        /// Подпись состояния для специальных возможностей.
        ///
        /// `Tile.StateDescription` появился только в Android 11 (API 30), а
        /// minSdk у нас 29: на Android 10 такого метода в системе нет, и
        /// прямое обращение уронило бы обновление плитки с NoSuchMethodError —
        /// снаружи это «плитка застыла и молчит».
        /// </summary>
        private static void Describe(Tile tile, string text)
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(30)) return;

            tile.StateDescription = text;
        }

        private void StartTick()
        {
            if (!_listening) return;

            try
            {
                TickHandler.RemoveCallbacks(Tick);
                TickHandler.PostDelayed(Tick, TickMs);
            }
            catch (Exception ex)
            {
                Say("таймер обновления не запустился: " + ex.GetType().Name);
            }
        }

        private void StopTick()
        {
            Handler handler = _handler;

            if (handler == null) return;

            try { handler.RemoveCallbacks(Tick); } catch { }
        }

        private void Tick()
        {
            if (!_listening) return;

            if (_pendingUntil > 0 && SystemClock.ElapsedRealtime() > _pendingUntil) _pendingUntil = 0;

            // Разрешение могли выдать в приложении, пока шторка открыта:
            // перечитываем, чтобы подпись вернулась к обычной.
            if (_needsConsent && !ZapretVpnService.IsRunning)
            {
                try { _needsConsent = VpnService.Prepare(this) != null; } catch { }
            }

            Refresh();
            StartTick();
        }

        // ------------------------------------------------------------- помощники

        /// <summary>
        /// Открыть приложение поверх шторки.
        ///
        /// `StartActivityAndCollapse` — единственный законный способ запустить
        /// активность из плитки: обычный `StartActivity` из сервиса система с
        /// Android 10 не пропускает, если приложение в фоне. Метод с Intent
        /// объявлен устаревшим начиная с API 34, поэтому там, где есть, зовём
        /// вариант с PendingIntent.
        /// </summary>
        private void OpenApp()
        {
            try
            {
                Intent app = new Intent(this, typeof(MainActivity));
                app.AddFlags(ActivityFlags.NewTask);

                if (OperatingSystem.IsAndroidVersionAtLeast(34))
                {
                    PendingIntent pending = PendingIntent.GetActivity(this, 0, app,
                        PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);

                    StartActivityAndCollapse(pending);
                }
                else
                {
                    // На API 29–33 другого варианта нет; предупреждение об
                    // устаревании относится к API 34, где мы его не зовём.
#pragma warning disable CS0618, CA1422
                    StartActivityAndCollapse(app);
#pragma warning restore CS0618, CA1422
                }
            }
            catch (Exception ex)
            {
                Say("открыть приложение не удалось: " + ex.GetType().Name + ": " + ex.Message);
                ShowToast("Откройте AutoZapret и включите обход там");
            }
        }

        private void ShowToast(string text)
        {
            try
            {
                Toast.MakeText(this, text, ToastLength.Short).Show();
            }
            catch
            {
                // Тост — вежливость, а не действие: если система его
                // запретила, запись в журнале уже есть.
            }
        }

        /// <summary>Строка журнала: logcat для adb и общий журнал приложения для отчёта.</summary>
        private static void Say(string line)
        {
            global::Android.Util.Log.Info("AutoZapret", "плитка: " + line);

            try { AutoZapret.Core.Log.Info("TILE", line); } catch { }
        }
    }
}
