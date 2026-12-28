using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using AutoZapret.Core;
using AutoZapret.Diag;
using AutoZapret.Lists;
using AutoZapret.Orchestrator;
using AutoZapret.Payloads;
using AutoZapret.Proxy;
using AutoZapret.Update;
using AutoZapret.Zapret;

namespace AutoZapret.App
{
    /// <summary>
    /// Композиционный корень: собирает окно, трей, движок и мост, разводит их события.
    /// </summary>
    public sealed class AppHost : IDisposable
    {
        private readonly MainForm _form;
        private readonly TrayController _tray;
        private readonly Settings _settings;
        private readonly ZapretService _zapret;
        private readonly TgProxyServer _proxy;
        private readonly Core.LocalDns _localDns = new Core.LocalDns();
        private int _dohPickRunning;

        // HTTP-прокси для программ (HTTPS_PROXY/CONNECT). Отдельный от
        // Telegram-прокси: тот говорит MTProto, этот — обычный HTTP.
        private readonly HttpProxyServer _httpProxy = new HttpProxyServer();
        private readonly object _httpProxyGate = new object();
        private HttpProxyConfig _httpProxyConfig;
        private string _httpProxyError = "";

        // Прописаны ли переменные окружения на наш порт, а прокси не работает.
        // Показывается плашкой при старте: молча снимать чужую/свою настройку
        // нельзя, а оставить мёртвый прокси в HTTPS_PROXY — значит убить
        // интернет всем программам.
        private bool _httpProxyEnvStale;

        // сколько раз подряд сторож увидел, что резолвер не отвечает:
        // одна неудача — случайность, две — пора возвращать DNS
        private int _dnsBadChecks;

        // Свой движок (P10): один экземпляр, запускается и останавливается
        // по кнопке. Отдельный от winws — это другой механизм перехвата.
        private readonly object _ownGate = new object();
        private Zapret.Own.OwnEngine _ownEngine;
        private System.Threading.CancellationTokenSource _ownCancel;
        private Zapret.Own.OwnEngineStats _ownLastStats;

        // Свой движок как основной: когда он запущен кнопкой питания, интерфейс
        // должен показывать его состояние, а не состояние winws (который стоит).
        private Thread _ownThread;
        private DateTime _ownStartedAt = DateTime.MinValue;
        private string _ownStrategyName = "";
        private string _ownStrategyId = "";
        private int _selectionBusy;
        private readonly CancellationTokenSource _shutdown = new CancellationTokenSource();
        private readonly AutoPilot _autoPilot;
        private readonly ScoreStore _scores;
        private readonly ProcessPresetWatcher _presets;
        private readonly BackgroundFakeCapture _fakeCapture = new BackgroundFakeCapture();
        private bool _disposed;
        private volatile bool _exiting;
        private bool _startedMinimized;
        private bool _autoStartTried;
        private bool _listsTried;
        private NetStats _lastNetSample;

        public AppHost()
        {
            _settings = Settings.Current;

            // Выбранный DoH-сервер — до первого обращения к DNS (в том числе
            // до TryStartSystemDns): иначе локальный резолвер и браузеры
            // начнут с 1.1.1.1, даже если человек выбрал другой сервер.
            ApplyDohSelection(_settings.DohServer);

            // Свои домены CfProxy — в пул сразу, а не только при запуске
            // прокси: пул статический, через него ходит и диагностика,
            // и настраивать его в двух местах незачем.
            Proxy.CfProxyPool.SetOwnDomains(_settings.ProxyOwnDomains);

            _form = new MainForm();
            _tray = new TrayController(_form);
            _zapret = new ZapretService();
            _proxy = new TgProxyServer();

            _scores = new ScoreStore();
            _scores.Load();
            _autoPilot = new AutoPilot(_zapret, _scores);
            _presets = new ProcessPresetWatcher(_zapret);

            WireForm();
            WireTray();
            WireEngine();
            WireProxy();
            WireHttpProxy();
            WireAutoPilot();
            WirePresets();

            // Новый снятый в фоне .bin обязан появиться в библиотеке при
            // следующем открытии экрана. Кеш сбрасываем один раз на факт
            // снятия, а не при каждом открытии списка (иначе 1700 файлов
            // пересканировались бы на каждый заход).
            _fakeCapture.Captured += delegate(string capturedName) { PayloadLibrary.Invalidate(); };

            RegisterBridgeHandlers();

            _tray.SetState(TrayState.Off);

            // Пункт «Перезапустить службу» в трее должен быть на месте с
            // первого же открытия меню, а не после того, как человек зайдёт
            // в настройки. `sc query` — это запуск cmd.exe, поэтому в фоне:
            // на старте он не должен задерживать появление окна.
            ThreadPool.QueueUserWorkItem(delegate
            {
                try { _tray.SetServiceRestartAvailable(ServiceManager.Query().Installed); }
                catch (Exception ex) { Log.Debug("SVC", "состояние для трея: " + ex.Message); }
            });
        }

        // -------------------------------------------------------------------- run

        public void Run(bool startMinimized)
        {
            _startedMinimized = startMinimized || _settings.StartMinimized;
            _form.VisibilityChanged += visible =>
                Log.Debug("APP", visible ? "окно показано" : "окно свёрнуто в трей");

            if (startMinimized || _settings.StartMinimized)
            {
                _form.WindowState = FormWindowState.Minimized;
                _form.ShowInTaskbar = false;
                _form.Opacity = 0;
            }

            // Фоновое снятие фейков — только если человек включил галочку.
            // Запуск в фоне: без прав драйвер не откроется, и это не должно
            // задерживать появление окна.
            SyncFakeCapture();

            Application.Run(_form);
        }

        public void ShowWindow()
        {
            if (_form.InvokeRequired) { _form.BeginInvoke(new Action(ShowWindow)); return; }
            _form.Opacity = 1;
            _form.ShowWindow();
        }

        // ------------------------------------------------------------------ wiring

        private void WireForm()
        {
            _form.ExitRequested += RequestExit;
        }

        private void WireTray()
        {
            _tray.ShowRequested += ShowWindow;

            _tray.SettingsRequested += delegate
            {
                ShowWindow();
                _form.NavigateTo("settings");
            };

            _tray.LogsRequested += delegate
            {
                ShowWindow();
                _form.NavigateTo("logs");
            };

            _tray.ToggleRequested += ToggleProtection;
            _tray.ExitRequested += RequestExit;

            _tray.RestartServiceRequested += delegate
            {
                // Перезапуск идёт секунды, и окно при этом не нужно: человек
                // нажал пункт в трее именно чтобы не открывать окно.
                RunInBackground("svc-restart", () =>
                {
                    StopEngineForService();

                    ServiceResult result = ServiceManager.Restart();

                    _tray.Notify(AppInfo.Name,
                        result.Ok ? "Служба перезапущена" : result.Message,
                        result.Ok ? ToolTipIcon.Info : ToolTipIcon.Warning);

                    SendServiceResult("restart", result);
                });
            };
        }

        private void WireEngine()
        {
            _zapret.StateChanged += (state, error) =>            {
                // состояние приходит из фонового потока — уведомляем трей и UI
                TrayState trayState;
                switch (state)
                {
                    case ProtectionState.Running: trayState = TrayState.On; break;
                    case ProtectionState.Starting:
                    case ProtectionState.Stopping: trayState = TrayState.Busy; break;
                    case ProtectionState.Error: trayState = TrayState.Error; break;
                    default: trayState = TrayState.Off; break;
                }

                _tray.SetState(trayState, DescribeState(state));
                _tray.SetToggleText(state == ProtectionState.Running ? "⏹ Выключить обход" : "▶ Включить обход");

                if (state == ProtectionState.Error && !string.IsNullOrEmpty(error))
                    _tray.Notify(AppInfo.Name, error, ToolTipIcon.Error);

                // автопилот живёт только вместе с запущенным обходом
                if (state == ProtectionState.Running)
                {
                    if (_settings.AutoPilot && !_autoPilot.IsRunning &&
                        KindOf(_settings.EngineKind) != EngineKind.Own)
                        _autoPilot.Start(_settings.StrategyId);
                }
                else if (state == ProtectionState.Stopped || state == ProtectionState.Error)
                {
                    // Не гасим автопилот, если он САМ остановил движок ради
                    // переключения: иначе он выключал бы себя посреди работы,
                    // а следующий Start поднимал второй поток Loop.
                    if (_autoPilot.IsRunning && !_autoPilot.IsSwitching) _autoPilot.Stop();
                }

                PushState();
                SendAutoState();

                // Движок включился/выключился — меняется смысл своего разреза
                // внутри HTTP-прокси: при работающем движке второй разрез
                // ломает рукопожатие, и наоборот.
                SyncHttpProxyWithEngine();
            };
        }

        private void WireHttpProxy()
        {
            // Прокси умер сам (порт забрали, сокет закрыли извне). Молчать
            // нельзя: переменные окружения могут указывать на мёртвый порт,
            // и тогда «интернет пропал у всех программ» без единой строчки.
            _httpProxy.Failed += error =>
            {
                string text = string.IsNullOrEmpty(error) ? "прокси остановился" : error;

                lock (_httpProxyGate) _httpProxyError = text;

                Log.Error("HPROXY", text);
                _httpProxyEnvStale = HttpProxyEnvIsOurs();

                try { _tray.Notify(AppInfo.Name, "HTTP-прокси: " + text, ToolTipIcon.Error); }
                catch { }

                SendHttpProxyState();
            };
        }

        private void WireProxy()
        {
            _proxy.StateChanged += (state, error) =>
            {
                if (state == ProxyState.Error && !string.IsNullOrEmpty(error))
                    _tray.Notify(AppInfo.Name, "Прокси: " + error, ToolTipIcon.Error);

                SendProxyState();
            };
        }

        private void WireAutoPilot()
        {
            // Запуск стратегии — через ТОТ ЖЕ путь, что и у кнопки: гейт
            // `_engineStartGate` и ветка «свой движок». Прямой `_zapret.Start`
            // из автопилота обходил оба слоя.
            _autoPilot.Starter = StartEngine;

            SyncAutoPilotSettings();

            _autoPilot.StatusChanged += status => SendAutoState();

            // автопилот сменил стратегию — сохраняем, иначе после перезапуска вернётся старая
            _autoPilot.StrategySwitched += id =>
            {
                _settings.StrategyId = id;
                RememberStrategy(_settings.EngineKind, id);
                try { _settings.Save(); } catch { }

                Log.Info("AUTO", "стратегия переключена автопилотом: " + id);
                _tray.Notify(AppInfo.Name, "Автопилот выбрал другую стратегию", ToolTipIcon.Info);

                PushState();
                PushStrategies();
                SendAutoState();
            };
        }

        /// <summary>
        /// Пороги автопилота — из настроек, а не из полей класса.
        ///
        /// Иначе значения жили бы только в коде: человеку, у которого сторож
        /// замолчал или мигает интернет, нечего было бы поправить.
        /// </summary>
        private void SyncAutoPilotSettings()
        {
            if (_autoPilot == null || _settings == null) return;

            _autoPilot.MinutesBetweenSwitches = Math.Max(0, _settings.AutoPilotCooldownMinutes);
            _autoPilot.MaxSwitchesPerHour = Math.Max(0, _settings.AutoPilotMaxPerHour);
            _autoPilot.MinTargets = Math.Max(1, _settings.AutoPilotMinTargets);
        }

        private void WirePresets()
        {
            // Пресет сработал — говорим об этом вслух. Молчаливая смена стратегии
            // выглядит как случайный обрыв, и человек идёт искать проблему в провайдере.
            _presets.Changed += preset =>
            {
                string text = preset == null
                    ? "Пресет снят — вернул стратегию из настроек"
                    : "Пресет «" + preset.Name + "» применён";

                try { _tray.Notify(AppInfo.Name, text, ToolTipIcon.Info); } catch { }
                PushPresets();
            };

            _presets.Start();
        }

        private static string DescribeState(ProtectionState state)
        {
            switch (state)
            {
                case ProtectionState.Running: return "Обход включён";
                case ProtectionState.Starting: return "Запуск…";
                case ProtectionState.Stopping: return "Остановка…";
                case ProtectionState.Error: return "Ошибка обхода";
                default: return "Обход выключен";
            }
        }

        private void RegisterBridgeHandlers()
        {
            WebBridge bridge = _form.Bridge;

            bridge.Register("ready", msg =>
            {
                Log.Info("UI", "страница загрузилась и подключилась к мосту");

                // Старые стратегии-фиксы, собранные для zapret 1 и попавшие в v2,
                // чиним до показа списка: иначе winws2 падает на них с кодом 1.
                try
                {
                    _zapret.EnsureStrategies();
                    RepairLegacyFixStrategies();
                    _autoPilot.EnsureEvolvedStrategies();
                }
                catch (Exception ex) { Log.Debug("FIX", "проверка старых фиксов: " + ex.Message); }

                PushState();
                PushStrategies();
                PushPresets();
                PushAutoStart();

                // Главный экран активен с первой секунды, но showScreen("home")
                // при старте не вызывается. Без этих сообщений список DoH и
                // состояние DNS оставались пустыми до повторного клика по меню.
                SendBrowserDoh();
                SendDohState();
                SendSystemDns();
                SendWindivertState();
                SendOnboardingState();

                // Автоподбор DoH при первом запуске: сохраняет лучший сервер,
                // чтобы список не оставался с пустым выбором по умолчанию.
                if (string.IsNullOrEmpty(Core.DohServers.NormalizeUri(_settings.DohServer)))
                    StartDohAutopick(false);

                TryAutoUpdateLists();
                TryStartSystemDns();
                StartDnsWatchdog();
                TryAutoStartProtection();
                TryAutoStartHttpProxy();
                CheckUpdatesOnStart();
            });

            bridge.Register("state", msg => PushState());
            bridge.Register("settings.get", msg => PushState());
            bridge.Register("settings.set", msg => { ApplySettings(msg); PushState(); });

            bridge.Register("toggle", msg => ToggleProtection());

            // includeV1 — показать стратегии zapret 1 при движке zapret 2.
            //
            // По умолчанию НЕ показываем: их 141, и вместе с набором v2 список
            // становится вдвое длиннее, хотя нужны они редко.
            //
            // Значение меняем ТОЛЬКО если ключ пришёл: список перезапрашивается
            // ещё и после подбора фейка, и обнуление по умолчанию выключало бы
            // галочку само.
            bridge.Register("strategy.list", msg =>
            {
                if (msg.ContainsKey("includeV1"))
                    _includeV1Strategies = Json.GetBool(msg, "includeV1", false);

                PushStrategies();
            });
            bridge.Register("strategy.select", msg =>
            {
                string id = Json.GetString(msg, "id", "");
                if (string.Equals(id, _settings.StrategyId, StringComparison.OrdinalIgnoreCase))
                {
                    PushState();
                    return;
                }
                ChangeSelection("strategy-switch", () => SelectStrategy(id));
            });

            void SelectStrategy(string id)
            {
                _zapret.EnsureStrategies();
                Strategy chosen = _zapret.Strategies.Find(id);
                string problem = SelectionProblem(chosen, _settings.EngineKind);
                if (problem != null)
                {
                    bridge.Send(WebBridge.Msg("error", "action", "strategy.select", "message", problem));
                    PushState();
                    return;
                }
                id = chosen.Id;

                _settings.StrategyId = id;
                RememberStrategy(_settings.EngineKind, id);
                _settings.Save();
                Log.Info("WINWS", "выбрана стратегия: " + id);

                // Автопилот обязан узнать про ручной выбор: иначе он продолжит
                // считать текущей прежнюю стратегию и «вернёт» её на следующем
                // цикле — снаружи «выбрал свою, а стало обратно».
                try { _autoPilot.NoticeManualSelection(id); } catch { }

                // Смена стратегии на лету: перезапускаем обход, иначе выбранная
                // стратегия начнёт работать только после ручного выключения.
                // Поведение настраиваемое — старт стоит ~1.5 с и рвёт соединения.
                bool running = _zapret.State == ProtectionState.Running ||
                               _zapret.State == ProtectionState.Starting ||
                               OwnEngineRunning();

                PushState();
                if (_settings.EngineKind == "v2" && !_includeV1Strategies) PushStrategies();
                if (running && _settings.ReconnectOnStrategy) ReconnectWithStrategy(id);

                // Служба читает settings.json только при старте. Пока она
                // работает, смена стратегии в окне до неё НЕ доходит, и человек
                // видит новую стратегию в списке, а обход идёт по старой —
                // ровно тот случай, когда «поменял, а не помогло».
                if (!ServiceRunningCached())
                {
                    _form.Bridge.Send(WebBridge.Msg("service.stale", "strategy", ""));
                    return;
                }

                if (_settings.ServiceRestartOnStrategy)
                {
                    // Человек сам включил «применять сразу» — значит перезапуск
                    // службы для него ожидаемое поведение, а не сюрприз.
                    ServiceResult result = ServiceManager.Restart();
                    SendServiceResult("restart", result);
                    if (!result.Ok) bridge.Send(WebBridge.Msg("service.stale", "strategy", chosen.Name));

                    return;
                }

                _form.Bridge.Send(WebBridge.Msg("service.stale",
                    "strategy", chosen.Name));
            }

            bridge.Register("strategy.importBats", msg =>
            {
                List<KeyValuePair<string, string>> files = new List<KeyValuePair<string, string>>();

                List<object> raw = Json.GetArray(msg, "files");

                if (raw != null)
                {
                    foreach (object item in raw)
                    {
                        Dictionary<string, object> map = item as Dictionary<string, object>;
                        if (map == null) continue;

                        files.Add(new KeyValuePair<string, string>(
                            Json.GetString(map, "name", ""),
                            Json.GetString(map, "text", "")));
                    }
                }

                string prefix = Json.GetString(msg, "prefix", "custom.");

                RunInBackground("strategy-import", () =>
                {
                    List<string> warnings = new List<string>();

                    int added = _zapret.ImportCustomBats(files, prefix, warnings);

                    _form.Bridge.Send(WebBridge.Msg("strategy.imported",
                        "added", (long)added,
                        "total", (long)_zapret.Strategies.CustomCount,
                        "warnings", ToObjects(warnings)));

                    PushStrategies();
                    PushState();
                });
            });

            bridge.Register("strategy.exportBats", msg =>
            {
                string engine = Json.GetString(msg, "engine", "");
                string id = Json.GetString(msg, "id", "");

                RunInBackground("strategy-export", () =>
                {
                    List<string> written = new List<string>();
                    List<string> warnings = new List<string>();

                    int count = _zapret.ExportBats(
                        engine.Length > 0 ? engine : null,
                        id.Length > 0 ? id : null,
                        null, written, warnings);

                    _form.Bridge.Send(WebBridge.Msg("strategy.exported",
                        "count", (long)count,
                        "dir", Paths.ExportedStrategiesDir,
                        "files", ToObjects(written),
                        "warnings", ToObjects(warnings)));

                    if (count > 0) OpenPath(Paths.ExportedStrategiesDir);
                });
            });

            // ---- обмен одним файлом (.azconf.json)
            //
            // Отдельно от .bat: .bat — это программа, .azconf.json — данные.
            // Файл для друга не должен быть исполняемым.
            bridge.Register("strategy.share", msg =>
            {
                string id = Json.GetString(msg, "id", _settings.StrategyId);
                string author = Json.GetString(msg, "author", "");

                if (string.IsNullOrEmpty(id)) return;

                RunInBackground("strategy-share", () =>
                {
                    string path = _zapret.ExportConf(id, author, AppInfo.Version, null);

                    bool ok = path != null && path.EndsWith(StrategyConf.Extension,
                                                            StringComparison.OrdinalIgnoreCase);

                    _form.Bridge.Send(WebBridge.Msg("strategy.shared",
                        "ok", ok,
                        "path", ok ? path : "",
                        "file", ok ? System.IO.Path.GetFileName(path) : "",
                        "error", ok ? "" : (path ?? "не записал файл")));

                    if (ok) OpenPath(Paths.SharedConfDir);
                });
            });

            bridge.Register("strategy.importConf", msg =>
            {
                List<string> texts = new List<string>();

                List<object> raw = Json.GetArray(msg, "files");

                if (raw != null)
                {
                    foreach (object item in raw)
                    {
                        Dictionary<string, object> map = item as Dictionary<string, object>;
                        if (map == null) continue;

                        string text = Json.GetString(map, "text", "");
                        if (text.Length > 0) texts.Add(text);
                    }
                }

                if (texts.Count == 0) return;

                RunInBackground("strategy-import-conf", () =>
                {
                    List<string> warnings = new List<string>();
                    List<string> added = new List<string>();

                    foreach (string text in texts)
                    {
                        string id = _zapret.ImportConf(text, "shared.", warnings);

                        if (id != null) added.Add(id);
                    }

                    _form.Bridge.Send(WebBridge.Msg("strategy.importedConf",
                        "added", (long)added.Count,
                        "ids", ToObjects(added),
                        "total", (long)_zapret.Strategies.CustomCount,
                        "warnings", ToObjects(warnings)));

                    PushStrategies();
                    PushState();
                });
            });

            bridge.Register("strategy.delete", msg =>
            {
                string id = Json.GetString(msg, "id", "");

                if (string.IsNullOrEmpty(id)) return;

                RunInBackground("strategy-delete", () =>
                {
                    string error = _zapret.DeleteCustom(id);

                    _form.Bridge.Send(WebBridge.Msg("strategy.deleted",
                        "ok", error == null,
                        "id", id,
                        "error", error ?? ""));

                    // Удалили выбранную — выбор больше не существует, и список
                    // показал бы первую попавшуюся, выдав её за выбранную.
                    if (error == null && string.Equals(_settings.StrategyId, id, StringComparison.OrdinalIgnoreCase))
                    {
                        var remaining = _zapret.Strategies.ByEngine(StrategyEngine(_settings.EngineKind));
                        _settings.StrategyId = remaining.Count > 0 ? remaining[0].Id : "";
                        RememberStrategy(_settings.EngineKind, _settings.StrategyId);
                        _settings.Save();
                    }

                    PushStrategies();
                    PushState();
                });
            });

            bridge.Register("strategy.duplicate", msg =>
            {
                string id = Json.GetString(msg, "id", "");
                string name = Json.GetString(msg, "name", "");

                if (string.IsNullOrEmpty(id)) return;

                RunInBackground("strategy-duplicate", () =>
                {
                    string result = _zapret.DuplicateCustom(id, name);

                    bool ok = result != null && result.StartsWith("custom.", StringComparison.OrdinalIgnoreCase);

                    _form.Bridge.Send(WebBridge.Msg("strategy.duplicated",
                        "ok", ok,
                        "id", ok ? result : "",
                        "error", ok ? "" : (result ?? "не скопировал")));

                    PushStrategies();
                    PushState();
                });
            });

            bridge.Register("strategy.tuneFakes", msg =>
            {
                string id = Json.GetString(msg, "id", _settings.StrategyId);
                int max = (int)Json.GetInt(msg, "max", 30);
                bool save = Json.GetBool(msg, "save", true);

                if (string.IsNullOrEmpty(id)) return;

                // Отмена обязательна: файлов фейков полторы тысячи, и полный
                // перебор — это часы. Без выхода кнопка «Подобрать» превращается
                // в «запусти и жди, пока надоест закрывать программу».
                CancellationTokenSource cancel = new CancellationTokenSource();

                if (!BeginFakeTune(cancel))
                {
                    _form.Bridge.Send(WebBridge.Msg("strategy.tuned",
                        "ok", false,
                        "error", "подбор уже идёт",
                        "cancelled", false,
                        "attempts", new List<object>(),
                        "warnings", new List<object>()));
                    return;
                }

                RunInBackground("fake-tune", () =>
                {
                    try
                    {
                        FakeTuneResult result = FakeTuner.Run(_zapret, id, Math.Max(1, max), 1,
                            line => _form.Bridge.Send(WebBridge.Msg("strategy.tuneProgress", "line", line)),
                            cancel.Token,
                            (index, total, file) => _form.Bridge.Send(WebBridge.Msg(
                                "strategy.tuneStep",
                                "index", (long)index,
                                "total", (long)total,
                                "file", file)),
                            900);

                        string saved = "";

                        // Остановленный перебор тоже сохраняем, если победитель
                        // уже найден: человек ждал не зря, и терять найденное
                        // из-за того, что он не дождался конца, — обидно.
                        if (result.Ok && save && result.BestStrategy != null)
                        {
                            string newId = TunedId(result.StrategyId, result.Best.File);

                            string written = _zapret.SaveCustomStrategy(
                                result.BestStrategy,
                                newId,
                                result.StrategyName + " · " + result.Best.File,
                                "подбор фейка: " + result.Slot.Describe());

                            // SaveCustomStrategy возвращает id при успехе и текст
                            // ошибки при неудаче. Сравниваем с тем, что просили.
                            if (string.Equals(written, newId, StringComparison.Ordinal))
                                saved = written;
                        }

                        List<object> attempts = new List<object>();

                        // Запоминаем контекст: по нему человек сможет оставить
                        // любой проверенный вариант, а не только победителя.
                        _lastTuneStrategyId = result.StrategyId;
                        _lastTuneSlot = result.Slot;

                        _lastTunePickable.Clear();
                        foreach (FakeAttempt a in result.Attempts)
                            if (a.OkCount > 0) _lastTunePickable.Add(a.File);

                        foreach (FakeAttempt attempt in result.Attempts)
                        {
                            attempts.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                            {
                                { "file", attempt.File },
                                { "score", (long)attempt.Score },
                                { "ok", (long)attempt.OkCount },
                                { "total", (long)attempt.Total }
                            });
                        }

                        _form.Bridge.Send(WebBridge.Msg("strategy.tuned",
                            "ok", result.Ok,
                            "error", result.Error,
                            "cancelled", result.Cancelled,
                            "tested", (long)result.Tested,
                            "planned", (long)result.Planned,
                            "strategy", result.StrategyName,
                            "best", result.Best != null ? result.Best.File : "",
                            "score", (long)(result.Best != null ? result.Best.Score : 0),
                            "breakdown", result.Attempts.Count > 0
                                ? result.Attempts[result.Attempts.Count - 1].Breakdown : "",
                            "failed", result.Attempts.Count > 0
                                ? result.Attempts[result.Attempts.Count - 1].Failed : "",
                            "saved", saved,
                            "attempts", attempts,
                            "warnings", ToObjects(result.Warnings)));

                        PushStrategies();
                    }
                    finally
                    {
                        EndFakeTune(cancel);
                    }
                });
            });

            bridge.Register("strategy.tuneCancel", msg => CancelFakeTune());

            // Оставить выбранный вариант подбора (не обязательно победителя).
            bridge.Register("strategy.tunePick", msg =>
            {
                string file = Json.GetString(msg, "file", "");
                if (file.Length == 0) return;

                RunInBackground("fake-tune-pick", () => ApplyTunedFake(file));
            });

            bridge.Register("engine.select", msg =>
            {
                string kind = Json.GetString(msg, "kind", _settings.EngineKind);
                if (kind != "v1" && kind != "v2" && kind != "own") return;

                if (string.Equals(kind, _settings.EngineKind, StringComparison.OrdinalIgnoreCase))
                {
                    PushState();
                    return;
                }

                // Раньше при включённом обходе смена движка просто отказывала, и
                // человек не понимал, почему zapret 2 «не выбирается».
                // Теперь переключаем по-настоящему: остановить, сменить, запустить.
                ChangeSelection("engine-switch", () => SwitchEngine(kind));
            });

            bridge.Register("logs.get", msg =>
            {
                List<object> lines = new List<object>();
                foreach (LogEntry entry in Log.Snapshot()) lines.Add(entry.ToLine());
                bridge.Send(WebBridge.Msg("logs", "lines", lines, "file", Log.CurrentFile ?? ""));
            });

            bridge.Register("logs.clear", msg =>
            {
                Log.Clear();
                bridge.Send(WebBridge.Msg("logs", "lines", new List<object>(), "file", Log.CurrentFile ?? ""));
            });

            bridge.Register("logs.openFolder", msg => OpenPath(Paths.LogDir));
            bridge.Register("logs.openFile", msg => OpenPath(Log.CurrentFile));

            bridge.Register("tray.hide", msg => _form.HideToTray());
            bridge.Register("app.exit", msg => RequestExit());

            // перезапуск с правами по кнопке из баннера
            bridge.Register("app.restartElevated", msg =>
            {
                if (Elevation.IsElevated)
                {
                    Log.Info("APP", "перезапуск не нужен: права уже есть");
                    PushState();
                    return;
                }

                Log.Info("APP", "перезапуск от имени администратора по кнопке");
                if (Elevation.RestartElevated()) RequestExit();
            });

            bridge.Register("app.info", msg => bridge.Send(WebBridge.Msg("info",
                "version", AppInfo.Version,
                "os", AppInfo.OsDescription,
                "admin", AppInfo.IsAdmin,
                "portable", Paths.IsPortable,
                "dataDir", Paths.DataDir,
                "webview2", AppInfo.WebView2RuntimeVersion() ?? "")));

            // Первый запуск: подсказка про DNS/DoH, HTTP-прокси и Telegram.
            // Флаг — файл в data/state, а не поле settings.json: обновление
            // программы не должно показывать подсказку заново, а перенос
            // настроек — терять её.
            bridge.Register("onboarding.state", msg => SendOnboardingState());
            bridge.Register("onboarding.done", msg =>
            {
                try
                {
                    Directory.CreateDirectory(Paths.StateDir);
                    File.WriteAllText(OnboardingMarker(), DateTime.UtcNow.ToString("o"));
                }
                catch (Exception ex)
                {
                    Log.Debug("APP", "флаг подсказки первого запуска: " + ex.Message);
                }

                SendOnboardingState();
            });

            bridge.Register("secret.show", msg => bridge.Send(WebBridge.Msg("proxy.secret", "value", _settings.ProxySecret)));
            bridge.Register("secret.regenerate", msg =>
            {
                _settings.ProxySecret = Settings.NewSecret();
                ApplyProxySecretChange(null);
                _form.Bridge.Send(WebBridge.Msg("proxy.secretResult",
                    "ok", true,
                    "regenerated", true,
                    "value", ""));
            });

            // Ручной ввод ключа: человек вставил свой 32-hex секрет (или
            // поправил сгенерированный). Как и «Новый», сохраняем и сразу
            // подменяем секрет у работающего прокси — иначе ссылка в Telegram
            // и прокси разойдутся, и клиент получит «неизвестный proto tag».
            bridge.Register("secret.set", msg =>
            {
                string raw = Json.GetString(msg, "value", "");
                string normalized = Settings.NormalizeSecret(raw);

                if (normalized.Length != 32)
                {
                    _form.Bridge.Send(WebBridge.Msg("proxy.secretResult",
                        "ok", false,
                        "error", "Секрет должен быть 32 hex-символа (16 байт)"));
                    return;
                }

                _settings.ProxySecret = normalized;
                string error = ApplyProxySecretChange(normalized);

                _form.Bridge.Send(WebBridge.Msg("proxy.secretResult",
                    "ok", error == null,
                    "regenerated", false,
                    "value", normalized,
                    "error", error ?? ""));
            });

            // ---- диагностика
            //
            // Все проверки идут через RunDiag: одна за раз, с отменой и с
            // выключением обхода там, где он мешает замеру. Раньше можно было
            // запустить «Проверить сеть» и «Подобрать» одновременно — они
            // стартовали winws друг у друга и обе показывали мусор.
            bridge.Register("diag.system", msg =>
                RunDiag("system", "проверки окружения", RunSystemChecksUi, false));

            bridge.Register("diag.probe", msg =>
                RunDiag("probe", "проверка сети без обхода", RunProbeUi, true));

            // Проверка DNS на подмену: системный ответ против DoH.
            //
            // Права администратора не нужны (обычные DNS-запросы и HTTPS),
            // поэтому это первое, что имеет смысл предложить человеку, у
            // которого «сайт открывается, но не туда».
            bridge.Register("dns.check", msg =>
                RunDiag("dns-check", "проверка DNS", RunDnsCheckUi, false));

            bridge.Register("diag.tcp16", msg =>
            {
                int count = Json.GetInt(msg, "count", 8);
                RunDiag("tcp16", "обрыв на 16-20 КБ", ct => RunTcp16Ui(count, ct), true);
            });

            bridge.Register("diag.deep", msg =>
                RunDiag("deep", "тип блокировки", RunDeepUi, true));

            bridge.Register("diag.netcap", msg =>
            {
                int seconds = Json.GetInt(msg, "seconds", 8);
                RunDiag("netcap", "проверка драйвера", ct => RunNetCapUi(seconds, ct), false);
            });

            bridge.Register("diag.bundle", msg =>
                RunDiag("bundle", "архив для поддержки", RunBundleUi, false));

            bridge.Register("diag.bundleDeep", msg =>
                RunDiag("bundle-deep", "расширенный отчёт", RunBundleDeepUi, true));

            bridge.Register("diag.bundleFolder", msg => OpenPath(DiagnosticBundle.DefaultDirectory()));

            bridge.Register("diag.test", msg =>
            {
                int count = Json.GetInt(msg, "count", 0);

                // Выбор галочками: пришёл массив id — проверяем ровно его.
                // Без массива (старый вызов/консоль) работает прежний лимит count.
                List<string> selectedIds = null;
                List<object> rawIds = Json.GetArray(msg, "ids");
                if (rawIds != null)
                {
                    selectedIds = new List<string>();
                    foreach (object item in rawIds)
                    {
                        string id = item as string;
                        if (!string.IsNullOrWhiteSpace(id)) selectedIds.Add(id.Trim());
                    }
                }

                // Движок для перебора: пусто — «как в настройках».
                //
                // Нужен выбор, потому что у zapret 1 и 2 разные exe и разные
                // наборы стратегий: рабочая под winws может не работать под
                // winws2. Без выбора человеку пришлось бы менять движок в
                // настройках и запускать перебор заново.
                string engine = Json.GetString(msg, "engine", "");

                RunDiag("test", "подбор стратегий", ct => RunTestUi(selectedIds, count, engine, ct), true);
            });

            // Сколько целей будет проверяться и по какому списку.
            //
            // Нужно ДО запуска: человек с 200 доменами в своём списке должен
            // знать, что проверятся первые 8, а не все 200. Иначе «программа
            // проверила не всё» выяснится после двадцати минут ожидания.
            bridge.Register("diag.targets", msg =>
            {
                string note;

                List<ProbeTarget> targets = ProbeTargets.ForSettings(out note);

                List<object> names = new List<object>();

                foreach (ProbeTarget t in targets) names.Add(t.Name);

                // Список стратегий для галочек — для ТОГО движка, которым
                // собираемся перебирать (engine в запросе), а не для того,
                // что выбран в настройках. Иначе при переключении на zapret 2
                // в списке оставались бы 154 стратегии v1, которых движок v2
                // не исполнит, и человек отмечал бы заведомо нерабочие.
                string overrideKind = Json.GetString(msg, "engine", "");
                string requestedKind = string.IsNullOrEmpty(overrideKind) ? _settings.EngineKind : overrideKind;
                string engine = StrategyEngine(requestedKind);

                _zapret.EnsureStrategies();

                List<Dictionary<string, object>> items = _zapret.DescribeStrategies(engine);

                int custom = 0;
                foreach (Dictionary<string, object> item in items)
                    if (item.ContainsKey("custom") && item["custom"] is bool && (bool)item["custom"]) custom++;

                _form.Bridge.Send(WebBridge.Msg("diag.targets",
                    "own", _settings.ProbeOwnList,
                    "count", (long)targets.Count,
                    "usable", (long)ProbeTargets.CountUsable(),
                    "max", (long)ProbeTargets.MaxOwn,
                    "note", note,
                    "names", names,
                    "engine", engine,
                    "items", items,
                    "strategies", (long)items.Count,
                    "customStrategies", (long)custom));
            });

            // Отладочный прогон одной стратегии: winws рассказывает, что делает
            // с пакетами. Нужен, когда подбор даёт нули и непонятно почему.
            bridge.Register("diag.explain", msg =>
            {
                string id = Json.GetString(msg, "id", _settings.StrategyId);
                int seconds = Json.GetInt(msg, "seconds", 8);

                RunDiag("explain", "объяснение стратегии", ct => RunExplainUi(id, seconds, ct), true);
            });

            bridge.Register("diag.cancel", msg => CancelDiag());
            bridge.Register("diag.state", msg => SendDiagState());

            // ---- свой движок (P10): техники desync по кнопке
            //
            // Отдельно от winws: другой механизм перехвата, и мешать их в одном
            // месте нельзя — одновременно они не работают (оба держат WinDivert).
            bridge.Register("own.state", msg => SendOwnState());

            // ---- служба Windows (P14)
            //
            // Четыре операции, каждая требует прав администратора. Состояние
            // читаем всегда: даже без прав надо видеть, работает ли служба —
            // иначе непонятно, почему кнопка питания заблокирована.
            bridge.Register("service.get", msg => RunInBackground("service-get", () => { SendServiceState(); PushState(); }));

            bridge.Register("service.install", msg =>
            {
                if (!EnsureElevation()) return;

                RunInBackground("svc-install", () =>
                {
                    ServiceResult result = ServiceManager.Install(Json.GetBool(msg, "auto", true));
                    SendServiceResult("install", result);
                });
            });

            bridge.Register("service.uninstall", msg =>
            {
                if (!EnsureElevation()) return;

                RunInBackground("svc-uninstall", () =>
                {
                    ServiceResult result = ServiceManager.Uninstall();
                    SendServiceResult("uninstall", result);
                });
            });

            bridge.Register("service.start", msg =>
            {
                if (!EnsureElevation()) return;

                RunInBackground("svc-start", () =>
                {
                    // Пока служба поднимает движок, наш собственный должен быть
                    // погашен: иначе два перехватчика подерутся за WinDivert
                    // и служба не запустится с внятной причиной.
                    StopEngineForService();

                    ServiceResult result = ServiceManager.Start();
                    SendServiceResult("start", result);
                });
            });

            bridge.Register("service.stop", msg =>
            {
                if (!EnsureElevation()) return;

                RunInBackground("svc-stop", () =>
                {
                    ServiceResult result = ServiceManager.Stop();
                    SendServiceResult("stop", result);
                });
            });

            bridge.Register("service.restart", msg =>
            {
                if (!EnsureElevation()) return;

                RunInBackground("svc-restart", () =>
                {
                    // Свой winws тоже держит WinDivert. Без этой остановки
                    // служба поднимется, но фильтр останется за нами: снаружи
                    // «служба работает», а обхода нет.
                    StopEngineForService();

                    ServiceResult result = ServiceManager.Restart();
                    SendServiceResult("restart", result);
                });
            });
            bridge.Register("own.start", msg =>
            {
                if (!EnsureElevation()) return;

                if (_zapret.State == ProtectionState.Running || _zapret.State == ProtectionState.Starting)
                {
                    _form.Bridge.Send(WebBridge.Msg("own.state",
                        "running", false,
                        "error", "сначала выключите обход на zapret: два перехватчика не работают вместе"));
                    return;
                }

                RunInBackground("own-start", () => StartOwnEngine(msg));
            });

            bridge.Register("own.stop", msg => StopOwnEngine());

            // Совместимость стратегий со своим движком (P10.5): список того,
            // что мы реально сможем исполнить, и честная причина для прочего.
            bridge.Register("own.compat", msg => RunInBackground("own-compat", SendOwnCompat));

            // Сравнение техник: прогнать все по очереди и показать, какая
            // реально пробивает DPI. Как подбор стратегий, но для своего движка.
            bridge.Register("own.compare", msg =>
            {
                if (!EnsureElevation()) return;

                if (_zapret.State == ProtectionState.Running || _zapret.State == ProtectionState.Starting)
                {
                    _form.Bridge.Send(WebBridge.Msg("own.compare",
                        "ok", false,
                        "error", "сначала выключите обход на zapret: два перехватчика не работают вместе"));
                    return;
                }

                RunDiag("own-compare", "сравнение техник", ct => RunCompareUi(ct), true);
            });

            // ---- Secure DNS (DoH) в браузерах
            //
            // Провайдер подменяет DNS, и браузер с системным резолвом приходит
            // на заглушку: обход работает, сайт не открывается (Firefox:
            // PR_CONNECT_RESET_ERROR). Это ровно то, что человек видит как
            // «не работает», поэтому переключатель должен быть под рукой.
            bridge.Register("browser.doh.get", msg => SendBrowserDoh());

            bridge.Register("browser.doh.enable", msg =>
            {
                string report = Core.BrowserDoh.Enable();
                Log.Info("BROWSER", "Secure DNS включён: " + report.Replace(Environment.NewLine, " | "));

                bridge.Send(WebBridge.Msg("browser.doh", "report", report, "changed", true));
                SendBrowserDoh();
            });

            bridge.Register("browser.doh.disable", msg =>
            {
                string report = Core.BrowserDoh.Disable();
                Log.Info("BROWSER", "Secure DNS выключен: " + report.Replace(Environment.NewLine, " | "));

                bridge.Send(WebBridge.Msg("browser.doh", "report", report, "changed", true));
                SendBrowserDoh();
            });

            // ---- системный DNS через свой локальный резолвер
            //
            // Windows 10 системного DoH не умеет, поэтому «включить DoH для всех
            // программ» = поднять локальный DNS, который ходит в DoH, и переключить
            // на него адаптер с интернетом. Discord и прочие приложения перестают
            // попадать на заглушку 198.18.x.
            bridge.Register("sysdns.get", msg => SendSystemDns());

            // ---- выбор DoH-сервера и личный список DoH
            //
            // Список из поставки лежит в assets/doh/servers.txt, личные строки —
            // в data/state/doh-user.txt. Выбранный сервер становится первым для
            // локального DNS-прокси, диагностики и браузерного Secure DNS.
            bridge.Register("doh.get", msg =>
            {
                Core.DohServers.Invalidate();
                SendDohState();
            });

            bridge.Register("doh.select", msg =>
            {
                string uri = Core.DohServers.NormalizeUri(Json.GetString(msg, "uri", ""));

                if (uri.Length == 0)
                {
                    SendDohState("Не понял адрес DoH-сервера.");
                    return;
                }

                RunInBackground("doh-select", () =>
                {
                    _settings.DohServer = uri;
                    _settings.Save();

                    ApplyDohSelection(uri);
                    bool flushed = DnsCache.TryFlush();

                    Log.Info("DNS", "выбран DoH-сервер: " + uri + (flushed ? ", кэш сброшен" : ""));

                    // Если браузерный Secure DNS уже включён нами — перенастраиваем
                    // его на новый адрес, иначе там остался бы старый шаблон.
                    bool browsersOn = false;
                    try
                    {
                        foreach (Core.BrowserInfo b in Core.BrowserDoh.Detect())
                            if (b.Installed && b.DohOn) { browsersOn = true; break; }
                    }
                    catch { }

                    string report = "";
                    if (browsersOn)
                    {
                        try { report = Core.BrowserDoh.Enable(); } catch { }
                        SendBrowserDoh();
                    }

                    SendDohState(report.Length > 0
                        ? "Выбран " + uri + ". Браузеры перенастроены."
                        : "Выбран " + uri + ".");
                    SendSystemDns();
                });
            });

            bridge.Register("doh.autopick", msg => StartDohAutopick(true));

            bridge.Register("doh.save", msg =>
            {
                string text = Json.GetString(msg, "text", "");
                int ignored;
                int count = Core.DohServers.SaveUserList(text, out ignored);

                // Выбранный сервер мог исчезнуть из личного списка — тогда он
                // остаётся допустимым URL и просто пробуется первым; список
                // перечитываем сразу, чтобы UI не показывал старое.
                Core.Doh.Reset();

                SendDohState("Личный список DoH сохранён: серверов " + count +
                    (ignored > 0 ? ", не распознано строк " + ignored : "") + ".");
            });

            // Ручной сброс кэша DNS: после правки hosts, смены DNS или когда
            // сайт «не открывается» непонятно почему. Права не нужны.
            bridge.Register("dns.flush", msg =>
            {
                string error = DnsCache.Flush();

                _form.Bridge.Send(WebBridge.Msg("dns.flushed",
                    "ok", error == null,
                    "message", error == null
                        ? "Кэш DNS сброшен"
                        : "Не получилось сбросить кэш DNS: " + error));
            });

            bridge.Register("sysdns.enable", msg =>
            {
                if (!EnsureElevation())
                {
                    bridge.Send(WebBridge.Msg("sysdns", "ok", false,
                        "error", "нужны права администратора: смена системного DNS"));
                    return;
                }

                RunInBackground("sysdns-on", () =>
                {
                    string error = _localDns.Start();

                    if (error != null)
                    {
                        bridge.Send(WebBridge.Msg("sysdns", "ok", false, "error", error));
                        return;
                    }

                    // Проверяем, что резолвер ОТВЕЧАЕТ, а не просто «порт открыт».
                    // Переключить систему на молчащий 127.0.0.1 — это оставить
                    // её без DNS вовсе, и человек будет думать на обход.
                    if (!_localDns.SelfCheck(8000))
                    {
                        _localDns.Stop();

                        Log.Error("DNS", "резолвер не ответил на самопроверку — системный DNS не меняем");

                        bridge.Send(WebBridge.Msg("sysdns", "ok", false,
                            "error", "локальный DNS не отвечает (DoH недоступен) — системный DNS " +
                                     "не переключён, интернет остался как был"));
                        return;
                    }

                    string dnsError = Core.SystemDns.Enable();

                    if (dnsError != null)
                    {
                        _localDns.Stop();
                        bridge.Send(WebBridge.Msg("sysdns", "ok", false, "error", dnsError));
                        return;
                    }

                    _settings.SystemDns = true;
                    _settings.Save();

                    // после смены DNS старые ответы живут в кэше: без сброса
                    // «включил, а не работает» — ровно этот случай
                    bool flushed = DnsCache.TryFlush();

                    Log.Info("DNS", "системный DoH включён: " + _localDns.StatusLine() +
                                    (flushed ? ", кэш сброшен" : ""));
                    _tray.Notify(AppInfo.Name, "Системный DNS переключён на DoH", ToolTipIcon.Info);

                    SendSystemDns();
                });
            });

            bridge.Register("sysdns.disable", msg =>
            {
                if (!EnsureElevation())
                {
                    bridge.Send(WebBridge.Msg("sysdns", "ok", false,
                        "error", "нужны права администратора: смена системного DNS"));
                    return;
                }

                RunInBackground("sysdns-off", () =>
                {
                    string error = Core.SystemDns.Disable();

                    if (error != null)
                    {
                        bridge.Send(WebBridge.Msg("sysdns", "ok", false, "error", error));
                        return;
                    }

                    _localDns.Stop();

                    _settings.SystemDns = false;
                    _settings.Save();

                    DnsCache.TryFlush();

                    Log.Info("DNS", "системный DoH выключен, вернул автоматический DNS");
                    SendSystemDns();
                });
            });

            // ---- язык интерфейса: словарь вшит в exe, наружу ничего не пишется
            bridge.Register("i18n.get", msg =>
            {
                string lang = NormalizeLanguage(Json.GetString(msg, "lang", _settings.Language));
                string dict = lang == "en" ? Resources.Text(Resources.EnglishDict) : "";

                bridge.Send(WebBridge.Msg("i18n",
                    "lang", lang,
                    "json", dict ?? ""));
            });

            // ---- трафик (по запросу, раз в секунду пока открыта главная)
            bridge.Register("net.speed", msg =>
            {
                NetStats current = NetStats.Sample();
                long down, up;
                NetStats.Rates(_lastNetSample, current, out down, out up);
                _lastNetSample = current;

                bridge.Send(WebBridge.Msg("net.speed",
                    "down", down,
                    "up", up,
                    "downText", NetStats.Format(down),
                    "upText", NetStats.Format(up),
                    "ok", _lastNetSample != null && current.BytesReceived > 0));
            });

            // ---- автозапуск
            bridge.Register("autostart.get", msg => PushAutoStart());
            bridge.Register("autostart.set", msg => SetAutoStart(Json.GetBool(msg, "enabled", false)));

            // ---- пресеты по процессам
            bridge.Register("presets.get", msg => PushPresets());

            bridge.Register("presets.enable", msg =>
            {
                _settings.ProcessPresets = Json.GetBool(msg, "enabled", _settings.ProcessPresets);
                _settings.Save();
                Log.Info("PRSET", "пресеты по процессам: " +
                                  (_settings.ProcessPresets ? "включены" : "выключены"));
                PushPresets();
            });

            bridge.Register("presets.set", msg =>
            {
                string id = Json.GetString(msg, "id", "");
                if (string.IsNullOrEmpty(id)) return;

                bool enabled = Json.GetBool(msg, "enabled", true);

                List<ProcessPreset> presets = _presets.Presets;
                foreach (ProcessPreset preset in presets)
                {
                    if (!string.Equals(preset.Id, id, StringComparison.OrdinalIgnoreCase)) continue;

                    preset.Enabled = enabled;
                    Log.Info("PRSET", "пресет «" + preset.Name + "» " + (enabled ? "включён" : "выключен"));
                }

                ProcessPresets.Save(presets, ProcessPresets.FilePath);
                _presets.Reload();
                PushPresets();
            });

            bridge.Register("presets.reload", msg =>
            {
                _presets.Reload();
                Log.Info("PRSET", "пресеты перечитаны с диска");
                PushPresets();
            });

            bridge.Register("presets.openFile", msg =>
            {
                if (!System.IO.File.Exists(ProcessPresets.FilePath))
                    ProcessPresets.Save(_presets.Presets, ProcessPresets.FilePath);

                OpenPath(ProcessPresets.FilePath);
            });

            // ---- генератор фейков: свой домен -> свой payload
            bridge.Register("fakes.generate", msg => RunInBackground("genfake", () =>
            {
                string sni = Json.GetString(msg, "sni", "");
                string type = Json.GetString(msg, "type", "tls");

                GeneratedFake fake = type == "quic"
                    ? FakeGenerator.QuicInitial(FakeGenerator.QuicSize, sni)
                    : FakeGenerator.TlsClientHello(sni, FakeGenerator.DefaultTlsSize);

                if (!fake.Valid)
                {
                    _form.Bridge.Send(WebBridge.Msg("fakes.generated",
                        "ok", false, "error", fake.Error ?? "не удалось собрать"));
                    return;
                }

                // Свои фейки — в data/state, а не в assets: обновление
                // программы перезаписывает assets целиком.
                string error;
                string path = FakeGenerator.Save(fake, Paths.UserFakesDir, out error);

                if (path == null)
                {
                    _form.Bridge.Send(WebBridge.Msg("fakes.generated",
                        "ok", false, "error", error));
                    return;
                }

                // библиотека кеширует индекс — иначе новый файл не появится в списке
                PayloadLibrary.Invalidate();

                Payload check = PayloadValidator.Inspect(path, "user");

                Log.Info("FAKE", "создан фейк " + System.IO.Path.GetFileName(path) + ": " + fake.Describe());

                _form.Bridge.Send(WebBridge.Msg("fakes.generated",
                    "ok", check.Valid,
                    "file", System.IO.Path.GetFileName(path),
                    "size", (long)fake.Size,
                    "sni", fake.Sni,
                    "keyShare", fake.KeyShare ?? "",
                    "type", fake.Kind == PayloadKind.QuicInitial ? "quic" : "tls",
                    "source", "сгенерирован",
                    "folder", "data/state/fakes-user",
                    "reason", check.Valid ? "" : check.InvalidReason));
            }));

            // ---- снять настоящий ClientHello / QUIC Initial с сайта
            bridge.Register("fakes.capture", msg => RunInBackground("capturefake", () =>
            {
                string sni = Json.GetString(msg, "sni", "");
                string type = Json.GetString(msg, "type", "tls");

                CaptureResult capture = FakeCapture.Capture(sni, type);

                if (!capture.Ok)
                {
                    _form.Bridge.Send(WebBridge.Msg("fakes.generated",
                        "ok", false,
                        "error", capture.Error ?? "не удалось снять фейк"));
                    return;
                }

                string error;
                string path = FakeCapture.SaveToUserFakes(capture, out error);

                if (path == null)
                {
                    _form.Bridge.Send(WebBridge.Msg("fakes.generated",
                        "ok", false, "error", error));
                    return;
                }

                PayloadLibrary.Invalidate();
                Payload check = PayloadValidator.Inspect(path, "user");

                Log.Info("FAKE", "снят фейк " + System.IO.Path.GetFileName(path) +
                                 ": " + capture.Source +
                                 (capture.Detail.Length > 0 ? " (" + capture.Detail + ")" : ""));

                _form.Bridge.Send(WebBridge.Msg("fakes.generated",
                    "ok", check.Valid,
                    "captured", true,
                    "file", System.IO.Path.GetFileName(path),
                    "size", (long)capture.Data.Length,
                    "sni", capture.Sni ?? "",
                    "keyShare", "",
                    "type", capture.Kind == PayloadKind.QuicInitial ? "quic" : "tls",
                    "source", capture.Source ?? "",
                    "detail", capture.Detail ?? "",
                    "folder", "data/state/fakes-user",
                    "reason", check.Valid ? "" : check.InvalidReason));
            }));

            // ---- проверка «фейк/домен → какие сайты доступны»
            bridge.Register("fakes.check", msg =>
            {
                if (!EnsureElevation())
                {
                    _form.Bridge.Send(WebBridge.Msg("fakes.check",
                        "running", false, "ok", false,
                        "error", "проверка поднимает свой движок и нужны права администратора"));
                    return;
                }

                if (OwnEngineRunning())
                {
                    _form.Bridge.Send(WebBridge.Msg("fakes.check",
                        "running", false, "ok", false,
                        "error", "сначала остановите свой движок — проверка запускает его сама"));
                    return;
                }

                RunDiag("fake-check", "проверка фейка",
                    ct => RunFakeCheckUi(msg, ct), true);
            });
            bridge.Register("fakes.check.cancel", msg => CancelDiag());

            // ---- списки
            bridge.Register("lists.get", msg =>
            {
                string kind = Json.GetString(msg, "kind", "general");
                SendList(kind);
            });

            bridge.Register("lists.catalog", msg => SendListCatalog());

            // Восстановить списки из вшитой копии: без сети, вручную.
            // Нужно, когда GitHub недоступен или файл испорчен правкой.
            bridge.Register("lists.restoreBundled", msg =>
            {
                RunInBackground("lists-bundled", () =>
                {
                    List<RestoreEntry> entries = BundledLists.Restore();

                    int restored = 0;                    List<object> details = new List<object>();

                    foreach (RestoreEntry entry in entries)
                    {
                        if (entry.Restored) restored++;

                        details.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                        {
                            { "file", entry.File },
                            { "restored", entry.Restored },
                            { "reason", entry.Reason ?? "" }
                        });
                    }

                    string message = restored > 0
                        ? "восстановлено из бандла: " + restored + " · всего в бандле " + BundledLists.Describe()
                        : "восстанавливать нечего: все списки на месте (в бандле " + BundledLists.Describe() + ")";

                    _form.Bridge.Send(WebBridge.Msg("lists.bundled",
                        "ok", true,
                        "restored", (long)restored,
                        "message", message,
                        "items", details));

                    SendListCatalog();
                    SendIpsetState();
                });
            });

            // Проверить, есть ли на сервере новые версии списков. Ничего не пишет:
// человек должен видеть «актуально» или «на сервере 33340, у вас 33336»,
// а не гадать, стоит ли жать «Обновить».
            bridge.Register("lists.checkUpdates", msg =>
            {
                RunInBackground("lists-check", () =>
                {
                    List<ListsUpdater.ListUpdate> updates = ListsUpdater.CheckUpdates(
                        line => SendUpdateStatus(new UpdateResult { Ok = true, Message = line }));

                    List<object> items = new List<object>();
                    int outdated = 0, unreachable = 0;

                    foreach (ListsUpdater.ListUpdate update in updates)
                    {
                        if (update.Changed) outdated++;
                        if (!update.Reachable) unreachable++;

                        items.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                        {
                            { "name", update.Name },
                            { "file", update.File },
                            { "reachable", update.Reachable },
                            { "changed", update.Changed },
                            { "local", (long)update.LocalLines },
                            { "remote", (long)update.RemoteLines },
                            { "note", update.Note ?? "" }
                        });
                    }

                    string summary;

                    if (unreachable == updates.Count)
                        summary = "сервер недоступен — работаем на вшитых списках, это нормально";
                    else if (outdated == 0)
                        summary = "все списки актуальны";
                    else
                        summary = "есть обновления: " + outdated + " из " + updates.Count;

                    _form.Bridge.Send(WebBridge.Msg("lists.updates",
                        "ok", true,
                        "summary", summary,
                        "outdated", (long)outdated,
                        "items", items));
                });
            });

            bridge.Register("lists.save", msg =>
            {
                string kind = Json.GetString(msg, "kind", "general");
                string text = Json.GetString(msg, "text", "");
                SaveList(kind, text);
            });

            bridge.Register("lists.updateIpset", msg => RunInBackground("ipset", () =>
            {
                UpdateResult r = ListsUpdater.UpdateIpset();
                SendUpdateStatus(r);
                SendIpsetState();
            }));

            bridge.Register("lists.updateExclude", msg => RunInBackground("exclude", () =>
            {
                UpdateResult r = ListsUpdater.UpdateExcludeDomains();
                SendUpdateStatus(r);
                SendList("exclude");
            }));

            bridge.Register("lists.updateIpsetExclude", msg => RunInBackground("ipsecexcl", () =>
            {
                UpdateResult r = ListsUpdater.UpdateIpsetExclude();
                SendUpdateStatus(r);
            }));

            // ---- инструменты списков: статистика и дубли
            bridge.Register("lists.stats", msg =>
            {
                string text = Json.GetString(msg, "text", "");
                string kind = Json.GetString(msg, "kind", "general");

                HostlistManager.ListStats stats = HostlistManager.Stats(text);
                ListKind info = ListCatalog.Find(kind);

                bridge.Send(WebBridge.Msg("lists.stats",
                    "kind", kind,
                    "stats", stats.Summary() + (info != null && info.Cidr ? " · формат: адреса и CIDR" : " · формат: домены"),
                    "duplicates", (long)stats.Duplicates,
                    "invalid", ToObjects(stats.InvalidSample)));
            });

            bridge.Register("lists.dedupe", msg =>
            {
                string text = Json.GetString(msg, "text", "");

                HostlistManager.ListStats before = HostlistManager.Stats(text);
                string cleaned = HostlistManager.Dedupe(text);
                HostlistManager.ListStats after = HostlistManager.Stats(cleaned);

                Log.Info("LIST", "список: убраны дубли — было " + before.Summary() + ", стало " + after.Summary());

                bridge.Send(WebBridge.Msg("lists.edited",
                    "kind", Json.GetString(msg, "kind", "general"),
                    "text", cleaned,
                    "summary", "было: " + before.Summary() + " · стало: " + after.Summary() +
                               " · не забудьте «Сохранить в hosts»"));
            });

            // ---- фейки
            bridge.Register("fakes.scan", msg => RunInBackground("fakes", SendFakes));
            bridge.Register("fakes.search", msg =>
            {
                string query = Json.GetString(msg, "query", "");
                SendFakesSearch(query);
            });

            // Список QUIC-фейков для ручного выбора в карточке своего движка.
            // Без пересканирования: библиотека уже в кеше, а полный скан 1700
            // файлов при каждом открытии экрана недопустим.
            bridge.Register("fakes.quic", msg => RunInBackground("fakes-quic", () =>
            {
                List<object> items = new List<object>();

                try
                {
                    foreach (Payload p in PayloadLibrary.Shared().ByKind(PayloadKind.QuicInitial))
                    {
                        items.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                        {
                            { "file", p.File },
                            { "sni", p.Sni ?? "" },
                            { "source", p.Source ?? "" },
                            { "valid", p.Valid },
                            { "kindCode", p.Kind.ToString() },
                            { "kind", Payload.KindName(p.Kind) }
                        });
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn("FAKE", "список QUIC-фейков: " + ex.Message);
                }

                _form.Bridge.Send(WebBridge.Msg("fakes.quic",
                    "items", items,
                    "selected", _settings.OwnQuicFake,
                    "total", (long)items.Count));
            }));

            // ---- hosts
            bridge.Register("hosts.apply", msg =>
            {
                bool verify = Json.GetBool(msg, "verify", true);

                // hosts лежит в System32 — запись требует прав администратора
                if (!EnsureElevation()) return;

                RunInBackground("hosts-apply", () => ApplyHostsUi(verify));
            });
            bridge.Register("hosts.reset", msg =>
            {
                if (!EnsureElevation()) return;

                RunInBackground("hosts-reset", () =>
                {
                    string error = HostsFile.ResetToDefault();

                    if (error != null)
                    {
                        SendHosts(false, true, "Не получилось: " + error, null);
                        _tray.Notify(AppInfo.Name, "hosts: " + error, ToolTipIcon.Error);
                        return;
                    }

                    Log.Info("HOSTS", "hosts пересоздан с нуля");

                    bool flushed = DnsCache.TryFlush();

                    SendHosts(true, false,
                        "hosts пересоздан: только localhost. Прежнее — через «Восстановить»" +
                        (flushed ? " · кэш DNS сброшен" : " · кэш DNS не сброшен"), null);
                    _tray.Notify(AppInfo.Name, "hosts пересоздан с нуля", ToolTipIcon.Info);
                });
            });

            bridge.Register("hosts.check", msg => RunInBackground("hosts-check", CheckHostsUi));

            // ---- редактор hosts: текст целиком, проверка, дубли, фиксы
            //
            // Человек должен видеть файл и править его руками; программа только
            // подсказывает (дубли, конфликты) и убирает мусор. Поэтому отдаём
            // весь текст, а не «умную» модель.
            bridge.Register("hosts.raw.get", msg => SendHostsRaw());

            bridge.Register("hosts.raw.save", msg =>
            {
                string text = Json.GetString(msg, "text", "");

                if (!EnsureElevation())
                {
                    bridge.Send(WebBridge.Msg("hosts.raw", "ok", false,
                        "error", "нужны права администратора: hosts лежит в System32"));
                    return;
                }

                RunInBackground("hosts-raw-save", () =>
                {
                    string error = HostsFile.Apply(text);

                    if (error != null)
                    {
                        bridge.Send(WebBridge.Msg("hosts.raw", "ok", false, "error", error));
                        _tray.Notify(AppInfo.Name, "hosts: " + error, ToolTipIcon.Error);
                        return;
                    }

                    Log.Info("HOSTS", "hosts сохранён из редактора");

                    // без сброса кэша система продолжит отдавать старые адреса,
                    // и правка будет выглядеть несработавшей
                    bool flushed = DnsCache.TryFlush();

                    SendHostsRaw();
                    SendHosts(true, false,
                        "hosts сохранён вручную" + (flushed ? " · кэш DNS сброшен" : " · кэш DNS не сброшен"),
                        null);
                });
            });

            bridge.Register("hosts.dedupe", msg =>
            {
                string text = Json.GetString(msg, "text", "");
                string cleaned = HostsEditor.Dedupe(text);

                HostsReport before = HostsEditor.Analyze(text);
                HostsReport after = HostsEditor.Analyze(cleaned);

                Log.Info("HOSTS", "убраны дубли: " + before.Summary() + " → " + after.Summary());

                bridge.Send(WebBridge.Msg("hosts.edited",
                    "text", cleaned,
                    "summary", "было: " + before.Summary() + " · стало: " + after.Summary()));
            });

            bridge.Register("hosts.fixes", msg => SendHostsFixes());

            // Обновить все известные наборы фиксов из сети.
            //
            // Отдельная кнопка, а не «качаем при каждом применении»: применение
            // должно быть мгновенным и работать без сети — ровно в той
            // ситуации, когда hosts и нужен. Свежесть обновляют осознанно.
            bridge.Register("hosts.fixes.update", msg =>
            {
                RunInBackground("hosts-update", () =>
                {
                    List<HostsFixes.UpdateResult> results = HostsFixes.UpdateAll();

                    List<object> items = new List<object>();

                    foreach (HostsFixes.UpdateResult r in results)
                    {
                        items.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                        {
                            { "id", r.Id },
                            { "name", r.Name },
                            { "ok", r.Ok },
                            { "lines", (long)r.Lines },
                            { "origin", r.Origin ?? "" },
                            { "error", r.Error ?? "" }
                        });
                    }

                    int ok = 0;
                    foreach (HostsFixes.UpdateResult r in results) if (r.Ok) ok++;

                    bridge.Send(WebBridge.Msg("hosts.fixes.updated",
                        "items", items,
                        "ok", (long)ok,
                        "total", (long)results.Count));

                    // список перечитываем: у наборов поменялось «скачан такой-то
                    // датой», и без этого человек видит старые подписи
                    SendHostsFixes();
                });
            });

            // Применяем сохранённый набор: кэш → поставка. Сеть здесь не нужна
            // и нежелательна — человек нажал «применить», а не «обновить».
            bridge.Register("hosts.source.apply", msg =>
            {
                string id = Json.GetString(msg, "id", "");
                string text = Json.GetString(msg, "text", "");

                HostsSource source = HostsFixes.FindSource(id);

                if (source == null)
                {
                    bridge.Send(WebBridge.Msg("hosts.edited", "text", text,
                        "summary", "источник не найден: " + id));
                    return;
                }

                RunInBackground("hosts-source", () =>
                {
                    string origin;
                    string downloaded = HostsFixes.Read(source, out origin);

                    if (downloaded == null)
                    {
                        Log.Warn("HOSTS", "набор " + source.Name + " недоступен: " + origin);

                        bridge.Send(WebBridge.Msg("hosts.edited", "text", text,
                            "summary", "«" + source.Name + "»: " + origin +
                                       " · нажмите «Обновить наборы» или выберите вшитый вариант"));
                        return;
                    }

                    Log.Info("HOSTS", "набор «" + source.Name + "»: " + origin +
                                      ", " + downloaded.Length + " символов");

                    // Разбираем скачанное тем же парсером, что и обычные записи:
                    // один набор правил на всё, иначе источники и ручной ввод
                    // начнут расходиться в поведении.
                    HostsReport report = new HostsReport();
                    List<HostsRow> rows = HostsEditor.Parse(downloaded, report);

                    List<KeyValuePair<string, string>> entries = new List<KeyValuePair<string, string>>();

                    foreach (HostsRow row in rows)
                        foreach (string host in row.Hosts)
                            entries.Add(new KeyValuePair<string, string>(row.Ip, host));

                    if (entries.Count == 0)
                    {
                        bridge.Send(WebBridge.Msg("hosts.edited", "text", text,
                            "summary", "«" + source.Name + "» скачан, но записей в нём нет"));
                        return;
                    }

                    string updated = HostsEditor.AddEntries(text, source.Name, entries);

                    HostsReport before = HostsEditor.Analyze(text);
                    HostsReport after = HostsEditor.Analyze(updated);

                    bridge.Send(WebBridge.Msg("hosts.edited",
                        "text", updated,
                        "summary", "«" + source.Name + "»: записей в источнике " + entries.Count +
                                   ", имён было " + before.UniqueHosts + " → стало " + after.UniqueHosts +
                                   " · не забудьте «Сохранить в hosts»"));
                });
            });

            bridge.Register("hosts.fix.apply", msg =>
            {
                string id = Json.GetString(msg, "id", "");
                string text = Json.GetString(msg, "text", "");

                HostsFix fix = HostsFixes.FindAny(id);

                if (fix == null)
                {
                    bridge.Send(WebBridge.Msg("hosts.edited", "text", text,
                        "summary", "фикс не найден: " + id));
                    return;
                }

                string updated = HostsEditor.AddEntries(text, fix.Name, fix.Entries);

                bridge.Send(WebBridge.Msg("hosts.edited",
                    "text", updated,
                    "summary", "фикс «" + fix.Name + "» применён, записей " + fix.Count +
                               " · не забудьте «Сохранить в hosts»"));
            });

            // ---- свои наборы hosts
            //
            // Человек вставляет кусок hosts (или несколько строк `адрес имя`) и
            // сохраняет его как набор: дальше он применяется одной галочкой,
            // как остальные. Без этого каждый раз приходится лезть в редактор
            // и вспоминать, какие строки он добавлял в прошлый раз.
            bridge.Register("hosts.fix.save", msg =>
            {
                string id = Json.GetString(msg, "id", "");
                string name = Json.GetString(msg, "name", "");
                string note = Json.GetString(msg, "note", "");
                string lines = Json.GetString(msg, "lines", "");

                string result = HostsFixes.SaveCustom(id, name, note, lines);

                bool ok = result != null && result.StartsWith("user-", StringComparison.Ordinal);

                bridge.Send(WebBridge.Msg("hosts.fix.saved",
                    "ok", ok,
                    "id", ok ? result : "",
                    "error", ok ? "" : (result ?? "не сохранил")));

                SendHostsFixes();
            });

            bridge.Register("hosts.fix.delete", msg =>
            {
                string id = Json.GetString(msg, "id", "");

                string error = HostsFixes.DeleteCustom(id);

                bridge.Send(WebBridge.Msg("hosts.fix.deleted",
                    "ok", error == null,
                    "id", id,
                    "error", error ?? ""));

                SendHostsFixes();
            });

            // Несколько выбранных сразу: галочки в интерфейсе, одно применение.
            //
            // Почему одной операцией, а не N вызовами: статические фиксы
            // добавляются мгновенно, а скачиваемые требуют сети, и N запросов
            // подряд — это N ожиданий и N промежуточных состояний в редакторе.
            // Здесь всё складывается в один текст и один отчёт.
            bridge.Register("hosts.fixes.applyMany", msg =>
            {
                string text = Json.GetString(msg, "text", "");
                List<string> ids = new List<string>();

                List<object> raw = Json.GetArray(msg, "ids");
                if (raw != null)
                    foreach (object item in raw)
                    {
                        string id = item as string;
                        if (!string.IsNullOrEmpty(id)) ids.Add(id);
                    }

                if (ids.Count == 0)
                {
                    bridge.Send(WebBridge.Msg("hosts.edited", "text", text,
                        "summary", "ничего не выбрано"));
                    return;
                }

                RunInBackground("hosts-fixes", () =>
                {
                    string current = text;
                    List<string> done = new List<string>();
                    List<string> failed = new List<string>();
                    List<string> clashes = new List<string>();

                    foreach (string id in ids)
                    {
                        HostsFix fix = HostsFixes.FindAny(id);

                        if (fix != null)
                        {
                            int before = CountHosts(current);
                            List<string> fixClash;

                            current = HostsEditor.AddEntries(current, fix.Name, fix.Entries, out fixClash);
                            int added = CountHosts(current) - before;

                            done.Add(fix.Name + (added > 0 ? " +" + added : " (уже было)"));

                            foreach (string c in fixClash) clashes.Add(fix.Name + ": " + c);
                            continue;
                        }

                        HostsSource source = HostsFixes.FindSource(id);

                        if (source == null)
                        {
                            failed.Add(id + ": не найден");
                            continue;
                        }

                        string origin;
                        string downloaded = HostsFixes.Read(source, out origin);

                        if (downloaded == null)
                        {
                            failed.Add(source.Name + ": " + origin);
                            continue;
                        }

                        done.Add(source.Name + " [" + origin + "]");

                        HostsReport report = new HostsReport();
                        List<HostsRow> rows = HostsEditor.Parse(downloaded, report);

                        List<KeyValuePair<string, string>> entries =
                            new List<KeyValuePair<string, string>>();

                        foreach (HostsRow row in rows)
                            foreach (string host in row.Hosts)
                                entries.Add(new KeyValuePair<string, string>(row.Ip, host));

                        if (entries.Count == 0)
                        {
                            failed.Add(source.Name + ": записей не найдено");
                            continue;
                        }

                        int was = CountHosts(current);
                        List<string> sourceClash;

                        current = HostsEditor.AddEntries(current, source.Name, entries, out sourceClash);
                        int got = CountHosts(current) - was;

                        done.Add(source.Name + " +" + got + " из " + entries.Count);

                        foreach (string c in sourceClash) clashes.Add(source.Name + ": " + c);
                    }

                    HostsReport before2 = HostsEditor.Analyze(text);
                    HostsReport after2 = HostsEditor.Analyze(current);

                    List<string> parts = new List<string>();

                    if (done.Count > 0) parts.Add("добавлено: " + string.Join(", ", done.ToArray()));
                    if (failed.Count > 0) parts.Add("не вышло: " + string.Join(", ", failed.ToArray()));

                    // Конфликт — это не «уже было»: имя уже привязано к другому
                    // адресу, и наш вариант НЕ применился. Молчать об этом нельзя:
                    // человек отметил два набора, ждёт оба, а получил один.
                    //
                    // Но и вываливать сотню имён в одну строку нельзя — отчёт
                    // перестанет читаться, и его пролистают. Показываем первые
                    // три, остальные считаем числом: полный список есть в логе.
                    if (clashes.Count > 0)
                    {
                        parts.Add("уже были привязаны иначе (оставлено прежнее): " +
                                  HostsEditor.DescribeClashes(clashes));
                    }

                    parts.Add("имён " + before2.UniqueHosts + " → " + after2.UniqueHosts);
                    parts.Add("не забудьте «Сохранить в hosts»");

                    Log.Info("HOSTS", "мультивыбор фиксов: " + string.Join(" | ", parts.ToArray()));

                    // В интерфейс — три имени, в лог — все: если человек захочет
                    // разобраться, почему запись не применилась, ему нужен полный
                    // список, а не обрезанный.
                    if (clashes.Count > 0)
                        Log.Info("HOSTS", "конфликтов " + clashes.Count + ": " +
                                          string.Join(" | ", clashes.ToArray()));

                    bridge.Send(WebBridge.Msg("hosts.edited",
                        "text", current,
                        "summary", string.Join(" · ", parts.ToArray()),
                        "partial", failed.Count > 0 || clashes.Count > 0));
                });
            });
            bridge.Register("hosts.restore", msg =>
            {
                if (!EnsureElevation()) return;
                RunInBackground("hosts-restore", RestoreHostsUi);
            });

            // ---- паки исправлений: то, что добавляется к обходу, а не к hosts
            //
            // Здесь живут случаи, которые адресом не лечатся: игра, у которой
            // DPI режет первое UDP-рукопожатие, или домены, которые провайдер
            // режет по имени. Каждый пак знает свой вид и применяется своим
            // способом — притворяться, что всё это «записи в hosts», значит
            // врать о том, что произойдёт.
            bridge.Register("fixes.list", msg => SendFixPacks());

            bridge.Register("fixes.apply", msg =>
            {
                List<string> ids = new List<string>();

                List<object> raw = Json.GetArray(msg, "ids");
                if (raw != null)
                    foreach (object item in raw)
                    {
                        string id = item as string;
                        if (!string.IsNullOrEmpty(id)) ids.Add(id);
                    }

                if (ids.Count == 0)
                {
                    bridge.Send(WebBridge.Msg("fixes.applied", "ok", false,
                        "summary", "ничего не выбрано"));
                    return;
                }

                RunInBackground("fixes-apply", () =>
                {
                    List<string> done = new List<string>();
                    List<string> failed = new List<string>();
                    List<string> created = new List<string>();

                    foreach (string id in ids)
                    {
                        FixPack pack = null;

                        foreach (FixPack candidate in FixPacks.Load())
                            if (string.Equals(candidate.Id, id, StringComparison.OrdinalIgnoreCase))
                                pack = candidate;

                        if (pack == null) { failed.Add(id + ": не найден"); continue; }

                        if (pack.IsHostlist)
                        {
                            int added;
                            int alreadyThere;

                            string error = FixPacks.ApplyHostlist(pack, out added, out alreadyThere);

                            if (error != null) { failed.Add(pack.Name + ": " + error); continue; }

                            done.Add(added > 0
                                ? pack.Name + " +" + added + " доменов"
                                : pack.Name + " (уже было " + alreadyThere + ")");

                            continue;
                        }

                        if (pack.IsStrategy)
                        {
                            Strategy baseStrategy = _zapret.Strategies.Find(_settings.StrategyId);

                            if (baseStrategy == null)
                            {
                                failed.Add(pack.Name + ": не выбрана стратегия — сначала выберите её на главной");
                                continue;
                            }

                            string error;
                            Strategy built = FixPacks.BuildStrategy(pack, baseStrategy, out error);

                            if (built == null) { failed.Add(pack.Name + ": " + error); continue; }

                            string newId = "fix." + pack.Id;

                            string written = _zapret.SaveCustomStrategy(
                                built, newId, built.Name, built.Note);

                            if (!string.Equals(written, newId, StringComparison.Ordinal))
                            {
                                failed.Add(pack.Name + ": " + written);
                                continue;
                            }

                            created.Add(newId);
                            done.Add(pack.Name + " → стратегия «" + built.Name + "»");
                            continue;
                        }

                        failed.Add(pack.Name + ": неизвестный вид «" + pack.Kind + "»");
                    }

                    List<string> parts = new List<string>();

                    if (done.Count > 0) parts.Add(string.Join(", ", done.ToArray()));
                    if (failed.Count > 0) parts.Add("не вышло: " + string.Join(", ", failed.ToArray()));

                    // Стратегия не выбирается сама: человек должен видеть, что
                    // именно появилось, и сам решить, включать ли. Иначе «нажал
                    // фикс» молча меняет то, чем он пользуется.
                    if (created.Count > 0)
                        parts.Add("новая стратегия в списке на главной — выберите её, чтобы включить");

                    Log.Info("FIX", "паки: " + string.Join(" | ", parts.ToArray()));

                    bridge.Send(WebBridge.Msg("fixes.applied",
                        "ok", failed.Count == 0,
                        "summary", string.Join(" · ", parts.ToArray()),
                        "created", created));

                    SendFixPacks();
                });
            });

            // Убрать только наш блок, сохранив записи пользователя. Это то, что
            // нужно, когда hosts после «Обновить» ломает именно обход: бэкап
            // может быть старее, а чужие записи трогать нельзя.
            bridge.Register("hosts.clean", msg =>
            {
                if (!EnsureElevation()) return;

                RunInBackground("hosts-clean", () =>
                {
                    string error = HostsFile.RemoveBlock();

                    if (error != null)
                    {
                        SendHosts(false, true, "Не получилось: " + error, null);
                        _tray.Notify(AppInfo.Name, "hosts: " + error, ToolTipIcon.Error);
                        return;
                    }

                    Log.Info("HOSTS", "блок AutoZapret убран");

                    bool flushed = DnsCache.TryFlush();

                    SendHosts(true, false,
                        "Блок AutoZapret убран, ваши записи на месте" +
                        (flushed ? " · кэш DNS сброшен" : " · кэш DNS не сброшен"), null);
                    _tray.Notify(AppInfo.Name, "hosts очищен от записей AutoZapret", ToolTipIcon.Info);
                });
            });

            // ---- автопилот
            bridge.Register("auto.state", msg => SendAutoState());
            bridge.Register("auto.toggle", msg =>
            {
                bool enabled = Json.GetBool(msg, "enabled", false);

                if (enabled)
                {
                    // Автопилот перезапускает winws и оценивает стратегии по
                    // probe. Своим движком он не управляет, и делать вид, что
                    // управляет, значит однажды подменить исполнителя молча.
                    if (KindOf(_settings.EngineKind) == EngineKind.Own)
                    {
                        _tray.Notify(AppInfo.Name,
                            "Автопилот работает только с zapret. Переключите движок в настройках",
                            ToolTipIcon.Warning);
                        SendAutoState();
                        return;
                    }

                    if (_zapret.State != ProtectionState.Running)
                    {
                        _tray.Notify(AppInfo.Name,
                            "Сначала включите обход — автопилот работает с запущенным обходом",
                            ToolTipIcon.Warning);
                        SendAutoState();
                        return;
                    }

                    _autoPilot.Start(_settings.StrategyId);
                    _settings.AutoPilot = true;
                }
                else
                {
                    _autoPilot.Stop();
                    _settings.AutoPilot = false;
                }

                _settings.Save();
                SendAutoState();
            });

            // ---- прокси
            bridge.Register("proxy.state", msg => SendProxyState());

            // Подобрать свободный порт рядом с текущим. Нужен, когда Windows
            // зарезервировала порт (Hyper-V/WinNAT): в netstat пусто, а bind
            // отвечает «Доступ запрещён». Пробуем реальным bind и сразу
            // применяем (работающий прокси перезапускается на новом порту).
            bridge.Register("proxy.freePort", msg =>
            {
                RunInBackground("proxy-free-port", () =>
                {
                    string host = Settings.NormalizeHost(
                        Json.GetString(msg, "host", _settings.ProxyHost));
                    int from = (int)Json.GetInt(msg, "from", _settings.ProxyPort);

                    int port = TgProxyServer.FindFreePort(host, from);

                    if (port <= 0)
                    {
                        if (!_exiting)
                            _form.Bridge.Send(WebBridge.Msg("proxy.freePortResult",
                                "ok", false,
                                "error", "Не нашёл свободный порт в диапазоне 1024-65535"));
                        return;
                    }

                    bool endpointChanged = port != _settings.ProxyPort || host != _settings.ProxyHost;
                    bool wasRunning = _proxy.IsRunning;

                    _settings.ProxyPort = port;
                    _settings.ProxyHost = host;
                    _settings.Save();

                    if (endpointChanged && wasRunning) RestartProxyForEndpoint();

                    if (!_exiting)
                    {
                        _form.Bridge.Send(WebBridge.Msg("proxy.freePortResult",
                            "ok", true,
                            "port", (long)port,
                            "host", host));
                        PushState();
                        SendProxyState();
                    }
                });
            });

            bridge.Register("proxy.toggle", msg =>
            {
                if (Interlocked.CompareExchange(ref _proxyChanging, 1, 0) != 0) return;
                RunInBackground("proxy-toggle", () =>
                {
                    try
                    {
                        bool enabled = Json.GetBool(msg, "enabled", false);
                        if (enabled && !_proxy.IsRunning && !_exiting) StartProxy();
                        else if (!enabled) StopProxy();
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _proxyChanging, 0);
                        if (!_exiting) SendProxyState();
                    }
                });
            });
            bridge.Register("proxy.copyLink", msg =>
            {
                try
                {
                    Clipboard.SetText(_settings.BuildProxyLink(_proxy.IsRunning ? _proxy.Port : null));
                    _tray.Notify(AppInfo.Name, "Ссылка скопирована", ToolTipIcon.Info);
                }
                catch (Exception ex) { Log.Warn("PROXY", "буфер обмена: " + ex.Message); }
            });
            bridge.Register("proxy.openLink", msg =>
            {
                try
                {
                    Process.Start(new ProcessStartInfo(_settings.BuildProxyLink(_proxy.IsRunning ? _proxy.Port : null)) { UseShellExecute = true });
                }
                catch (Exception ex) { Log.Warn("PROXY", "открыть ссылку: " + ex.Message); }
            });
            bridge.Register("proxy.test", msg =>
            {
                if (Interlocked.CompareExchange(ref _proxyTesting, 1, 0) != 0) return;
                RunInBackground("proxy-test", () =>
                {
                    try { RunProxyTestUi(); }
                    finally { Interlocked.Exchange(ref _proxyTesting, 0); }
                });
            });

            // ---- HTTP-прокси для программ (HTTPS_PROXY / CONNECT)
            //
            // Каждое действие обязано ответить: кнопка, оставшаяся в «…»,
            // снаружи неотличима от «программа зависла».
            bridge.Register("httpproxy.state", msg => SendHttpProxyState());

            bridge.Register("httpproxy.toggle", msg =>
            {
                bool enabled = Json.GetBool(msg, "enabled", !_settings.HttpProxyEnabled);
                bool applyEnv = Json.GetBool(msg, "applyEnv", false);

                RunInBackground("httpproxy-toggle", () =>
                {
                    if (enabled)
                    {
                        string error = StartHttpProxy();

                        if (error != null)
                        {
                            // Порт занят — самая частая причина. Говорим это
                            // словами и с номером порта: «не удалось» без
                            // порта отправляет искать причину в стратегии.
                            _form.Bridge.Send(WebBridge.Msg("httpproxy.result",
                                "ok", false,
                                "error", error,
                                "message", "Прокси не запустился: " + error));
                            SendHttpProxyState();
                            return;
                        }

                        _settings.HttpProxyEnabled = true;
                        _settings.Save();
                        _httpProxyEnvStale = false;

                        if (applyEnv)
                        {
                            string envError = ApplyHttpProxyEnv(false, 0);

                            if (envError != null)
                                _form.Bridge.Send(WebBridge.Msg("httpproxy.result",
                                    "ok", false,
                                    "error", envError,
                                    "message", "Прокси запущен, но прописать его в систему не удалось: " + envError));
                            else
                            {
                                SendHttpProxyEnvState();
                                _form.Bridge.Send(WebBridge.Msg("httpproxy.result",
                                    "ok", true,
                                    "message", "Прокси включён и прописан в систему — перезапустите программы, чтобы они увидели настройку"));
                            }
                        }

                        _tray.Notify(AppInfo.Name,
                            "HTTP-прокси слушает 127.0.0.1:" + _settings.HttpProxyPort, ToolTipIcon.Info);
                    }
                    else
                    {
                        // Порядок важен: сначала снимаем переменные окружения,
                        // потом гасим прокси. Наоборот — окно, в котором
                        // программы идут на уже мёртвый порт.
                        bool envCleared = HttpProxyEnvIsOurs();
                        string envError = null;

                        if (envCleared) envError = ClearHttpProxyEnv("прокси выключен", false);

                        StopHttpProxy();

                        _settings.HttpProxyEnabled = false;
                        _settings.Save();

                        if (envError != null)
                        {
                            // Снять не удалось — это опасно, и молчать нельзя:
                            // в системе остался адрес мёртвого порта.
                            _form.Bridge.Send(WebBridge.Msg("httpproxy.result",
                                "ok", false,
                                "error", envError,
                                "message", "Прокси выключен, но переменные окружения снять не удалось: " +
                                           envError + " — программы не выйдут в интернет, пока их не убрать"));
                        }
                        else if (envCleared)
                        {
                            _tray.Notify(AppInfo.Name,
                                "Переменные HTTPS_PROXY/HTTP_PROXY сняты — прокси выключен",
                                ToolTipIcon.Info);
                        }
                    }

                    SendHttpProxyState();
                });
            });

            // Порт и адрес меняются только перезапуском: слушающий сокет
            // привязан к порту на момент старта.
            bridge.Register("httpproxy.set", msg =>
            {
                int port = (int)Json.GetInt(msg, "port", _settings.HttpProxyPort);
                string bind = Json.GetString(msg, "bind", _settings.HttpProxyBind);
                bool doh = Json.GetBool(msg, "doh", _settings.HttpProxyDoh);

                RunInBackground("httpproxy-set", () =>
                {
                    int oldPort = _settings.HttpProxyPort;
                    bool portChanged = port != oldPort;

                    // Были ли переменные прописаны на СТАРЫЙ порт — проверяем
                    // ДО сохранения новых настроек: после смены порта старый
                    // адрес перестаёт считаться «нашим», и без этого он бы
                    // записался в «прежнее значение» и вернулся по кнопке
                    // «Убрать» уже мёртвым.
                    bool envWasOurs =
                        HttpProxyValueIsOursFor(ReadUserEnv(HttpProxyEnvHttps), oldPort) ||
                        HttpProxyValueIsOursFor(ReadUserEnv(HttpProxyEnvHttp), oldPort);

                    _settings.HttpProxyPort = port;
                    _settings.HttpProxyBind = bind;
                    _settings.HttpProxyDoh = doh;
                    _settings.Save();

                    if (!_settings.HttpProxyEnabled || !_httpProxy.IsRunning)
                    {
                        SendHttpProxyState();
                        return;
                    }

                    string error = StartHttpProxy();

                    if (error != null)
                    {
                        _form.Bridge.Send(WebBridge.Msg("httpproxy.result",
                            "ok", false,
                            "error", error,
                            "message", "Настройки сохранены, но прокси не перезапустился: " + error));
                        SendHttpProxyState();
                        return;
                    }

                    // Переменные окружения указывают на старый порт — после
                    // смены порта они ведут в никуда. Переписываем на новый.
                    if (envWasOurs) ApplyHttpProxyEnv(true, oldPort);

                    _httpProxyEnvStale = false;

                    _form.Bridge.Send(WebBridge.Msg("httpproxy.result",
                        "ok", true,
                        "message", portChanged
                            ? "Прокси перезапущен на порту " + _settings.HttpProxyPort
                            : "Настройки прокси применены"));

                    SendHttpProxyState();
                });
            });

            bridge.Register("httpproxy.probe", msg => RunInBackground("httpproxy-probe", RunHttpProxyProbeUi));

            // ---- переменные окружения: прописать / убрать
            bridge.Register("httpproxy.envState", msg => SendHttpProxyEnvState());

            bridge.Register("httpproxy.env", msg =>
            {
                // Поле называется mode, а не action: имя действия мост
                // получает в том же поле `action`, и одноимённый ключ в
                // payload затирается транспортом. С `action:"clear"` кнопка
                // «Убрать» отправляла бы «прописать» — то есть делала бы
                // ровно обратное написанному на ней.
                string mode = Json.GetString(msg, "mode", "set");
                bool set = !string.Equals(mode, "clear", StringComparison.OrdinalIgnoreCase);

                RunInBackground("httpproxy-env", () =>
                {
                    if (set && !_httpProxy.IsRunning)
                    {
                        _form.Bridge.Send(WebBridge.Msg("httpproxy.env",
                            "ok", false,
                            "error", "прокси не запущен — прописывать адрес неработающего прокси нельзя",
                            "message", "Сначала включите прокси: адрес мёртвого порта убьёт интернет программам"));
                        SendHttpProxyEnvState();
                        return;
                    }

                    string error = set ? ApplyHttpProxyEnv(false, 0) : ClearHttpProxyEnv("по кнопке", false);

                    if (error != null)
                    {
                        _form.Bridge.Send(WebBridge.Msg("httpproxy.env",
                            "ok", false,
                            "error", error,
                            "message", "Не получилось: " + error));
                        SendHttpProxyEnvState();
                        return;
                    }

                    _httpProxyEnvStale = false;
                    SendHttpProxyEnvState();
                    SendHttpProxyState();
                });
            });

            // Проверка внешнего релея отдельно от прокси. Человек вводит домен
            // воркера и сразу видит, рабочий он или нет: иначе первая проверка
            // — это «Telegram пишет соединение…», а причина спрятана внутри.
            bridge.Register("relay.test", msg =>
            {
                string relay = Json.GetString(msg, "relay", _settings.ProxyRelay);
                string domain = Json.GetString(msg, "domain", "");

                RunInBackground("relay-test", () => RunRelayTestUi(relay, domain));
            });

            // ---- инструкция «как сделать свой воркер»
            //
            // Код вшит в exe (Resources.RelayWorker). Отдаём его странице,
            // а не храним копию в разметке: две копии одного кода рано или
            // поздно разойдутся, и человек скопирует устаревшую.
            bridge.Register("relay.docs", msg =>
            {
                string code = Resources.Text(Resources.RelayWorker);

                _form.Bridge.Send(WebBridge.Msg("relay.docs",
                    "ok", code.Length > 0,
                    "code", code,
                    "detail", code.Length > 0 ? "" : "код воркера не вшит в сборку"));
            });

            // Проверка публичного пула CfProxy: живой ли он и сколько доменов
            // отвечает. Человек должен видеть это по кнопке, а не по
            // «соединение…» в Telegram.
            bridge.Register("cfproxy.check", msg =>
            {
                RunInBackground("cfproxy-check", () =>
                {
                    string summary;

                    try
                    {
                        summary = Proxy.CfProxyPool.VerifyAll(2, 6000);
                    }
                    catch (Exception ex)
                    {
                        summary = "проверка не удалась: " + ex.Message;
                    }

                    _form.Bridge.Send(WebBridge.Msg("cfproxy.state",
                        "ok", Proxy.CfProxyPool.WorkingCount > 0,
                        "summary", summary,
                        "total", (long)Proxy.CfProxyPool.Count,
                        "working", (long)Proxy.CfProxyPool.WorkingCount));
                });
            });

            // Копирование в буфер обмена делает хост: в WebView2 страница
            // живёт на data-URL, и navigator.clipboard там может быть запрещён.
            bridge.Register("clipboard.set", msg =>
            {
                string text = Json.GetString(msg, "text", "");

                bool ok = false;
                string error = null;

                try
                {
                    if (text.Length > 0) { Clipboard.SetText(text); ok = true; }
                    else error = "нечего копировать";
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }

                _form.Bridge.Send(WebBridge.Msg("clipboard.set", "ok", ok, "detail", error ?? ""));
            });

            // Открыть сайт в системном браузере. Только https: ссылка приходит
            // из интерфейса, но проверять всё равно нужно — открытие
            // произвольной схемы (file:, ms-msdt:) это уже запуск.
            bridge.Register("open.url", msg =>
            {
                string url = Json.GetString(msg, "url", "");

                if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    Log.Warn("APP", "открытие адреса отклонено: разрешён только https");
                    return;
                }

                try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
                catch (Exception ex) { Log.Warn("APP", "не удалось открыть адрес: " + ex.Message); }
            });

            // ---- обновления
            bridge.Register("upd.engine.check", msg => RunUpdate("upd-engine", msg, CheckEngineUi));
            bridge.Register("upd.engine.install", msg => RunUpdate("upd-install", msg, InstallEngineUi));
            bridge.Register("upd.app.check", msg => RunUpdate("upd-app", msg, CheckAppUi));
            bridge.Register("upd.app.install", msg => RunUpdate("upd-app-install", msg, InstallAppUi));

            // ---- первичная установка движка: без git, без консоли
            bridge.Register("engine.download", msg => RunUpdate("engine-download", msg, DownloadEngineUi));

            // ---- драйвер WinDivert как служба
            //
            // Файл драйвера занят загруженной службой, поэтому вручную заменить
            // его при обновлении нельзя. Здесь — честные три операции:
            // остановить/удалить службу, создать заново из нашего файла.
            bridge.Register("windivert.state", msg => SendWindivertState());

            bridge.Register("windivert.action", msg =>
            {
                string action = (Json.GetString(msg, "action", "status") ?? "").ToLowerInvariant();

                if (action != "install" && action != "uninstall" && action != "reinstall")
                {
                    _form.Bridge.Send(WebBridge.Msg("error", "action", "windivert.action",
                        "message", "неизвестное действие с драйвером"));
                    return;
                }

                RunInBackground("windivert-" + action, () =>
                {
                    string error = null;

                    // Драйвер держит обход: без остановки `sc stop` вернётся,
                    // но файл останется занятым, и «удалить» не сработает.
                    if (!StopForUpdate())
                        error = "не удалось остановить обход — выключите его и повторите";

                    if (error == null)
                    {
                        int code;

                        if (Elevation.IsElevated)
                        {
                            error = action == "install"
                                ? WinDivertManager.Install()
                                : action == "uninstall"
                                    ? WinDivertManager.Uninstall()
                                    : WinDivertManager.Reinstall();
                            code = error == null ? 0 : 5;
                        }
                        else
                        {
                            // Отдельный короткоживущий процесс: права нужны ровно
                            // на операцию, а не всему интерфейсу.
                            code = Elevation.RunElevatedOperation("--windivert " + action, 120000);

                            if (code == Elevation.ErrorCancelled || code == -1)
                                error = "запрос прав отменён";
                            else if (code != 0)
                                error = "операция не удалась (код " + code + "), подробности в логе";
                        }

                        Log.Info("WINWS", "WinDivert " + action + ": " + (error ?? "готово"));
                    }

                    SendWindivertState();

                    _form.Bridge.Send(WebBridge.Msg("windivert.result",
                        "action", action,
                        "ok", error == null,
                        "message", error ??
                            (action == "install" ? "драйвер установлен"
                                : action == "uninstall" ? "драйвер удалён"
                                : "драйвер переустановлен")));

                    if (error != null)
                        _tray.Notify(AppInfo.Name, "WinDivert: " + error, ToolTipIcon.Warning);

                    PushState();
                });
            });
        }

        /// <summary>Состояние службы драйвера для настроек.</summary>
        private void SendWindivertState()
        {
            try
            {
                _form.Bridge.Send(WebBridge.Msg("windivert.state",
                    "info", WinDivertManager.Describe()));
            }
            catch (Exception ex)
            {
                Log.Debug("WINWS", "состояние WinDivert: " + ex.Message);
            }
        }

        private static string OnboardingMarker()
        {
            return Path.Combine(Paths.StateDir, "onboarding.done");
        }

        /// <summary>Показывать ли подсказку первого запуска.</summary>
        private void SendOnboardingState()
        {
            bool show;

            try { show = !File.Exists(OnboardingMarker()); }
            catch { show = false; }

            _form.Bridge.Send(WebBridge.Msg("onboarding", "show", show));
        }

        // --------------------------------------------------------------- updates

        private int _updateBusy;
        private volatile bool _installingUpdate;

        private void RunUpdate(string action, Dictionary<string, object> msg, Action<int> operation)
        {
            int request = Json.GetInt(msg, "requestId", 0);
            if (Interlocked.CompareExchange(ref _updateBusy, 1, 0) != 0)
            {
                _form.Bridge.Send(WebBridge.Msg("error", "action", action, "requestId", request, "message", "Обновление уже выполняется."));
                return;
            }
            RunInBackground(action, () =>
            {
                try
                {
                    _installingUpdate = action == "upd-install" || action == "upd-app-install" || action == "engine-download";
                    if (!_exiting) operation(request);
                }
                catch (Exception ex)
                {
                    Log.Exception("UPD", action, ex);
                    _form.Bridge.Send(WebBridge.Msg("error", "action", action, "requestId", request, "message", ex.Message));
                }
                finally { _installingUpdate = false; Interlocked.Exchange(ref _updateBusy, 0); }
            });
        }

        private bool StopForUpdate()
        {
            if (_exiting || DiagRunning() || FakeTuneRunning() || Volatile.Read(ref _selectionBusy) != 0 ||
                WinwsSupervisor.DetectForeignWinws() != null) return false;
            _autoPilot.Stop();
            StopOwnEngineNow();
            return !OwnEngineRunning() && _zapret.Stop() && !WinwsSupervisor.AnyWinwsRunning();
        }

        private void CheckEngineUi(int request)
        {
            EngineUpdater updater = new EngineUpdater();
            updater.Progress += line => SendUpdateProgress(line, false, true, "engine", request);

            UpdateCheck check = updater.Check();

            _form.Bridge.Send(WebBridge.Msg("upd.state",
                "target", "engine",
                "requestId", request,
                "ok", check.Ok,
                "hasUpdate", check.HasUpdate,
                "current", check.CurrentVersion ?? "",
                "latest", check.LatestVersion ?? "",
                "message", check.Message ?? ""));
        }

        private void InstallEngineUi(int request)
        {
            EngineUpdater updater = new EngineUpdater();
            updater.Progress += line => SendUpdateProgress(line, false, true, "engine", request);

            // останавливаем обход перед заменой файлов
            string error = updater.Install(StopForUpdate);
            _zapret.Engine.Refresh();
            PushState();
            PushStrategies();

            if (error != null)
            {
                SendUpdateProgress("ошибка: " + error, true, false, "engine", request);
                _tray.Notify(AppInfo.Name, "Обновление движка не удалось: " + error, ToolTipIcon.Error);
            }
            else
            {
                SendUpdateProgress("движок обновлён: " + updater.ReadLocalVersion(), true, true, "engine", request);
                _tray.Notify(AppInfo.Name, "Движок обновлён", ToolTipIcon.Info);
            }

        }

        /// <summary>
        /// Установка движка из приложения. Прогресс идёт в интерфейс строками:
        /// скачивание занимает до минуты, и молчащая кнопка выглядит как зависание.
        /// </summary>
        private void DownloadEngineUi(int request)
        {
            EngineInstaller installer = new EngineInstaller();
            installer.Progress += line => _form.Bridge.Send(
                WebBridge.Msg("engine.progress", "requestId", request, "line", line, "done", false));

            EngineInstallResult result = installer.Install(_shutdown.Token);

            if (result.Ok)
            {
                // движок появился — перечитываем состояние и стратегии
                try { _zapret.Engine.Refresh(); } catch { }

                _form.Bridge.Send(WebBridge.Msg("engine.progress",
                    "requestId", request,
                    "line", "движок установлен" + (result.Version.Length > 0 ? ", версия " + result.Version : ""),
                    "done", true, "ok", true));

                Log.Info("ENGINE", "движок установлен из приложения");
                _tray.Notify(AppInfo.Name, "Движок установлен — можно включать обход", ToolTipIcon.Info);

                _zapret.EnsureStrategies();
                PushState();
                PushStrategies();
            }
            else
            {
                _form.Bridge.Send(WebBridge.Msg("engine.progress",
                    "requestId", request,
                    "line", result.Error ?? "не удалось",
                    "done", true, "ok", false, "error", result.Error ?? ""));

                Log.Warn("ENGINE", "установка движка не удалась: " + result.Error);
                _tray.Notify(AppInfo.Name, "Движок не скачался: " + result.Error, ToolTipIcon.Error);

                PushState();
            }
        }

        private void CheckAppUi(int request)
        {
            SelfUpdater updater = new SelfUpdater { Channel = _settings.UpdateChannel };
            updater.Progress += line => SendUpdateProgress(line, false, true, "app", request);

            UpdateCheck check = updater.Check(true);

            _form.Bridge.Send(WebBridge.Msg("upd.state",
                "target", "app",
                "requestId", request,
                "ok", check.Ok,
                "hasUpdate", check.HasUpdate,
                "current", check.CurrentVersion ?? "",
                "latest", check.LatestVersion ?? "",
                "prerelease", check.Prerelease,
                "message", check.Message ?? ""));
        }

        /// <summary>
        /// Установка обновления приложения.
        ///
        /// Остановка обхода только после проверки полученного пакета.
        /// </summary>
        private void InstallAppUi(int request)
        {
            SelfUpdater updater = new SelfUpdater { Channel = _settings.UpdateChannel };
            updater.Progress += line => SendUpdateProgress(line, false, true, "app", request);

            UpdateCheck check = updater.Check(true);

            if (!check.Ok || !check.HasUpdate)
            {
                SendUpdateProgress(check.Message, true, check.Ok, "app", request);
                return;
            }

            string error = updater.Install(check.LatestVersion, StopForUpdate, _shutdown.Token);

            if (error != null)
            {
                SendUpdateProgress("ошибка: " + error, true, false, "app", request);
                _tray.Notify(AppInfo.Name, "Обновление не удалось: " + error, ToolTipIcon.Error);
                return;
            }

            SendUpdateProgress("обновление запущено, перезапускаюсь…", true, true, "app", request);
            _tray.Notify(AppInfo.Name, "Обновление " + check.LatestVersion + " устанавливается",
                ToolTipIcon.Info);

            // заменщик ждёт именно нашего завершения
            _form.BeginInvoke(new Action(RequestExit));
        }

        /// <summary>
        /// Тихая проверка обновлений при старте (P5). Ничего не устанавливает —
        /// только сообщает, что есть новая версия: молчаливое обновление
        /// под пользователем недопустимо.
        /// </summary>
        private void CheckUpdatesOnStart()
        {
            if (!_settings.UpdateApp && !_settings.UpdateEngine) return;

            RunInBackground("upd-start", () =>
            {
                List<string> found = new List<string>();

                if (_settings.UpdateApp)
                {
                    try
                    {
                        SelfUpdater updater = new SelfUpdater { Channel = _settings.UpdateChannel };
                        UpdateCheck check = updater.Check();
                        if (check.Ok && check.HasUpdate)
                            found.Add("программа " + check.LatestVersion);
                    }
                    catch (Exception ex) { Log.Debug("UPD", "автопроверка приложения: " + ex.Message); }
                }

                if (_settings.UpdateEngine)
                {
                    try
                    {
                        UpdateCheck check = new EngineUpdater().Check();
                        if (check.Ok && check.HasUpdate)
                            found.Add("движок " + check.LatestVersion);
                    }
                    catch (Exception ex) { Log.Debug("UPD", "автопроверка движка: " + ex.Message); }
                }

                if (found.Count == 0) return;

                string text = "Доступно обновление: " + string.Join(", ", found.ToArray());
                Log.Info("UPD", text);
                _tray.Notify(AppInfo.Name, text, ToolTipIcon.Info);
            });
        }

        private void SendUpdateProgress(string line, bool done, bool ok, string target = "other", int request = 0)
        {
            _form.Bridge.Send(WebBridge.Msg("upd.progress",
                "target", target, "requestId", request,
                "line", line ?? "",
                "done", done,
                "ok", ok));
        }

        // ---------------------------------------------------------------- proxy

        /// <summary>
        /// Сохранить секрет и (если прокси запущен) подменить его на ходу.
        /// Возвращает ошибку подмены или null. Чистая часть смены секрета:
        /// вызывается и кнопкой «Новый», и ручным вводом ключа.
        /// </summary>
        private string ApplyProxySecretChange(string secretForLink)
        {
            _settings.Save();

            string error = _proxy.UpdateSecret(_settings.ProxySecret);

            if (error != null)
            {
                Log.Warn("PROXY", "секрет не сменился на ходу: " + error);
            }
            else if (_proxy.IsRunning)
            {
                _tray.Notify(AppInfo.Name,
                    "Секрет изменён. Старая ссылка в Telegram больше не работает — добавьте прокси заново",
                    ToolTipIcon.Info);

                Log.Info("PROXY", "секрет изменён" + (secretForLink == null ? " (новый)" : " (введён вручную)"));
            }

            PushState();
            SendProxyState();
            return error;
        }

        /// <summary>
        /// Перезапустить работающий прокси после смены адреса/порта.
        ///
        /// Менять настройки и ждать, пока человек сам выключит и включит
        /// прокси, — тот самый случай «порт поменял, а не работает». Гасим и
        /// поднимаем в фоне; при ошибке нового bind она остаётся в LastError
        /// и видна в статусе прокси.
        /// </summary>
        private void RestartProxyForEndpoint()
        {
            if (Interlocked.CompareExchange(ref _proxyChanging, 1, 0) != 0) return;

            RunInBackground("proxy-rebind", () =>
            {
                try
                {
                    if (_proxy.IsRunning || _proxy.State == ProxyState.Starting)
                    {
                        _proxy.Stop();
                        // Сокет закрывается не мгновенно — без паузы новый bind
                        // на тот же порт может ответить «уже занят» самому себе.
                        Thread.Sleep(200);
                    }

                    if (!_exiting) StartProxy();
                }
                finally
                {
                    Interlocked.Exchange(ref _proxyChanging, 0);
                    if (!_exiting)
                    {
                        SendProxyState();
                        PushState();
                    }
                }
            });
        }

        private void StartProxy()
        {
            string error = _proxy.Start(_settings.ProxyHost, _settings.ProxyPort,
                _settings.ProxySecret, _settings.ProxyRelay, _settings.ProxyCfProxy,
                null, _settings.ProxyWarmPool, _settings.ProxyWarmPoolSize);
            if (error != null)
            {
                Log.Error("PROXY", "не удалось запустить: " + error);
                _tray.Notify(AppInfo.Name, error, ToolTipIcon.Error);
                return;
            }

            _settings.ProxyEnabled = true;
            _settings.Save();

            if (!string.IsNullOrEmpty(_settings.ProxyRelay))
                Log.Info("PROXY", "транспорт: через релей " + WsTunnelDescribe(_settings.ProxyRelay));

            _tray.Notify(AppInfo.Name, "Прокси запущен на порту " + _settings.ProxyPort, ToolTipIcon.Info);
        }

        /// <summary>Хост релея для лога: адрес и есть, но без query.</summary>
        private static string WsTunnelDescribe(string relay)
        {
            return AutoZapret.Proxy.WsTunnel.Describe(relay);
        }

        private void StopProxy()
        {
            _proxy.Stop();
            _settings.ProxyEnabled = false;
            _settings.Save();
        }

        private void SendProxyState()
        {
            _form.Bridge.Send(WebBridge.Msg("proxy",
                "running", _proxy.IsRunning,
                "busy", Volatile.Read(ref _proxyChanging) != 0 || _proxy.State == ProxyState.Starting || _proxy.State == ProxyState.Stopping,
                "host", _proxy.IsRunning ? _proxy.Host : _settings.ProxyHost,
                "port", (long)(_proxy.IsRunning ? _proxy.Port : _settings.ProxyPort),
                "configuredHost", _settings.ProxyHost,
                "configuredPort", (long)_settings.ProxyPort,
                "statusLine", _proxy.StatusLine(),
                "active", (long)_proxy.Stats.Active,
                "total", _proxy.Stats.TotalConnections,
                "failed", _proxy.Stats.Failed,
                // Почему отклоняли: «не тот секрет» и «клиент на ee» лечатся
                // по-разному, а в счётчике «отказов N» выглядят одинаково.
                "rejected", (long)_proxy.Stats.Rejected,
                "rejectHint", _proxy.Stats.RejectHint() ?? "",
                "rejectLast", _proxy.Stats.LastReject ?? "",
                "error", _proxy.LastError ?? ""));
        }

        private int _proxyTesting, _proxyChanging;
        private void RunProxyTestUi()
        {
            var steps = ProxySelfTest.Run(2, false, _settings.ProxyRelay, _settings.ProxyCfProxy,
                _proxy.IsRunning ? _proxy : null, _settings.ProxySecret, _shutdown.Token);
            var items = new List<object>();
            bool ok = false;
            foreach (var step in steps)
            {
                items.Add(new Dictionary<string, object> {
                    { "name", step.Name }, { "ok", step.Ok }, { "detail", step.Detail }
                });
                if (step.Roundtrip) ok = step.Ok;
            }
            if (!_exiting) _form.Bridge.Send(WebBridge.Msg("proxy.test", "steps", items, "ok", ok,
                "advice", ok ? "" : "Ответ Telegram не подтверждён. Проверьте журнал PROXY и настройки подключения."));
        }

        /// <summary>
        /// Проверка внешнего релея: туннель → TLS к Telegram → /apiws.
        ///
        /// Отдельно от proxy.test, потому что отвечает на другой вопрос:
        /// «работает ли мой воркер», а не «работает ли прокси». Ошибка релея
        /// не должна выглядеть как поломка прокси — лечатся они в разных местах.
        /// </summary>
        private void RunRelayTestUi(string relay, string domain)
        {
            string value = (relay ?? "").Trim();

            if (value.Length == 0)
            {
                _form.Bridge.Send(WebBridge.Msg("relay.test",
                    "ok", false,
                    "detail", "Домен релея не задан"));
                return;
            }

            if (string.IsNullOrEmpty(domain))
            {
                List<string> domains = DcTable.WsDomains(2, false);
                domain = domains.Count > 0 ? domains[0] : "kws2.web.telegram.org";
            }

            DateTime started = DateTime.UtcNow;

            string error = WsTunnel.Probe(value, domain, 12000);

            long ms = (long)(DateTime.UtcNow - started).TotalMilliseconds;

            if (error == null)
            {
                Log.Info("PROXY", "релей работает: " + WsTunnel.Describe(value) + " -> " + domain + " за " + ms + " мс");

                _form.Bridge.Send(WebBridge.Msg("relay.test",
                    "ok", true,
                    "detail", "Релей работает: " + domain + " доступен через " + WsTunnel.Describe(value) +
                              " (" + ms + " мс)"));
                return;
            }

            Log.Warn("PROXY", "релей не прошёл проверку: " + error);

            _form.Bridge.Send(WebBridge.Msg("relay.test",
                "ok", false,
                "detail", error));
        }

        // ------------------------------------------------------------ HTTP-прокси
        //
        // Прокси для программ: `HTTPS_PROXY` + `CONNECT`. Отдельно от
        // Telegram-прокси, потому что задачи разные: тот спасает Telegram,
        // этот — программы, которые ходят своим путём, и подмену DNS.
        //
        // Здесь же живёт запись переменных окружения в HKCU\Environment.
        // Почему не `setx`: это отдельный процесс с лимитом 1024 символа,
        // который возвращает 0 даже когда печатает «ОШИБКА: недопустимый
        // параметр». `Environment.SetEnvironmentVariable(..., User)` пишет
        // напрямую в реестр и рассылает WM_SETTINGCHANGE, прав администратора
        // не требует.

        private const string HttpProxyEnvHttps = "HTTPS_PROXY";
        private const string HttpProxyEnvHttp = "HTTP_PROXY";
        private const string HttpProxyEnvNoProxy = "NO_PROXY";

        /// <summary>
        /// Что дописываем в NO_PROXY.
        ///
        /// Без этого наш прокси уходит сам в себя: он ходит на 127.0.0.1
        /// (локальный SOCKS5, собственный DoH), а запрос к 127.0.0.1 попадёт
        /// в прокси, который пойдёт на 127.0.0.1 — петля.
        /// </summary>
        private const string HttpProxyNoProxyValue = "localhost,127.0.0.1,::1";

        private readonly object _httpProxyStartGate = new object();

        /// <summary>Адрес, который видит программа на этой же машине.</summary>
        private string HttpProxyUrl()
        {
            return "http://127.0.0.1:" +
                   HttpProxyEffectivePort().ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Порт, на который реально смотрит прокси: слушающий, если он
        /// поднят, иначе из настроек.
        ///
        /// Почему не всегда из настроек: `Start` умеет взять свободный порт
        /// (0 в конфигурации), и тогда записанный в систему адрес с портом из
        /// настроек вёл бы в никуда. Один источник правды — этот метод,
        /// и «наш ли это адрес» тоже считается по нему.
        /// </summary>
        private int HttpProxyEffectivePort()
        {
            int live = _httpProxy.Port;
            return live > 0 ? live : _settings.HttpProxyPort;
        }

        /// <summary>Работает ли обход — любым движком, включая свой.</summary>
        private bool EngineBypassRunning()
        {
            if (OwnEngineRunning()) return true;

            return _zapret.State == ProtectionState.Running ||
                   _zapret.State == ProtectionState.Starting ||
                   _zapret.State == ProtectionState.Stopping;
        }

        /// <summary>
        /// Настройки для запуска прокси.
        ///
        /// `Desync = !engineRunning` — это не оптимизация, а условие работы.
        /// Если движок работает, он УЖЕ применил desync к нашим исходящим
        /// соединениям (WinDivert перехватывает весь трафик машины). Второй
        /// разрез поверх первого рвёт рукопожатие вместо того, чтобы помочь:
        /// получатель видит два неполных ClientHello и закрывает соединение.
        /// Поэтому свой разрез включается только тогда, когда режет никто.
        /// </summary>
        private HttpProxyConfig BuildHttpProxyConfig()
        {
            HttpProxyConfig config = new HttpProxyConfig();

            config.Bind = _settings.HttpProxyBind == "0.0.0.0" ? "0.0.0.0" : "127.0.0.1";
            config.Port = _settings.HttpProxyPort;
            config.ResolveViaDoh = _settings.HttpProxyDoh;
            config.Desync = !EngineBypassRunning();

            // Позиции разреза — из текущей стратегии, если она их задаёт.
            // Смысл: человек уже выбрал стратегию под своего провайдера, и
            // резать в другом месте значит спорить с собственным выбором.
            config.Positions = HttpProxyPositions();

            // Upstream SOCKS5 нужен там, где обход работает как локальный
            // прокси (Android). На Windows обход — перехват, и прокси ходит
            // наружу напрямую.
            config.UpstreamSocks = "";

            return config;
        }

        /// <summary>
        /// Позиции разреза из выбранной стратегии.
        ///
        /// ВАЖНО: значение пропускается через `SafePositions`. Самое частое
        /// значение в наборах — `1`, и переносить его в прокси нельзя: замерено,
        /// что первый сегмент в 1–10 байт сеть выбрасывает, и youtube с discord
        /// перестают открываться (подробности — в комментарии `MinSafeCut`).
        /// winws с `1` работает, потому что добавляет TTL-трюки и фейки.
        /// </summary>
        private int[] HttpProxyPositions()
        {
            try
            {
                Strategy strategy = _zapret.Strategies.Find(_settings.StrategyId);

                if (strategy != null)
                {
                    foreach (StrategyProfile profile in strategy.Profiles)
                    {
                        foreach (string arg in profile.Args)
                        {
                            if (!arg.StartsWith("--dpi-desync-split-pos=", StringComparison.Ordinal)) continue;

                            string value = arg.Substring("--dpi-desync-split-pos=".Length);

                            List<int> found = new List<int>();

                            foreach (string part in value.Split(','))
                            {
                                int pos;

                                if (!int.TryParse(part.Trim(), NumberStyles.Integer,
                                                  CultureInfo.InvariantCulture, out pos))
                                    continue;

                                // `midsld`, `sniext` и `host` — законные значения
                                // winws, но не числа: для своего разреза они
                                // неприменимы, остаётся значение по умолчанию.
                                if (pos <= 0 || pos > 65535) continue;
                                if (found.Contains(pos)) continue;

                                found.Add(pos);
                            }

                            if (found.Count > 0) return HttpProxyServer.SafePositions(found.ToArray());
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Debug("HPROXY", "позиции разреза из стратегии: " + ex.Message);
            }

            return HttpProxyServer.SafePositions(null);
        }

        private static bool SameHttpProxyConfig(HttpProxyConfig a, HttpProxyConfig b)
        {
            if (a == null || b == null) return false;

            if (a.Bind != b.Bind) return false;
            if (a.Port != b.Port) return false;
            if (a.Desync != b.Desync) return false;
            if (a.Disorder != b.Disorder) return false;
            if (a.Oob != b.Oob) return false;
            if (a.ResolveViaDoh != b.ResolveViaDoh) return false;
            if ((a.UpstreamSocks ?? "") != (b.UpstreamSocks ?? "")) return false;

            int[] left = a.Positions ?? new int[0];
            int[] right = b.Positions ?? new int[0];

            if (left.Length != right.Length) return false;

            for (int i = 0; i < left.Length; i++)
                if (left[i] != right[i]) return false;

            return true;
        }

        /// <summary>
        /// Поднять прокси. null — запущен (или уже работал с теми же
        /// настройками), иначе причина словами.
        /// </summary>
        private string StartHttpProxy()
        {
            lock (_httpProxyStartGate)
            {
                HttpProxyConfig config = BuildHttpProxyConfig();

                // Уже работает ровно с этими настройками — не трогаем.
                // Перезапуск «на всякий случай» рвёт соединения программ,
                // а выигрыша не даёт.
                if (_httpProxy.IsRunning && SameHttpProxyConfig(_httpProxyConfig, config))
                    return null;

                if (_httpProxy.IsRunning) _httpProxy.Stop();

                string error = _httpProxy.Start(config);

                if (error != null)
                {
                    Log.Error("HPROXY", "не запустился на " + config.Bind + ":" +
                                        config.Port.ToString(CultureInfo.InvariantCulture) + ": " + error);

                    lock (_httpProxyGate) _httpProxyError = error;
                    return error;
                }

                lock (_httpProxyGate)
                {
                    _httpProxyConfig = config;
                    _httpProxyError = "";
                }

                Log.Info("HPROXY", HttpProxyServer.Describe(config));

                return null;
            }
        }

        private void StopHttpProxy()
        {
            lock (_httpProxyStartGate)
            {
                try { _httpProxy.Stop(); }
                catch (Exception ex) { Log.Warn("HPROXY", "остановка: " + ex.Message); }

                lock (_httpProxyGate) _httpProxyConfig = null;
            }
        }

        /// <summary>
        /// Движок включился или выключился — меняется смысл своего разреза.
        ///
        /// Без этой синхронизации получается худший вариант: обход включили,
        /// а прокси продолжает резать поверх него — и «прокси сломался» ровно
        /// в тот момент, когда человек включил обход.
        ///
        /// Во время перебора и диагностики НЕ перезапускаем: они сами
        /// запускают и гасят движок десятки раз, и каждый такой переход рвал
        /// бы живые соединения программ.
        ///
        /// Перезапуск отложен на несколько секунд, и это не «на всякий
        /// случай». Перезапуск движка даёт ПАЧКУ состояний
        /// (Running → Stopping → Stopped → Starting → Running), и без склейки
        /// прокси перезапустился бы дважды, каждый раз обрывая соединения
        /// программ. Та же грабля, что с NetworkChange: событие приходит
        /// очередью, а решение нужно одно.
        /// </summary>
        private void SyncHttpProxyWithEngine()
        {
            if (!_settings.HttpProxyEnabled) return;
            if (!_httpProxy.IsRunning) return;
            if (FakeTuneRunning() || DiagRunning()) return;

            HttpProxyConfig current;
            lock (_httpProxyGate) current = _httpProxyConfig;

            if (current == null) return;

            bool desync = !EngineBypassRunning();
            if (current.Desync == desync) return;

            // Поколение: каждое новое событие отменяет предыдущее ожидание.
            int generation = Interlocked.Increment(ref _httpProxySyncGen);

            RunInBackground("httpproxy-sync", () =>
            {
                Thread.Sleep(2500);

                if (generation != Volatile.Read(ref _httpProxySyncGen)) return;

                // Пересчитываем после паузы: за это время состояние могло
                // снова измениться, и решение по устаревшему значению было бы
                // неверным.
                if (!_settings.HttpProxyEnabled || !_httpProxy.IsRunning) return;

                HttpProxyConfig now;
                lock (_httpProxyGate) now = _httpProxyConfig;

                if (now == null) return;

                bool want = !EngineBypassRunning();
                if (now.Desync == want) return;

                string error = StartHttpProxy();

                if (error != null)
                {
                    Log.Warn("HPROXY", "перезапуск после смены состояния движка: " + error);
                }
                else
                {
                    Log.Info("HPROXY", want
                        ? "движок выключен — включил свой разрез"
                        : "движок работает — свой разрез выключен, режет движок");
                }

                SendHttpProxyState();
            });
        }

        private int _httpProxySyncGen;

        private bool FakeTuneRunning()
        {
            lock (_tuneGate) return _tuneCancel != null;
        }

        private bool DiagRunning()
        {
            lock (_diagGate) return _diagRunningName != null;
        }

        /// <summary>
        /// Автозапуск при старте приложения и проверка «прописано, а не
        /// работает». Обе вещи в одном фоне: подъём сокета занимает
        /// миллисекунды, но проверка переменных читает реестр, и делать это
        /// на потоке окна незачем.
        /// </summary>
        private void TryAutoStartHttpProxy()
        {
            RunInBackground("httpproxy-auto", () =>
            {
                if (_settings.HttpProxyEnabled)
                {
                    string error = StartHttpProxy();

                    if (error != null)
                    {
                        // Галочку не снимаем: человек её включил, и следующий
                        // запуск должен попробовать снова. Но причину говорим.
                        _tray.Notify(AppInfo.Name,
                            "HTTP-прокси не запустился: " + error, ToolTipIcon.Warning);
                    }
                    else
                    {
                        Log.Info("HPROXY", "поднят при старте приложения");
                    }
                }

                CheckHttpProxyEnvOnStart();
            });
        }

        /// <summary>
        /// Старт: если в системе прописан наш прокси, а он не работает —
        /// программы остались без интернета. Это НЕ снимаем молча: человек
        /// должен увидеть причину, иначе он ищет её в провайдере.
        /// </summary>
        private void CheckHttpProxyEnvOnStart()
        {
            bool ours = HttpProxyEnvIsOurs();

            _httpProxyEnvStale = ours && !_httpProxy.IsRunning;

            if (ours)
            {
                Log.Info("HPROXY", "в системе прописан прокси 127.0.0.1:" +
                                   _settings.HttpProxyPort.ToString(CultureInfo.InvariantCulture) +
                                   (_httpProxy.IsRunning ? " — он запущен" : " — но он НЕ запущен"));
            }

            if (_httpProxyEnvStale)
            {
                Log.Warn("HPROXY", "HTTPS_PROXY/HTTP_PROXY указывают на неработающий прокси: " +
                                   "программы не выйдут в интернет, пока его не включат или не уберут");
            }

            SendHttpProxyState();
        }

        private void SendHttpProxyState()
        {
            HttpProxyStats stats = _httpProxy.Stats;

            bool running = _httpProxy.IsRunning;
            int port = running ? _httpProxy.Port : _settings.HttpProxyPort;

            HttpProxyConfig config;
            string error;

            lock (_httpProxyGate)
            {
                config = _httpProxyConfig;
                error = _httpProxyError ?? "";
            }

            string url = HttpProxyUrl();

            // Готовая команда: копируют и вставляют в терминал. Обе переменные
            // сразу — половина программ читает HTTPS_PROXY, половина HTTP_PROXY,
            // и «прописал одну, а не работает» — обычное дело.
            string hint = "setx HTTPS_PROXY \"" + url + "\"" + Environment.NewLine +
                          "setx HTTP_PROXY \"" + url + "\"";

            _form.Bridge.Send(WebBridge.Msg("httpproxy",
                "enabled", _settings.HttpProxyEnabled,
                "running", running,
                "port", (long)port,
                "bind", _settings.HttpProxyBind,
                "desync", config != null && config.Desync,
                "doh", _settings.HttpProxyDoh,
                "url", url,
                "hint", hint,
                "total", stats.Total,
                "active", stats.Active,
                "rejected", stats.Rejected,
                "bytesUp", stats.BytesUp,
                "bytesDown", stats.BytesDown,
                "bytesUpText", NetStats.Format(stats.BytesUp),
                "bytesDownText", NetStats.Format(stats.BytesDown),
                "lastError", stats.LastError ?? "",
                "error", error,
                "stale", _httpProxyEnvStale,
                "envSet", HttpProxyEnvIsOurs(),
                "envHttps", ReadUserEnv(HttpProxyEnvHttps),
                "envHttp", ReadUserEnv(HttpProxyEnvHttp),
                "envNoProxy", ReadUserEnv(HttpProxyEnvNoProxy),
                "prevHttps", _settings.HttpProxyPrevHttps ?? "",
                "prevHttp", _settings.HttpProxyPrevHttp ?? "",
                "prevNoProxy", _settings.HttpProxyPrevNoProxy ?? "",
                "keepOnExit", _settings.HttpProxyKeepOnExit));
        }

        private void SendHttpProxyEnvState()
        {
            bool ours = HttpProxyEnvIsOurs();

            _form.Bridge.Send(WebBridge.Msg("httpproxy.envState",
                // Два набора имён на одно и то же: `set/ours/https/...` —
                // контракт действия, `envSet/envHttps/...` — то же, что в
                // `httpproxy`, чтобы страница рисовала оба сообщения одной
                // функцией и они не разошлись.
                "set", ours,
                "ours", ours,
                "https", ReadUserEnv(HttpProxyEnvHttps),
                "http", ReadUserEnv(HttpProxyEnvHttp),
                "noProxy", ReadUserEnv(HttpProxyEnvNoProxy),
                "envSet", ours,
                "envHttps", ReadUserEnv(HttpProxyEnvHttps),
                "envHttp", ReadUserEnv(HttpProxyEnvHttp),
                "envNoProxy", ReadUserEnv(HttpProxyEnvNoProxy),
                "prevHttps", _settings.HttpProxyPrevHttps ?? "",
                "prevHttp", _settings.HttpProxyPrevHttp ?? "",
                "prevNoProxy", _settings.HttpProxyPrevNoProxy ?? "",
                "proxyRunning", _httpProxy.IsRunning,
                "stale", _httpProxyEnvStale));
        }

        // ---- переменные окружения пользователя

        private static string ReadUserEnv(string name)
        {
            try
            {
                string value = Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User);
                return (value ?? "").Trim();
            }
            catch (Exception ex)
            {
                Log.Debug("HPROXY", "чтение " + name + ": " + ex.Message);
                return "";
            }
        }

        private static void WriteUserEnv(string name, string value)
        {
            Environment.SetEnvironmentVariable(name, value, EnvironmentVariableTarget.User);
        }

        private static void DeleteUserEnv(string name)
        {
            // null удаляет значение из реестра, а не записывает пустую строку.
            Environment.SetEnvironmentVariable(name, null, EnvironmentVariableTarget.User);
        }

        /// <summary>Значение — это адрес нашего прокси (прописан нами).</summary>
        private bool HttpProxyValueIsOurs(string value)
        {
            // Порт — эффективный (слушающий), а не только из настроек: иначе
            // при прокси, поднятом на свободном порту, собственный адрес не
            // считался бы своим и «Убрать» отказалось бы его трогать.
            return HttpProxyValueIsOursFor(value, HttpProxyEffectivePort());
        }

        /// <summary>
        /// То же, но для конкретного порта. Нужно после смены порта: старый
        /// адрес ещё «наш», хотя уже не совпадает с текущим портом.
        /// </summary>
        private static bool HttpProxyValueIsOursFor(string value, int port)
        {
            if (string.IsNullOrEmpty(value)) return false;

            string normalized = value.Trim().TrimEnd('/').ToLowerInvariant();
            string ours = "http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture);

            return string.Equals(normalized, ours, StringComparison.Ordinal);
        }

        private static bool NoProxyHasOurs(string value)
        {
            if (string.IsNullOrEmpty(value)) return false;

            bool local = false;
            bool loop = false;

            foreach (string part in value.Split(','))
            {
                string item = part.Trim().ToLowerInvariant();

                if (item == "localhost") local = true;
                if (item == "127.0.0.1") loop = true;
            }

            return local && loop;
        }

        /// <summary>Прописан ли наш прокси в переменных пользователя.</summary>
        private bool HttpProxyEnvIsOurs()
        {
            return HttpProxyValueIsOurs(ReadUserEnv(HttpProxyEnvHttps)) ||
                   HttpProxyValueIsOurs(ReadUserEnv(HttpProxyEnvHttp));
        }

        private static bool HasIgnoreCase(List<string> items, string value)
        {
            foreach (string item in items)
                if (string.Equals(item, value, StringComparison.OrdinalIgnoreCase)) return true;

            return false;
        }

        /// <summary>
        /// NO_PROXY дополняем, а не заменяем: у человека могут быть свои
        /// исключения (внутренние сайты), и стереть их — значит сломать ему
        /// доступ к intranet.
        /// </summary>
        private static string MergeNoProxy(string current)
        {
            List<string> items = new List<string>();

            foreach (string part in (current ?? "").Split(','))
            {
                string item = part.Trim();
                if (item.Length == 0) continue;
                if (HasIgnoreCase(items, item)) continue;

                items.Add(item);
            }

            foreach (string needed in HttpProxyNoProxyValue.Split(','))
            {
                string item = needed.Trim();
                if (item.Length == 0) continue;
                if (HasIgnoreCase(items, item)) continue;

                items.Add(item);
            }

            return string.Join(",", items.ToArray());
        }

        /// <summary>
        /// Прописать переменные. null — записано, иначе причина словами.
        ///
        /// Чужое значение сохраняется в настройках и вернётся по кнопке
        /// «Убрать»: у человека может быть корпоративный прокси, и молча
        /// стереть его — значит оставить его без работы.
        ///
        /// previousPort — порт, на который переменные были прописаны раньше.
        /// Нужен при смене порта: значение со старым портом тоже наше, и
        /// записывать его в «прежнее» нельзя — иначе «Убрать» вернёт мёртвый
        /// адрес.
        /// </summary>
        private string ApplyHttpProxyEnv(bool silent, int previousPort)
        {
            try
            {
                if (!_httpProxy.IsRunning) return "прокси не запущен";

                string url = HttpProxyUrl();

                Func<string, bool> ours = delegate (string value)
                {
                    if (HttpProxyValueIsOursFor(value, HttpProxyEffectivePort())) return true;
                    if (previousPort > 0 && HttpProxyValueIsOursFor(value, previousPort)) return true;
                    return false;
                };

                string currentHttps = ReadUserEnv(HttpProxyEnvHttps);
                string currentHttp = ReadUserEnv(HttpProxyEnvHttp);
                string currentNoProxy = ReadUserEnv(HttpProxyEnvNoProxy);

                if (currentHttps.Length > 0 && !ours(currentHttps))
                    _settings.HttpProxyPrevHttps = currentHttps;

                if (currentHttp.Length > 0 && !ours(currentHttp))
                    _settings.HttpProxyPrevHttp = currentHttp;

                if (currentNoProxy.Length > 0 && !NoProxyHasOurs(currentNoProxy))
                    _settings.HttpProxyPrevNoProxy = currentNoProxy;

                string noProxy = MergeNoProxy(currentNoProxy);

                WriteUserEnv(HttpProxyEnvHttps, url);
                WriteUserEnv(HttpProxyEnvHttp, url);
                WriteUserEnv(HttpProxyEnvNoProxy, noProxy);

                _settings.Save();

                Log.Info("HPROXY", "прописано в систему: HTTPS_PROXY=" + url +
                                   ", NO_PROXY=" + noProxy +
                                   (_settings.HttpProxyPrevHttps.Length > 0
                                       ? " · прежнее значение сохранено" : ""));

                if (!silent)
                {
                    _tray.Notify(AppInfo.Name,
                        "Прописано для новых программ. Уже открытые нужно перезапустить",
                        ToolTipIcon.Info);
                }

                return null;
            }
            catch (Exception ex)
            {
                Log.Error("HPROXY", "не удалось прописать переменные: " + ex.Message);
                return DescribeEnvError(ex);
            }
        }

        /// <summary>
        /// Снять переменные: вернуть прежние значения или удалить.
        ///
        /// Значение, которое мы не писали (человек поставил своё после нас),
        /// не трогаем: стереть чужую настройку хуже, чем оставить лишнюю.
        /// </summary>
        private string ClearHttpProxyEnv(string reason, bool keepPrev)
        {
            try
            {
                List<string> restored = new List<string>();
                List<string> removed = new List<string>();
                List<string> kept = new List<string>();

                ClearOneEnv(HttpProxyEnvHttps, _settings.HttpProxyPrevHttps,
                    HttpProxyValueIsOurs, restored, removed, kept);

                ClearOneEnv(HttpProxyEnvHttp, _settings.HttpProxyPrevHttp,
                    HttpProxyValueIsOurs, restored, removed, kept);

                ClearOneEnv(HttpProxyEnvNoProxy, _settings.HttpProxyPrevNoProxy,
                    NoProxyHasOurs, restored, removed, kept);

                if (!keepPrev)
                {
                    _settings.HttpProxyPrevHttps = "";
                    _settings.HttpProxyPrevHttp = "";
                    _settings.HttpProxyPrevNoProxy = "";
                }

                _settings.Save();

                List<string> parts = new List<string>();

                if (restored.Count > 0) parts.Add("вернул прежнее: " + string.Join(", ", restored.ToArray()));
                if (removed.Count > 0) parts.Add("снял: " + string.Join(", ", removed.ToArray()));
                if (kept.Count > 0) parts.Add("изменено вручную, не тронул: " + string.Join(", ", kept.ToArray()));

                Log.Info("HPROXY", "переменные окружения (" + reason + "): " +
                                   (parts.Count > 0 ? string.Join(" · ", parts.ToArray()) : "прописаны не были"));

                return null;
            }
            catch (Exception ex)
            {
                Log.Error("HPROXY", "не удалось снять переменные: " + ex.Message);
                return DescribeEnvError(ex);
            }
        }

        private static void ClearOneEnv(string name, string previous, Func<string, bool> isOurs,
            List<string> restored, List<string> removed, List<string> kept)
        {
            string current = ReadUserEnv(name);

            if (current.Length == 0) return;

            if (!isOurs(current))
            {
                kept.Add(name);
                return;
            }

            if (!string.IsNullOrEmpty(previous))
            {
                WriteUserEnv(name, previous);
                restored.Add(name);
            }
            else
            {
                DeleteUserEnv(name);
                removed.Add(name);
            }
        }

        /// <summary>Причина отказа словами, а не именем класса исключения.</summary>
        private static string DescribeEnvError(Exception ex)
        {
            Exception inner = ex;
            while (inner.InnerException != null) inner = inner.InnerException;

            if (inner is UnauthorizedAccessException || inner is System.Security.SecurityException)
                return "нет доступа к переменным пользователя (HKCU\\Environment)";

            string message = inner.Message ?? "";
            if (message.Length > 80) message = message.Substring(0, 80);

            return message.Length > 0 ? message : "не удалось записать переменные окружения";
        }

        /// <summary>
        /// Выход из приложения.
        ///
        /// Порядок: сначала переменные окружения, потом сокет. Прокси живёт в
        /// этом процессе, и «прописано, а процесса нет» — это мёртвый
        /// HTTPS_PROXY, то есть интернет, которого нет ни у одной программы.
        ///
        /// Исключение одно и явное: галочка «не снимать при выходе» — она
        /// нужна, когда прокси поднят службой и живёт дольше окна.
        /// </summary>
        private void ShutdownHttpProxyOnExit()
        {
            bool ours = HttpProxyEnvIsOurs();

            if (ours && _settings.HttpProxyKeepOnExit)
            {
                Log.Info("HPROXY", "переменные окружения оставлены: включено «не снимать при выходе»");
            }
            else if (ours)
            {
                ClearHttpProxyEnv("выход из приложения", false);
            }

            StopHttpProxy();
        }

        /// <summary>Проверка «прокси отвечает»: CONNECT до example.com:443.</summary>
        private void RunHttpProxyProbeUi()
        {
            int port = _httpProxy.Port;
            DateTime started = DateTime.UtcNow;

            if (port <= 0)
            {
                _form.Bridge.Send(WebBridge.Msg("httpproxy.probe",
                    "ok", false,
                    "ms", 0L,
                    "error", "прокси не запущен — проверять нечего",
                    "message", "Прокси не запущен: сначала включите его"));
                return;
            }

            string error = null;

            try
            {
                using (System.Net.Sockets.TcpClient client = new System.Net.Sockets.TcpClient())
                {
                    System.Threading.Tasks.Task connect = client.ConnectAsync("127.0.0.1", port);

                    if (!connect.Wait(4000))
                    {
                        error = "прокси не принял соединение за 4 секунды";
                    }
                    else
                    {
                        client.ReceiveTimeout = 5000;

                        using (System.Net.Sockets.NetworkStream stream = client.GetStream())
                        {
                            byte[] request = Encoding.ASCII.GetBytes(
                                "CONNECT example.com:443 HTTP/1.1\r\n" +
                                "Host: example.com:443\r\n" +
                                "Proxy-Connection: keep-alive\r\n\r\n");

                            stream.Write(request, 0, request.Length);

                            byte[] buffer = new byte[512];
                            int read = stream.Read(buffer, 0, buffer.Length);

                            if (read <= 0)
                            {
                                error = "прокси закрыл соединение, не ответив";
                            }
                            else
                            {
                                string line = Encoding.ASCII.GetString(buffer, 0, read);

                                // Ждём именно 200: 407/403/502 — это ответ, но
                                // не туннель, и «прокси работает» будет неправдой.
                                if (line.IndexOf(" 200", StringComparison.Ordinal) < 0)
                                {
                                    int end = line.IndexOf("\r\n", StringComparison.Ordinal);
                                    string status = end > 0 ? line.Substring(0, end) : line;

                                    error = "прокси ответил: " + status;
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                error = DescribeHttpProxyError(ex);
            }

            long ms = (long)(DateTime.UtcNow - started).TotalMilliseconds;

            if (error == null)
            {
                Log.Info("HPROXY", "проверка пройдена: CONNECT example.com:443 через 127.0.0.1:" +
                                   port.ToString(CultureInfo.InvariantCulture) + " — 200 за " + ms + " мс");

                _form.Bridge.Send(WebBridge.Msg("httpproxy.probe",
                    "ok", true,
                    "ms", ms,
                    "error", "",
                    "message", "Прокси отвечает: CONNECT example.com:443 — 200 за " + ms + " мс"));
                return;
            }

            Log.Warn("HPROXY", "проверка не прошла: " + error);

            _form.Bridge.Send(WebBridge.Msg("httpproxy.probe",
                "ok", false,
                "ms", ms,
                "error", error,
                "message", "Проверка не прошла: " + error));
        }

        private static string DescribeHttpProxyError(Exception ex)
        {
            Exception inner = ex;
            while (inner is AggregateException && inner.InnerException != null)
                inner = inner.InnerException;

            System.Net.Sockets.SocketException socket = inner as System.Net.Sockets.SocketException;

            if (socket != null)
            {
                switch (socket.SocketErrorCode)
                {
                    case System.Net.Sockets.SocketError.ConnectionRefused:
                        return "на порту никто не слушает — прокси не запущен";
                    case System.Net.Sockets.SocketError.TimedOut:
                        return "таймаут: прокси не ответил";
                    case System.Net.Sockets.SocketError.NetworkUnreachable:
                    case System.Net.Sockets.SocketError.HostUnreachable:
                        return "сеть недоступна";
                    default:
                        return "нет соединения с прокси";
                }
            }

            if (inner is System.IO.IOException)
                return "соединение закрылось: " + inner.Message;

            string message = inner.Message ?? "";
            if (message.Length > 80) message = message.Substring(0, 80);

            return message.Length > 0 ? message : "неизвестная ошибка";
        }

        // ---------------------------------------------------------------- fakes

        // ---------------------------------------------------------------- hosts

        /// <summary>
        /// Какие из «обходящихся» сайтов попали в hosts. Их перенаправление почти
        /// всегда ломает именно то, что мы пытаемся чинить: браузер идёт на
        /// захардкоженный IP мимо обхода, и получает чужой сертификат или таймаут.
        /// </summary>
        private static List<string> RiskyHostsRedirects(string hostsText)
        {
            List<string> found = new List<string>();

            if (string.IsNullOrEmpty(hostsText)) return found;

            string[] risky =
            {
                "youtube.com", "googlevideo.com", "ytimg.com",
                "discord.com", "discordapp.com",
                "telegram.org", "web.telegram.org", "t.me"
            };

            foreach (string site in risky)
            {
                if (hostsText.IndexOf(" " + site, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    hostsText.IndexOf("\t" + site, StringComparison.OrdinalIgnoreCase) >= 0)
                    found.Add(site);
            }

            return found;
        }

        private void ApplyHostsUi(bool verify)
        {
            HostsUpdateResult built = HostsUpdater.Build(true, true, verify,
                line => SendUpdateProgress(line, false, true));

            if (!built.Ok)
            {
                SendHosts(false, true, built.Message, null);
                return;
            }

            string error = HostsFile.Apply(built.Preview);
            if (error != null)
            {
                SendHosts(false, true, "Не записано: " + error, built.Analysis);
                _tray.Notify(AppInfo.Name, "hosts: " + error, ToolTipIcon.Error);
                return;
            }

            string message = "Записано: " + built.Analysis.Summary();

            // Кэш DNS сбрасываем сразу: иначе Windows продолжит отдавать старые
            // адреса, и человек решит, что hosts не сработал. Он уже сработал —
            // просто система об этом ещё не знает.
            if (DnsCache.TryFlush()) message += " · кэш DNS сброшен";
            else message += " · кэш DNS сбросить не удалось (ipconfig /flushdns)";

            // hosts, перенаправляющий сайты, которые и так обходит движок, —
            // частая причина «обход включён, а браузер не открывает». Говорим
            // это прямо в результате, а не только в лог.
            List<string> redirected = RiskyHostsRedirects(built.Preview);

            if (redirected.Count > 0)
            {
                message += " · ВНИМАНИЕ: hosts перенаправляет " + string.Join(", ", redirected.ToArray()) +
                           " — если сайт не открывается, нажмите «Восстановить»";

                Log.Warn("HOSTS", "перенаправлены сайты, которые обходит движок: " +
                                  string.Join(", ", redirected.ToArray()));
            }

            SendHosts(true, false, message, built.Analysis);

            _tray.Notify(AppInfo.Name, "hosts обновлён: " + built.Analysis.UniqueHosts + " имён",
                ToolTipIcon.Info);
        }

        private void CheckHostsUi()
        {
            HostsUpdateResult result = HostsUpdater.VerifyCurrent(
                line => SendUpdateProgress(line, false, true));

            SendHosts(result.Ok, !result.Ok, result.Message, null);
        }

        private void RestoreHostsUi()
        {
            string error = HostsFile.Restore();

            string message = error ?? "hosts восстановлен из резервной копии";

            if (error == null)
                message += DnsCache.TryFlush() ? " · кэш DNS сброшен" : " · кэш DNS не сброшен";

            SendHosts(error == null, error != null, message, null);
        }

        // ---------------------------------------------------------------- autopilot

        private void SendAutoState()
        {
            AutoPilotStatus status = _autoPilot.Status;

            string stateName = status.State.ToString();
            string next = "";

            if (_autoPilot.IsRunning && status.NextCheck > DateTime.Now)
                next = status.NextCheck.ToString("HH:mm");

            _form.Bridge.Send(WebBridge.Msg("auto",
                "enabled", _autoPilot.IsRunning,
                "protectionRunning", _zapret.State == ProtectionState.Running,
                "state", stateName,
                "message", status.Message ?? "",
                "network", status.Network ?? "",
                "strategy", status.CurrentStrategy ?? "",
                "score", (long)status.LastScore,
                "failures", (long)status.ConsecutiveFailures,
                "probes", (long)status.ProbesDone,
                "cooldown", (long)status.CooldownLeftMinutes,
                "lastSwitch", status.LastSwitchAt == DateTime.MinValue
                    ? "" : status.LastSwitchAt.ToString("HH:mm"),
                "nextCheck", next,
                "aiGeneration", (long)status.AiGeneration,
                "aiGenomes", (long)status.AiGenomes,
                "aiEvolved", (long)status.AiEvolved,
                "aiTop", status.AiTop ?? ""));
        }

        private void SendHosts(bool ok, bool warn, string message, HostsAnalysis analysis)        {
            List<object> conflicts = new List<object>();

            if (analysis != null && analysis.Conflicts.Count > 0)
            {
                int limit = Math.Min(analysis.Conflicts.Count, 40);
                for (int i = 0; i < limit; i++)
                {
                    HostsConflict c = analysis.Conflicts[i];

                    List<object> ips = new List<object>();
                    foreach (string ip in c.Ips) ips.Add(ip);

                    string reason = c.Verified
                        ? "проверен TCP: " + (c.VerifiedMs >= 0 ? c.VerifiedMs + " мс" : c.VerifiedNote)
                        : "по приоритету источника";

                    conflicts.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "host", c.Hostname },
                        { "ips", ips },
                        { "chosen", c.Chosen },
                        { "reason", reason }
                    });
                }
            }

            _form.Bridge.Send(WebBridge.Msg("hosts",
                "ok", ok,
                "warn", warn,
                "message", message ?? "",
                "conflicts", conflicts));
        }

        private void SendFakes()
        {
            // Shared() кеширует индекс: 1671 файл нельзя пересканировать на каждый запрос
            PayloadLibrary library = PayloadLibrary.Shared();

            List<object> items = new List<object>();

            // UI показывает первые 300; остальное доступно поиском
            List<Payload> visible = library.Search(null, 300);

            foreach (Payload p in visible)
            {
                items.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "file", p.File },
                    { "kind", Payload.KindName(p.Kind) },
                    { "kindCode", p.Kind.ToString() },
                    { "sni", p.Sni ?? "" },
                    { "size", (long)p.Size },
                    { "valid", p.Valid },
                    { "source", p.Source ?? "" },
                    { "reason", p.InvalidReason ?? "" }
                });
            }

            _form.Bridge.Send(WebBridge.Msg("fakes",
                "items", items,
                "valid", (long)library.ValidCount,
                "total", (long)library.Count,
                "shown", (long)visible.Count));
        }

        /// <summary>Поиск по библиотеке фейков (для поля в UI).</summary>
        private void SendFakesSearch(string query)
        {
            PayloadLibrary library = PayloadLibrary.Shared();
            List<Payload> found = library.Search(query, 300);

            List<object> items = new List<object>();
            foreach (Payload p in found)
            {
                items.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "file", p.File },
                    { "kind", Payload.KindName(p.Kind) },
                    { "kindCode", p.Kind.ToString() },
                    { "sni", p.Sni ?? "" },
                    { "size", (long)p.Size },
                    { "valid", p.Valid },
                    { "source", p.Source ?? "" },
                    { "reason", p.InvalidReason ?? "" }
                });
            }

            _form.Bridge.Send(WebBridge.Msg("fakes",
                "items", items,
                "valid", (long)library.ValidCount,
                "total", (long)library.Count,
                "shown", (long)found.Count,
                "query", query ?? ""));
        }

        // ---------------------------------------------------- проверка фейка по сайтам

        /// <summary>Путь к фейку по имени из библиотеки (свои фейки — первыми).</summary>
        private string ResolveFakePath(string fileName)
        {
            string name = Settings.NormalizeFakeFileName(fileName);
            if (name.Length == 0) return "";

            try
            {
                Payload found = PayloadLibrary.Shared().Find(name);
                if (found != null && found.Valid && System.IO.File.Exists(found.FullPath))
                    return found.FullPath;
            }
            catch { }

            string[] dirs = { Paths.UserFakesDir, Paths.FakesDir, Paths.EngineBinDir };

            foreach (string dir in dirs)
            {
                try
                {
                    string path = System.IO.Path.Combine(dir, name);
                    if (System.IO.File.Exists(path)) return path;
                }
                catch { }
            }

            return "";
        }

        private void SendFakeCheckProgress(string line)
        {
            _form.Bridge.Send(WebBridge.Msg("fakes.check",
                "running", true, "ok", true, "line", line ?? ""));
        }

        private void SendFakeCheckTerminal(bool ok, bool cancelled, string error,
                                           FakeCheckResult result, string label, string source)
        {
            if (cancelled)
            {
                _form.Bridge.Send(WebBridge.Msg("fakes.check",
                    "running", false, "ok", false, "cancelled", true,
                    "error", "проверка отменена", "summary", "отменено",
                    "fake", label ?? "", "source", source ?? ""));
                return;
            }

            if (!ok || result == null)
            {
                _form.Bridge.Send(WebBridge.Msg("fakes.check",
                    "running", false, "ok", false, "cancelled", false,
                    "error", error ?? "проверка не удалась",
                    "fake", label ?? "", "source", source ?? ""));
                return;
            }

            List<object> items = new List<object>();

            foreach (FakeCheckItem item in result.Items)
            {
                items.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "name", item.Name },
                    { "url", item.Url },
                    { "beforeOk", item.BeforeOk },
                    { "afterOk", item.AfterOk },
                    { "verdict", item.Verdict },
                    { "beforeError", item.BeforeError ?? "" },
                    { "afterError", item.AfterError ?? "" },
                    { "passed", item.Passed },
                    { "broke", item.Broke },
                    { "passive", item.Passive }
                });
            }

            _form.Bridge.Send(WebBridge.Msg("fakes.check",
                "running", false, "ok", true, "cancelled", false,
                "items", items,
                "summary", result.Summary(),
                "total", (long)result.Total,
                "baselineOk", (long)result.BaselineOk,
                "afterOk", (long)result.AfterOk,
                "passed", (long)result.Passed,
                "broke", (long)result.Broke,
                "fake", label ?? "",
                "source", source ?? ""));
        }

        /// <summary>
        /// Проверка «домен или .bin → сколько сайтов доступно и какие пробило».
        /// Идёт в фоне через RunDiag: обход winws выключается на время замера,
        /// свой движок поднимается с одним выбранным фейком и гасится обратно.
        /// </summary>
        private void RunFakeCheckUi(Dictionary<string, object> msg, CancellationToken token)
        {
            string target = (Json.GetString(msg, "target", "") ?? "").Trim();
            string type = (Json.GetString(msg, "type", "auto") ?? "auto").Trim().ToLowerInvariant();

            if (target.Length == 0)
            {
                SendFakeCheckTerminal(false, false, "укажите домен или имя .bin", null, "", "");
                return;
            }

            string fakePath = null;
            string tempPath = null;
            string label = "";
            string source = "";
            PayloadKind kind = PayloadKind.Unknown;

            try
            {
                // Имя файла: из библиотеки (включая data/state/fakes-user).
                // Пути наружу не принимаем — только имя .bin.
                string baseName = target;
                int slash = Math.Max(baseName.LastIndexOf('\\'), baseName.LastIndexOf('/'));
                if (slash >= 0) baseName = baseName.Substring(slash + 1);

                Payload found = null;
                try { found = PayloadLibrary.Shared().Find(baseName); } catch { }

                bool looksBin = baseName.EndsWith(".bin", StringComparison.OrdinalIgnoreCase);

                if (found == null && looksBin)
                {
                    string resolved = ResolveFakePath(baseName);
                    if (resolved.Length > 0)
                        found = PayloadValidator.Inspect(resolved, "user");
                }

                if (found != null || looksBin)
                {
                    if (found == null)
                    {
                        SendFakeCheckTerminal(false, false,
                            "файл не найден в библиотеке: " + baseName, null, baseName, "");
                        return;
                    }

                    Payload check = FakeChecker.InspectFake(found.FullPath);

                    if (!check.Valid)
                    {
                        SendFakeCheckTerminal(false, false,
                            check.File + ": " + check.InvalidReason, null, check.File, "");
                        return;
                    }

                    fakePath = found.FullPath;
                    kind = check.Kind;
                    label = check.File;
                    source = check.Source ?? "";
                }
                else
                {
                    string host = FakeGenerator.NormalizeHost(target);

                    if (host.Length == 0)
                    {
                        SendFakeCheckTerminal(false, false,
                            "это не домен и не имя .bin: " + target, null, "", "");
                        return;
                    }

                    bool quic = type == "quic";

                    SendFakeCheckProgress("снимаю " +
                        (quic ? "QUIC Initial" : "TLS ClientHello") + " для " + host + "…");

                    CaptureResult capture = FakeCapture.Capture(host, quic ? "quic" : "tls");

                    if (!capture.Ok || capture.Data == null)
                    {
                        SendFakeCheckTerminal(false, false,
                            capture.Error ?? "не удалось получить фейк для " + host,
                            null, host, "");
                        return;
                    }

                    kind = capture.Kind;
                    label = host + " (" + capture.Source + ")";
                    source = capture.Source ?? "";

                    System.IO.Directory.CreateDirectory(Paths.StateDir);

                    tempPath = System.IO.Path.Combine(Paths.StateDir,
                        "fakecheck-" + Guid.NewGuid().ToString("N") + ".bin");
                    System.IO.File.WriteAllBytes(tempPath, capture.Data);
                    fakePath = tempPath;
                }

                List<ProbeTarget> targets = FakeChecker.Targets();

                SendFakeCheckProgress("целей: " + targets.Count +
                                      " · замер без обхода (базовая линия)…");

                FakeCheckResult result = FakeChecker.MeasureBaseline(
                    new ConnectivityProbe(), targets, FakeChecker.DefaultTimeoutSec,
                    token, SendFakeCheckProgress);

                if (token.IsCancellationRequested)
                {
                    SendFakeCheckTerminal(false, true, "", result, label, source);
                    return;
                }

                SendFakeCheckProgress("прогон с фейком: " + label + "…");

                string error;
                ProbeReport after = FakeChecker.RunWithFake(
                    fakePath, kind, targets, FakeChecker.DefaultTimeoutSec,
                    token, SendFakeCheckProgress, out error);

                if (token.IsCancellationRequested)
                {
                    SendFakeCheckTerminal(false, true, "", result, label, source);
                    return;
                }

                if (error.Length > 0)
                {
                    SendFakeCheckTerminal(false, false, error, null, label, source);
                    return;
                }

                FakeChecker.ApplyAfter(result, after);

                Log.Info("FAKE", "проверка фейка " + label + ": " + result.Summary());

                SendFakeCheckTerminal(true, false, "", result, label, source);
            }
            catch (Exception ex)
            {
                Log.Exception("FAKE", "проверка фейка", ex);
                SendFakeCheckTerminal(false, false, ex.Message, null, label, source);
            }
            finally
            {
                if (tempPath != null)
                {
                    try { System.IO.File.Delete(tempPath); } catch { }
                }
            }
        }

        // ---------------------------------------------------- фоновое снятие фейков

        /// <summary>
        /// Включить/выключить фоновое снятие фейков по галочке в настройках.
        /// Без прав администратора сервис честно запишет причину в LastError,
        /// а не будет молча «работать».
        /// </summary>
        private void SyncFakeCapture()
        {
            try
            {
                if (_settings.CaptureFakes && !_fakeCapture.IsRunning)
                {
                    Log.Info("CAP", "фоновое снятие фейков включено");
                    _fakeCapture.Start();
                }
                else if (!_settings.CaptureFakes && _fakeCapture.IsRunning)
                {
                    Log.Info("CAP", "фоновое снятие фейков остановлено");
                    _fakeCapture.Stop();
                }
            }
            catch (Exception ex)
            {
                Log.Exception("CAP", "фоновое снятие фейков", ex);
            }
        }

        private string FakeCaptureStatus()
        {
            if (!_settings.CaptureFakes) return "";

            if (!Elevation.IsElevated)
                return "нужны права администратора — без них WinDivert не перехватывает";

            if (_fakeCapture.IsRunning)
                return _fakeCapture.LastError.Length > 0
                    ? _fakeCapture.LastError
                    : "работает: снимаю TLS/QUIC с посещаемых сайтов";

            return _fakeCapture.LastError.Length > 0
                ? _fakeCapture.LastError
                : (_fakeCapture.Status ?? "");
        }

        // ---------------------------------------------------------------- lists

        private void SendList(string kind)
        {
            ListKind info = ListCatalog.Find(kind);

            if (info == null)
            {
                _form.Bridge.Send(WebBridge.Msg("lists", "kind", kind, "text", "",
                    "count", 0L, "excluded", 0L, "invalid", 0L));
                return;
            }

            string path = ListCatalog.PathOf(info);

            // Скачиваемые списки отдаём как есть, с комментариями: человек должен
            // видеть файл целиком, а не то, что от него осталось после разбора.
            // Личные списки — через разбор, чтобы «закомментированные» записи
            // (с «#» в начале) остались видны как выключенные.
            string text;
            int count = 0, excluded = 0;

            if (info.User)
            {
                List<ListEntry> entries = HostlistManager.Read(path);

                StringBuilder sb = new StringBuilder();
                foreach (ListEntry entry in entries)
                {
                    sb.Append(entry.ToLine()).Append('\n');
                    if (!entry.Enabled) excluded++;
                }

                text = sb.ToString();
                count = entries.Count;
            }
            else
            {
                text = AtomicFile.ReadAllTextOrNull(path) ?? "";

                foreach (string line in text.Split('\n'))
                {
                    string t = line.Trim();
                    if (t.Length == 0) continue;
                    if (t.StartsWith("#", StringComparison.Ordinal)) continue;
                    count++;
                }
            }

            int lines;
            long bytes;
            ListCatalog.SizeOf(info, out lines, out bytes);

            _form.Bridge.Send(WebBridge.Msg("lists",
                "kind", kind,
                "text", text,
                "count", (long)count,
                "excluded", (long)excluded,
                "invalid", 0L,
                "title", info.Title,
                "note", info.Note ?? "",
                "user", info.User,
                "cidr", info.Cidr,
                "lines", (long)lines,
                "bytes", bytes));
        }

        private void SaveList(string kind, string text)
        {
            ListKind info = ListCatalog.Find(kind);

            if (info == null)
            {
                SendUpdateStatus(new UpdateResult { Ok = false, Message = "неизвестный список: " + kind });
                return;
            }

            int invalid = 0;
            int saved;

            if (info.User)
            {
                List<string> values = HostlistManager.ParseInput(text);
                List<ListEntry> entries = new List<ListEntry>();

                foreach (string value in values)
                {
                    string v = value;

                    // «!domain» допустим только в списке целей
                    bool negated = v.StartsWith("!", StringComparison.Ordinal);
                    if (negated && kind != "general")
                    {
                        invalid++;
                        continue;
                    }

                    bool ok = info.Cidr ? HostlistManager.IsValidIpOrCidr(v) : HostlistManager.IsValidDomain(v);

                    if (!ok)
                    {
                        Log.Warn("LIST", info.File + ": некорректное значение пропущено: " + v);
                        invalid++;
                        continue;
                    }

                    entries.Add(new ListEntry { Value = v, Enabled = true });
                }

                HostlistManager.Write(ListCatalog.PathOf(info), entries);
                saved = entries.Count;
            }
            else
            {
                // Скачиваемый список правим как текст: комментарии и порядок
                // сохраняются, а мусор отсекаем построчно.
                List<string> lines = new List<string>();

                foreach (string raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
                {
                    string line = raw.TrimEnd();

                    if (line.Trim().Length == 0) continue;
                    if (line.TrimStart().StartsWith("#", StringComparison.Ordinal))
                    {
                        lines.Add(line);
                        continue;
                    }

                    string value = line.Trim();

                    // комментарий в конце строки отделяем: проверяем только значение
                    int hash = value.IndexOf("  #", StringComparison.Ordinal);
                    string check = hash > 0 ? value.Substring(0, hash).Trim() : value;

                    bool ok = info.Cidr ? HostlistManager.IsValidIpOrCidr(check) : HostlistManager.IsValidDomain(check);

                    if (!ok)
                    {
                        Log.Warn("LIST", info.File + ": некорректная строка пропущена: " + value);
                        invalid++;
                        continue;
                    }

                    lines.Add(value);
                }

                AtomicFile.WriteAllText(ListCatalog.PathOf(info), string.Join("\n", lines.ToArray()) + "\n");
                saved = lines.Count;
            }

            Log.Info("LIST", info.File + ": сохранено " + saved +
                             (invalid > 0 ? ", отклонено " + invalid : "") +
                             (info.User ? "" : " (скачиваемый список, обновление его перезапишет)"));

            SendList(kind);

            SendUpdateStatus(new UpdateResult
            {
                Ok = true,
                Message = "сохранено записей: " + saved + (invalid > 0 ? ", отклонено: " + invalid : "") +
                          (info.User ? "" : " · при обновлении списков файл перезапишется")
            });
        }

        /// <summary>Список всех списков движка для переключателя в интерфейсе.</summary>
        private void SendListCatalog()
        {
            List<object> items = new List<object>();

            foreach (ListKind kind in ListCatalog.All())
            {
                int lines;
                long bytes;
                ListCatalog.SizeOf(kind, out lines, out bytes);

                items.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "id", kind.Id },
                    { "title", kind.Title },
                    { "note", kind.Note ?? "" },
                    { "user", kind.User },
                    { "cidr", kind.Cidr },
                    { "file", kind.File },
                    { "lines", (long)lines },
                    { "bytes", bytes },
                    { "exists", System.IO.File.Exists(ListCatalog.PathOf(kind)) }
                });
            }

            _form.Bridge.Send(WebBridge.Msg("lists.catalog",
                "items", items,
                "bundled", BundledLists.Describe(),
                "bundledReady", BundledLists.Available));
        }

        private void SendUpdateStatus(UpdateResult result)
        {
            _form.Bridge.Send(WebBridge.Msg("lists.status",
                "ok", result.Ok,
                "message", result.Message ?? ""));
        }

        private void SendIpsetState()
        {
            string path = ListsUpdater.IpsetPath;
            string text = "нет файла";

            try
            {
                if (System.IO.File.Exists(path))
                {
                    int lines = 0;
                    foreach (string line in System.IO.File.ReadAllLines(path))
                        if (line.Trim().Length > 0) lines++;

                    long size = new System.IO.FileInfo(path).Length;
                    text = lines + " подсетей, " + (size / 1024) + " КБ";
                }
            }
            catch { }

            _form.Bridge.Send(WebBridge.Msg("lists.ipset", "text", text));
        }

        // ------------------------------------------------------------ diagnostics

        /// <summary>
        /// Запуск долгой операции в фоне. UI не блокируется, результат приходит
        /// отдельным сообщением. Ошибки уходят в лог и в страницу, а не в никуда.
        /// </summary>
        private void RunInBackground(string name, Action work)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    work();
                }
                catch (Exception ex)
                {
                    Log.Exception("DIAG", name, ex);
                    _form.Bridge.Send(WebBridge.Msg("error", "message", ex.Message, "action", name));
                }
            });
        }

        // ------------------------------------------------------- диагностика: одна за раз

        private readonly object _diagGate = new object();
        private string _diagRunningName;      // null = свободно
        private string _diagRunningTitle;
        private CancellationTokenSource _diagCancel;

        /// <summary>
        /// Запуск диагностики с взаимным исключением и отменой.
        ///
        /// Почему это отдельная обёртка, а не RunInBackground:
        ///   * две проверки одновременно — это два winws и общий WinDivert,
        ///     то есть гарантированно недостоверный результат у обеих;
        ///   * проверки, которые меряют «как без обхода», обязаны сначала
        ///     выключить обход (engineStop), иначе показывают выдумку;
        ///   * любую долгую проверку человек должен уметь прекратить.
        ///
        /// Terminal-сообщение отправляет сама проверка: при отмене тоже,
        /// иначе кнопка в интерфейсе навсегда останется в состоянии «идёт».
        /// </summary>
        private void RunDiag(string name, string title, Action<CancellationToken> work, bool engineStop)
        {
            CancellationToken token;

            lock (_diagGate)
            {
                if (_diagRunningName != null)
                {
                    string busy = _diagRunningTitle ?? _diagRunningName;

                    Log.Warn("DIAG", "проверка «" + title + "» отклонена: уже идёт «" + busy + "»");

                    _form.Bridge.Send(WebBridge.Msg("diag.busy",
                        "running", busy,
                        "message", "Уже выполняется: " + busy +
                                   ". Дождитесь окончания или нажмите «Отменить»."));

                    _tray.Notify(AppInfo.Name,
                        "Сначала дождитесь окончания: " + busy,
                        ToolTipIcon.Info);

                    return;
                }

                _diagCancel = new CancellationTokenSource();
                _diagRunningName = name;
                _diagRunningTitle = title;
                token = _diagCancel.Token;
            }

            Log.Info("DIAG", "проверка начата: " + title);
            SendDiagState();

            ThreadPool.QueueUserWorkItem(delegate
            {
                bool wasRunning = false;

                try
                {
                    if (engineStop)
                        wasRunning = StopEngineForDiag(token);

                    work(token);
                }
                catch (OperationCanceledException)
                {
                    Log.Info("DIAG", "проверка отменена: " + title);
                }
                catch (Exception ex)
                {
                    Log.Exception("DIAG", name, ex);
                    _form.Bridge.Send(WebBridge.Msg("error", "message", ex.Message, "action", name));
                }
                finally
                {
                    // Обход возвращаем только если он был включён до проверки:
                    // проверка не должна менять состояние системы молча.
                    //
                    // Исключение — подбор стратегий: он по своей природе
                    // заканчивается выключенным движком и экраном выбора,
                    // и включать старую стратегию «назад» было бы обманом.
                    bool restore = !string.Equals(name, "test", StringComparison.Ordinal);

                    if (restore) RestoreEngineAfterDiag(wasRunning);

                    lock (_diagGate)
                    {
                        _diagRunningName = null;
                        _diagRunningTitle = null;
                        _diagCancel = null;
                    }

                    SendDiagState();

                    // Диагностика могла гонять движок; разрез у HTTP-прокси
                    // мог остаться от промежуточного состояния.
                    SyncHttpProxyWithEngine();
                }
            });
        }

        /// <summary>
        /// Применить выбранный DoH-сервер к резолверам и браузерам.
        /// Пустая строка — сервер по умолчанию (1.1.1.1). Сеть не трогаем:
        /// bootstrap и переключение браузеров происходят при первом запросе
        /// или по кнопке.
        /// </summary>
        private void ApplyDohSelection(string uri)
        {
            string normalized = Core.DohServers.NormalizeUri(uri);

            Core.Doh.Preferred = normalized;
            _localDns.SetPreferred(normalized);
            Core.BrowserDoh.Template = normalized.Length > 0 ? normalized : Core.DohServers.Recommended();
        }

        /// <summary>
        /// Автоподбор DoH-сервера: проверяет все серверы из списка (поставка +
        /// личный), выбирает самый быстрый ответивший и сохраняет выбор.
        /// manual = false — тихий запуск при первом старте, когда выбор ещё не сделан.
        /// </summary>
        private void StartDohAutopick(bool manual)
        {
            if (Interlocked.CompareExchange(ref _dohPickRunning, 1, 0) != 0)
            {
                if (manual)
                {
                    _form.Bridge.Send(WebBridge.Msg("doh.autopick",
                        "running", true,
                        "checked", 0L,
                        "total", (long)Core.DohServers.All().Count,
                        "okCount", 0L,
                        "report", "Автоподбор DoH уже идёт…"));
                }
                return;
            }

            RunInBackground("doh-autopick", () =>
            {
                int total = 0;

                try
                {
                    total = Core.DohServers.All().Count;
                    DohAutopickCore(manual);
                }
                catch (Exception ex)
                {
                    Log.Exception("DNS", "автоподбор DoH", ex);
                    SendDohAutopick(false, total, total, 0, null, 0,
                        "Автоподбор DoH: ошибка - " + ex.Message, false);
                }
                finally
                {
                    Interlocked.Exchange(ref _dohPickRunning, 0);
                }
            });
        }

        private void DohAutopickCore(bool manual)
        {
            List<Core.DohServer> servers = Core.DohServers.All();
            int total = servers.Count;

            if (total == 0)
            {
                SendDohAutopick(false, 0, 0, 0, null, 0, "Автоподбор DoH: список серверов пуст.", false);
                return;
            }

            SendDohAutopick(true, 0, total, 0, null, 0,
                "Проверяю DoH-серверы: 0 из " + total + "…", true);

            object gate = new object();
            int checkedCount = 0;
            int okCount = 0;
            Core.DohServer best = null;
            int bestMs = int.MaxValue;

            System.Threading.Tasks.Parallel.ForEach(
                servers,
                new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = 6 },
                server =>
                {
                    int ms;
                    string error;
                    bool ok = Core.Doh.Probe(server.Uri, "example.com", 2500, out ms, out error);

                    int done;
                    int okNow;
                    Core.DohServer bestNow;
                    int bestMsNow;
                    bool bestChanged = false;

                    lock (gate)
                    {
                        checkedCount++;
                        done = checkedCount;

                        if (ok)
                        {
                            okCount++;

                            if (best == null || ms < bestMs ||
                                (ms == bestMs && string.CompareOrdinal(server.Uri, best.Uri) < 0))
                            {
                                best = server;
                                bestMs = ms;
                                bestChanged = true;
                            }
                        }

                        okNow = okCount;
                        bestNow = best;
                        bestMsNow = best == null ? 0 : bestMs;
                    }

                    // Не шлём 44 сообщения в UI: только заметные шаги и смену лучшего.
                    if (done == total || bestChanged || done % 4 == 0)
                    {
                        string progress = "Проверено " + done + " из " + total +
                                          (bestNow != null
                                              ? " · лучший: " + bestNow.Title + " (" + bestMsNow + " мс)"
                                              : "");
                        SendDohAutopick(done < total, done, total, okNow, bestNow, bestMsNow, progress, true);
                    }
                });

            if (best != null)
            {
                _settings.DohServer = best.Uri;
                _settings.Save();

                ApplyDohSelection(best.Uri);
                bool flushed = DnsCache.TryFlush();

                bool browsersOn = false;
                try
                {
                    foreach (Core.BrowserInfo b in Core.BrowserDoh.Detect())
                        if (b.Installed && b.DohOn) { browsersOn = true; break; }
                }
                catch { }

                if (browsersOn)
                {
                    try { Core.BrowserDoh.Enable(); } catch { }
                    SendBrowserDoh();
                }

                string report = "Автоподбор DoH: выбран " + best.Title + " (" + best.Uri + ") - " +
                                bestMs + " мс. Ответили " + okCount + " из " + total + " серверов" +
                                (flushed ? ", кеш DNS сброшен" : "") + ".";

                Log.Info("DNS", report);
                SendDohState();
                SendSystemDns();
                SendDohAutopick(false, total, total, okCount, best, bestMs, report, true);
            }
            else
            {
                string report = "Автоподбор DoH: ни один сервер не ответил (проверено " + total + ").";
                Log.Warn("DNS", report);
                SendDohState();
                SendDohAutopick(false, total, total, 0, null, 0, report, false);
            }
        }

        /// <summary>
        /// До 0.3.9 пак «TEKKEN 8» добавлял в v2-стратегию профиль с v1-опциями
        /// `--dpi-desync`, и winws2 падал с кодом 1. Заменяем профиль пака на
        /// v2-вариант, не трогая остальные профили и настройки.
        /// </summary>
        private void RepairLegacyFixStrategies()
        {
            List<Strategy> candidates = new List<Strategy>();
            foreach (Strategy s in _zapret.Strategies.All) candidates.Add(s);

            List<FixPack> packs = FixPacks.Load();

            foreach (Strategy existing in candidates)
            {
                if (existing == null || !existing.Custom) continue;
                if (!string.Equals(existing.Engine, "v2", StringComparison.OrdinalIgnoreCase)) continue;
                if (string.IsNullOrEmpty(existing.Source) ||
                    !existing.Source.StartsWith("fix:", StringComparison.OrdinalIgnoreCase)) continue;

                string packId = existing.Source.Substring(4);
                FixPack pack = null;

                foreach (FixPack candidate in packs)
                    if (string.Equals(candidate.Id, packId, StringComparison.OrdinalIgnoreCase))
                    {
                        pack = candidate;
                        break;
                    }

                if (pack == null || pack.V2Args.Count == 0) continue;

                bool changed;
                Strategy fixedStrategy = FixPacks.RepairStrategy(pack, existing, out changed);

                if (!changed || fixedStrategy == null) continue;

                string written = _zapret.SaveCustomStrategy(
                    fixedStrategy, existing.Id, existing.Name, existing.Note);

                if (string.Equals(written, existing.Id, StringComparison.Ordinal))
                    Log.Info("FIX", "исправлена старая стратегия фикса <" + existing.Name + "> под zapret 2");
            }
        }

        private void SendDohAutopick(bool running, int checkedCount, int total, int okCount,
                                     Core.DohServer best, int bestMs, string report, bool ok)
        {
            _form.Bridge.Send(WebBridge.Msg("doh.autopick",
                "running", running,
                "checked", (long)checkedCount,
                "total", (long)total,
                "okCount", (long)okCount,
                "best", best == null ? "" : best.Title,
                "bestMs", (long)bestMs,
                "report", report ?? "",
                "ok", ok));
        }

        /// <summary>Состояние списка DoH и выбранного сервера — для карточки DNS.</summary>
        private void SendDohState(string report = null)
        {
            string selected = Core.DohServers.NormalizeUri(_settings.DohServer);
            if (selected.Length == 0) selected = Core.DohServers.Recommended();

            List<object> items = new List<object>();

            foreach (Core.DohServer server in Core.DohServers.All())
            {
                items.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "uri", server.Uri },
                    { "title", server.Title },
                    { "byIp", server.ByIp },
                    { "selected", string.Equals(server.Uri, selected, StringComparison.OrdinalIgnoreCase) }
                });
            }

            string userText = "";
            try { userText = Core.DohServers.UserText(); } catch { }

            _form.Bridge.Send(WebBridge.Msg("doh",
                "ok", true,
                "items", items,
                "selected", selected,
                "userText", userText,
                "userFile", Core.DohServers.UserFile,
                "upstream", _localDns.Upstream,
                "template", Core.BrowserDoh.Template,
                "report", report ?? ""));
        }

        /// <summary>Состояние Secure DNS по браузерам — для карточки на экране «Диагностика».</summary>
        private void SendBrowserDoh()
        {
            List<object> items = new List<object>();

            foreach (Core.BrowserInfo b in Core.BrowserDoh.Detect())
            {
                if (!b.Installed) continue;

                items.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "name", b.Name },
                    { "kind", b.Kind },
                    { "on", b.DohOn },
                    { "detail", b.Detail ?? "" }
                });
            }

            _form.Bridge.Send(WebBridge.Msg("browser.doh",
                "items", items,
                "template", Core.BrowserDoh.Template,
                "summary", Core.BrowserDoh.StatusText()));
        }

        /// <summary>Отдать редактору полный текст hosts и его разбор.</summary>
        private void SendHostsRaw()
        {
            string text = HostsFile.ReadSystem();

            if (text == null)
            {
                _form.Bridge.Send(WebBridge.Msg("hosts.raw", "ok", false,
                    "error", "не удалось прочитать hosts (нужны права?)"));
                return;
            }

            HostsReport report = HostsEditor.Analyze(text);

            _form.Bridge.Send(WebBridge.Msg("hosts.raw",
                "ok", true,
                "text", text,
                "summary", report.Summary(),
                "conflicts", ToObjects(report.ConflictDetails),
                "duplicates", (long)report.DuplicateHosts,
                "invalid", ToObjects(report.Invalid),
                "path", HostsFile.SystemPath));
        }

        private static List<object> ToObjects(List<string> items)
        {
            List<object> result = new List<object>();
            foreach (string s in items) result.Add(s);
            return result;
        }

        /// <summary>
        /// Идентификатор для стратегии, собранной подбором фейка.
        ///
        /// В id входит и исходная стратегия, и имя файла фейка: подобрали
        /// другой фейк — это другая стратегия, и она не должна затирать
        /// предыдущий результат. Хеш исходного id нужен, потому что он длинный
        /// и содержит точки, а имя файла — потому что именно оно отличает
        /// варианты.
        /// </summary>
        private static string TunedId(string strategyId, string file)
        {
            uint hash = 2166136261;

            foreach (char c in strategyId ?? "")
                hash = (hash ^ c) * 16777619;

            string fake = System.IO.Path.GetFileNameWithoutExtension(file ?? "fake");

            return "custom.tuned." + hash.ToString("x8") + "." + fake;
        }

        // ------------------------------------------------------- подбор фейка

        private readonly object _tuneGate = new object();
        private CancellationTokenSource _tuneCancel;

        /// <summary>
        /// Начать подбор фейка. false — уже идёт другой.
        ///
        /// Почему не разрешаем два подбора сразу: каждый запускает движок и
        /// перехватывает трафик. Два одновременно — это два winws с одинаковым
        /// фильтром, второй выходит с ошибкой, и оба прогона меряют чужой обход.
        /// </summary>
        private bool BeginFakeTune(CancellationTokenSource cancel)
        {
            lock (_tuneGate)
            {
                if (_tuneCancel != null) return false;

                _tuneCancel = cancel;
                return true;
            }
        }

        // Контекст последнего подбора: нужен, чтобы человек мог оставить ЛЮБОЙ
        // проверенный вариант, а не только автоматического победителя.
        // Временные стратегии удаляются в конце подбора, поэтому вариант
        // восстанавливается из (стратегия, слот, файл) заново.
        private string _lastTuneStrategyId = "";

        // Показывать ли стратегии zapret 1 при движке zapret 2. Управляется
        // галочкой в интерфейсе, по умолчанию выключено.
        private bool _includeV1Strategies;
        private FakeSlot _lastTuneSlot;

        // Файлы, которые на последнем подборе прошли хотя бы одну цель.
        // Сохранять остальные нельзя: это заведомо нерабочие варианты.
        private HashSet<string> _lastTunePickable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Оставить выбранный при подборе фейк: собрать вариант и сохранить
        /// как свою стратегию.
        ///
        /// Почему не «применить сразу»: сохранённая стратегия видна в списке,
        /// её можно сравнить с другими и удалить. Применение без сохранения
        /// оставляло бы человека без ответа на «а что я сейчас включил».
        /// </summary>
        private void ApplyTunedFake(string file)
        {
            if (_lastTuneSlot == null || _lastTuneStrategyId.Length == 0)
            {
                _form.Bridge.Send(WebBridge.Msg("strategy.tunePicked",
                    "ok", false,
                    "file", file,
                    "error", "нет данных последнего подбора — запустите подбор заново"));
                return;
            }

            // Защита от сохранения заведомо нерабочего варианта. Интерфейс
            // такие кнопки блокирует, но проверка живёт здесь, а не только в
            // разметке: страницу можно открыть в браузере и послать что угодно.
            if (!_lastTunePickable.Contains(file))
            {
                _form.Bridge.Send(WebBridge.Msg("strategy.tunePicked",
                    "ok", false,
                    "file", file,
                    "error", "этот вариант не прошёл ни одной цели — сохранять его нельзя"));
                return;
            }

            Strategy strategy = _zapret.Strategies.Find(_lastTuneStrategyId);

            if (strategy == null)
            {
                _form.Bridge.Send(WebBridge.Msg("strategy.tunePicked",
                    "ok", false,
                    "file", file,
                    "error", "исходная стратегия больше не существует"));
                return;
            }

            Strategy variant = FakeSweeper.Variant(strategy, _lastTuneSlot, file, "__tunepick");

            if (variant == null)
            {
                _form.Bridge.Send(WebBridge.Msg("strategy.tunePicked",
                    "ok", false,
                    "file", file,
                    "error", "не удалось собрать вариант с файлом " + file));
                return;
            }

            string newId = TunedId(_lastTuneStrategyId, file);

            string written = _zapret.SaveCustomStrategy(
                variant,
                newId,
                strategy.Name + " · " + file,
                "подбор фейка: " + _lastTuneSlot.Describe());

            bool ok = string.Equals(written, newId, StringComparison.Ordinal);

            Log.Info("DIAG", "выбран фейк " + file + ": " + (ok ? "сохранён как " + newId : written));

            _form.Bridge.Send(WebBridge.Msg("strategy.tunePicked",
                "ok", ok,
                "file", file,
                "saved", ok ? written : "",
                "error", ok ? "" : written));

            PushStrategies();
        }

        private void EndFakeTune(CancellationTokenSource cancel)
        {
            lock (_tuneGate)
            {
                if (ReferenceEquals(_tuneCancel, cancel)) _tuneCancel = null;
            }

            try { cancel.Dispose(); } catch { }

            // Перебор гонял движок десятки раз; после него состояние разреза
            // у HTTP-прокси могло остаться «от промежуточного» перехода.
            SyncHttpProxyWithEngine();
        }

        /// <summary>
        /// Остановить подбор. Токен проверяется перед каждым вариантом, поэтому
        /// ожидание — это один текущий вариант (запуск движка + проба), а не
        /// весь перебор.
        /// </summary>
        private void CancelFakeTune()
        {
            CancellationTokenSource cancel;

            lock (_tuneGate) cancel = _tuneCancel;

            if (cancel == null)
            {
                Log.Info("DIAG", "остановка подбора: подбор не идёт");
                return;
            }

            try
            {
                cancel.Cancel();
                Log.Info("DIAG", "подбор фейка: остановка запрошена");
            }
            catch (ObjectDisposedException)
            {
                // уже завершился сам — это не ошибка
            }
        }

        /// <summary>Сколько имён в тексте hosts — для отчёта «добавлено N».</summary>
        private static int CountHosts(string text)
        {
            return HostsEditor.Analyze(text).UniqueHosts;
        }

        /// <summary>Отдать список фиксов и источников с их состоянием.</summary>
        private void SendHostsFixes()
        {
            List<object> items = new List<object>();

            // Наборы: свои первыми (их человек и ищет), потом поставка.
            foreach (HostsFix fix in HostsFixes.LoadAll())
            {
                items.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "id", fix.Id },
                    { "name", fix.Name },
                    { "note", fix.Note ?? "" },
                    { "count", (long)fix.Count },
                    { "remote", false },
                    { "custom", fix.Custom }
                });
            }

            foreach (HostsSource source in HostsFixes.Sources())
            {
                bool ready;
                string state = HostsFixes.Describe(source, out ready);

                items.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "id", source.Id },
                    { "name", source.Name },
                    { "note", source.Note ?? "" },
                    { "count", (long)HostsFixes.CountEntries(source) },
                    { "remote", true },
                    { "state", state },
                    { "ready", ready },
                    { "url", source.Url }
                });
            }

            // вшитые: работают без сети, помечены отдельно
            foreach (HostsSource source in HostsFixes.Bundled())
            {
                bool ready;
                string state = HostsFixes.Describe(source, out ready);

                items.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "id", source.Id },
                    { "name", source.Name },
                    { "note", source.Note ?? "" },
                    { "count", (long)HostsFixes.CountEntries(source) },
                    { "remote", false },
                    { "bundled", true },
                    { "careful", source.Careful },
                    { "state", state },
                    { "ready", ready },
                    { "url", "" }
                });
            }

            _form.Bridge.Send(WebBridge.Msg("hosts.fixes", "items", items));
        }

        /// <summary>
        /// Паки исправлений для экрана «Исправления».
        ///
        /// Отдаём всё, что нужно, чтобы человек решил сам: что делает пак, что
        /// именно проверено, чем он может помешать и сколько в нём записей.
        /// Скрыть предупреждение «может помешать» — значит получить «нажал,
        /// стало хуже, а меня не предупредили».
        /// </summary>
        private void SendFixPacks()
        {
            List<object> items = new List<object>();

            foreach (FixPack pack in FixPacks.Load())
            {
                int count = pack.IsHostlist ? pack.Entries.Count : pack.Args.Count;

                items.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "id", pack.Id },
                    { "name", pack.Name },
                    { "kind", pack.Kind },
                    { "note", pack.Note ?? "" },
                    { "warning", pack.Warning ?? "" },
                    { "checked", pack.Checked ?? "" },
                    { "count", (long)count },
                    { "isHostlist", pack.IsHostlist },
                    { "isStrategy", pack.IsStrategy }
                });
            }

            _form.Bridge.Send(WebBridge.Msg("fixes.packs", "items", items));
        }

        /// <summary>Состояние системного DoH — для карточки в диагностике.</summary>
        /// <summary>
        /// Если системный DoH был включён, поднимаем резолвер при старте: система
        /// уже смотрит на 127.0.0.1, и без нашего сервера DNS не работает вовсе.
        /// Это важнее любой другой инициализации.
        /// </summary>
        private void TryStartSystemDns()
        {
            if (!Core.SystemDns.IsEnabled)
            {
                // Флаг в настройках без состояния в системе — значит выключили
                // извне (или чистили data). Не врём в интерфейсе.
                if (_settings.SystemDns)
                {
                    _settings.SystemDns = false;
                    _settings.Save();
                }

                SendSystemDns();
                return;
            }

            string error = _localDns.Start();

            if (error == null && !_localDns.SelfCheck(8000))
                error = "резолвер не отвечает (DoH недоступен?)";

            if (error != null)
            {
                Log.Error("DNS", "системный DNS указывает на 127.0.0.1, а резолвер не работает: " + error);

                // Ключевое: НЕ оставляем систему с мёртвым DNS.
                //
                // Раньше здесь было только уведомление в трее, а адаптер
                // продолжал смотреть на 127.0.0.1. Человек получал машину без
                // интернета и искал причину где угодно, кроме DNS. Возврат
                // серверов — единственное правильное действие: пусть будет
                // DNS провайдера, но будет.
                string restored = Core.SystemDns.Disable();

                _settings.SystemDns = false;
                _settings.Save();

                SendSystemDns();

                _tray.Notify(AppInfo.Name,
                    restored == null
                        ? "Локальный DNS не запустился (" + error + "). Системный DNS возвращён на прежний"
                        : "Локальный DNS не запустился (" + error + "), и вернуть DNS не удалось: " + restored,
                    restored == null ? ToolTipIcon.Warning : ToolTipIcon.Error);

                return;
            }

            Log.Info("DNS", "системный DNS поднят: " + _localDns.StatusLine());

            _settings.SystemDns = true;
            _settings.Save();

            SendSystemDns();
        }

        /// <summary>
        /// Сторож системного DNS: раз в 30 секунд проверяет, что резолвер жив.
        ///
        /// Зачем: если локальный DNS умрёт (порт отобрали, поток упал, апстрим
        /// перестал отвечать), система останется с единственным адресом
        /// 127.0.0.1 и без интернета. Человек при этом не откроет диагностику —
        /// он и не знает, что сломано.
        ///
        /// Сторож пытается поднять резолвер; если не выходит — возвращает
        /// системе прежние серверы. Плохой DNS провайдера лучше отсутствия DNS.
        /// </summary>
        private void StartDnsWatchdog()
        {
            Thread watch = new Thread(delegate ()
            {
                while (!_exiting)
                {
                    try { Thread.Sleep(30000); } catch { break; }
                    if (_exiting) break;

                    try { WatchDnsOnce(); }
                    catch (Exception ex) { Log.Debug("DNS", "сторож: " + ex.Message); }
                }
            })
            {
                IsBackground = true,
                Name = "dns-watchdog"
            };

            watch.Start();
        }

        private void WatchDnsOnce()
        {
            if (!Core.SystemDns.IsEnabled)
            {
                _dnsBadChecks = 0;
                return;
            }

            // ---- резолвер не запущен: поднимаем
            if (!_localDns.IsRunning)
            {
                Log.Warn("DNS", "система смотрит на 127.0.0.1, а резолвер не работает — поднимаю");

                string error = _localDns.Start();

                if (error == null && _localDns.SelfCheck(5000))
                {
                    _dnsBadChecks = 0;

                    Log.Info("DNS", "резолвер поднят сторожем");
                    SendSystemDns();
                    return;
                }

                RestoreDns("резолвер не поднялся: " + (error ?? "не отвечает"));
                return;
            }

            // ---- резолвер работает, но отвечает ли он по-настоящему?
            //
            // Это второй, неочевидный отказ: порт открыт, поток жив, а DoH
            // недоступен — значит на каждый запрос уходит SERVFAIL. Windows
            // считает SERVFAIL ответом и на запасной сервер НЕ переключится,
            // то есть интернета не будет, хотя «всё запущено».
            if (_localDns.SelfCheck(5000))
            {
                _dnsBadChecks = 0;
                return;
            }

            _dnsBadChecks++;

            Log.Warn("DNS", "резолвер не ответил на проверку (" + _dnsBadChecks + "/2)");

            // Две неудачи подряд, а не одна: одиночный таймаут — это нормальная
            // сетевая случайность, и рвать из-за него DNS нельзя.
            if (_dnsBadChecks < 2) return;

            RestoreDns("локальный DNS отвечает ошибкой");
        }

        /// <summary>
        /// Вернуть системе прежний DNS и сказать об этом.
        ///
        /// Плохой DNS провайдера лучше отсутствия DNS: в первом случае хоть
        /// что-то открывается, во втором не работает ничего и человек не
        /// понимает почему.
        /// </summary>
        private void RestoreDns(string reason)
        {
            _dnsBadChecks = 0;

            Log.Error("DNS", reason + " — возвращаю прежний DNS");

            string restored = Core.SystemDns.Disable();

            _settings.SystemDns = false;
            _settings.Save();

            SendSystemDns();

            _tray.Notify(AppInfo.Name,
                restored == null
                    ? "Локальный DNS не работает (" + reason + "). Прежний DNS возвращён — интернет должен заработать"
                    : "Локальный DNS не работает (" + reason + "), вернуть DNS не удалось: " + restored,
                restored == null ? ToolTipIcon.Warning : ToolTipIcon.Error);
        }

        /// <summary>Состояние своего движка для интерфейса.</summary>
        /// <summary>
        /// Прогон всех техник по очереди и таблица результатов.
        ///
        /// Требует замера «что заблокировано»: без него непонятно, что вообще
        /// проверять, и техника получает баллы за сайты, которые и так открыты.
        /// </summary>
        private void RunCompareUi(CancellationToken token)
        {
            Baseline.Snapshot baseline = Baseline.Load();

            if (baseline == null || baseline.Blocked.Count == 0)
            {
                DiagProgress("замеряю, что заблокировано (это ~20–40 с)…");

                baseline = Baseline.Measure(new ConnectivityProbe(), 10, true, token,
                                            ProbeTargets.ForSettings());

                if (token.IsCancellationRequested)
                {
                    _form.Bridge.Send(WebBridge.Msg("own.compare",
                        "ok", true, "items", new List<object>(),
                        "summary", "отменено", "cancelled", true));
                    return;
                }
            }

            if (baseline == null || baseline.Blocked.Count == 0)
            {
                _form.Bridge.Send(WebBridge.Msg("own.compare",
                    "ok", false,
                    "error", "ничего не заблокировано — сравнивать нечего"));
                return;
            }

            List<Zapret.Own.Technique> techniques = new List<Zapret.Own.Technique>();

            foreach (KeyValuePair<string, Zapret.Own.Technique> pair in TechniqueTester.All())
                techniques.Add(pair.Value);

            List<TechniqueScore> scores = TechniqueTester.Run(
                techniques, baseline, 4, 8,
                (index, total, name) => _form.Bridge.Send(WebBridge.Msg("diag.progress",
                    "line", "техника " + name + " (" + index + "/" + total + ")",
                    "index", (long)index,
                    "total", (long)total,
                    "done", false)),
                line => DiagProgress(line),
                token);

            if (scores.Count > 0 && !token.IsCancellationRequested)
                ScanResults.SaveTechniques(scores, baseline.Network);

            List<object> items = new List<object>();

            foreach (TechniqueScore s in scores)
            {
                List<object> failed = new List<object>();
                foreach (string f in s.Failed) failed.Add(f);

                items.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "name", s.Name },
                    { "okCount", (long)s.OkCount },
                    { "total", (long)s.Total },
                    { "avgMs", (long)s.AvgMs },
                    { "score", (long)s.Score },
                    { "breakdown", s.Breakdown() },
                    { "reasons", s.Reasons ?? "" },
                    { "failed", failed },
                    { "error", s.Error ?? "" }
                });
            }

            string summary;

            if (token.IsCancellationRequested)
            {
                summary = "отменено — проверено " + scores.Count;
            }
            else if (scores.Count == 0)
            {
                summary = "ничего не проверено";
            }
            else
            {
                TechniqueScore best = scores[0];

                summary = "лучшая: " + best.Name + " (" + best.OkCount + "/" + best.Total +
                          ", счёт " + best.Score + ") против " + baseline.Blocked.Count + " целей";

                bool allZero = true;
                foreach (TechniqueScore s in scores) if (s.OkCount > 0) allZero = false;

                if (allZero)
                    summary += ". Ни одна техника не пробила ни одной цели — дело не в технике: " +
                               "движок не перехватывает трафик или блокировка другого типа";
            }

            _form.Bridge.Send(WebBridge.Msg("own.compare",
                "ok", true,
                "items", items,
                "summary", summary,
                "cancelled", token.IsCancellationRequested));
        }

        /// <summary>Состояние службы для интерфейса.</summary>
        private void SendServiceState()
        {
            ServiceStatus status = ServiceManager.Query();
            lock (_serviceGate)
            {
                _serviceRunning = status.Running;
                _serviceCheckedAt = DateTime.UtcNow;
            }

            // Трей показывает пункт перезапуска только при установленной службе:
            // у большинства людей её нет, и лишний серый пункт — это вопрос без
            // ответа. Состояние спрашиваем здесь же, чтобы не запускать sc дважды.
            _tray.SetServiceRestartAvailable(status.Installed);

            _form.Bridge.Send(WebBridge.Msg("service",
                "installed", status.Installed,
                "running", status.Running,
                "pending", status.StartPending || status.StopPending,
                "state", status.Text(),
                "path", status.Path ?? "",
                "problem", status.Problem ?? ""));
        }

        private void SendServiceResult(string action, ServiceResult result)
        {
            if (result.Ok)
                Log.Info("SVC", action + ": " + result.Message);
            else
                Log.Warn("SVC", action + ": " + result.Message);

            _form.Bridge.Send(WebBridge.Msg("service.result",
                "action", action,
                "ok", result.Ok,
                "message", result.Message ?? ""));

            SendServiceState();
            PushState();
        }

        /// <summary>
        /// Погасить свой движок перед запуском службы.
        ///
        /// Не «на всякий случай», а обязательно: winws один на машину. Если
        /// оставить свой запущенным, служба стартует и упадёт на занятом
        /// драйвере, а человек увидит «служба не запустилась» без причины.
        /// </summary>
        private void StopEngineForService()
        {
            if (_zapret.State == ProtectionState.Running || _zapret.State == ProtectionState.Starting)
            {
                Log.Info("SVC", "выключаю обход из приложения: его подхватит служба");

                try { _zapret.Stop(); } catch (Exception ex) { Log.Exception("SVC", "остановка", ex); }

                Thread.Sleep(1200);
            }
        }

        /// <summary>
        /// Список стратегий v1 с вердиктом «исполнима / нет».
        ///
        /// Читаем в фоне: состав каталога и файлы могут измениться между проверками.
        /// </summary>
        private void SendOwnCompat()
        {
            List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();

            try
            {
                _zapret.EnsureStrategies();
                var placeholders = _zapret.Engine.BuildPlaceholders(_settings.GameFilter);
                foreach (Strategy strategy in _zapret.Strategies.ByEngine("v1"))
                {
                    if (_exiting) return;
                    var compat = Zapret.Own.WinwsCompat.Parse(strategy, placeholders);
                    list.Add(new Dictionary<string, object>
                    {
                        { "id", strategy.Id }, { "name", strategy.Name },
                        { "ok", compat.Ok }, { "summary", compat.Summary() }
                    });
                }
            }
            catch (Exception ex)
            {
                Log.Warn("OWN", "совместимость стратегий: " + ex.Message);
            }

            _form.Bridge.Send(WebBridge.Msg("own.compat", "strategies", list));
        }

        // ------------------------------------------------- свой движок как основной

        /// <summary>Работает ли свой движок прямо сейчас.</summary>
        private bool OwnEngineRunning()
        {
            lock (_ownGate) return _ownEngine != null;
        }

        /// <summary>
        /// Запустить свой движок на стратегии из списка (кнопка питания).
        ///
        /// Возвращает null при успехе. Ошибки старта ловятся синхронно: движок
        /// открывает драйвер до того, как уйти в цикл, и «занято другим
        /// перехватчиком» человек должен увидеть сразу, а не через минуту
        /// в логе.
        /// </summary>
        private string StartOwnWithStrategy(string strategyId)
        {
            _zapret.EnsureStrategies();
            Strategy strategy = _zapret.Strategies.Find(strategyId);

            if (strategy == null) return "стратегия не найдена: " + strategyId;

            if (string.Equals(strategy.Engine, "v2", StringComparison.OrdinalIgnoreCase))
                return "стратегии zapret 2 написаны на Lua — своим движком их не исполнить";

            Zapret.Own.CompatResult compat = Zapret.Own.WinwsCompat.Parse(
                strategy, _zapret.Engine.BuildPlaceholders(_settings.GameFilter));

            Log.Info("OWN", "стратегия " + strategyId + ": " + compat.Summary());

            foreach (string line in compat.Detail().Split('\n'))
                if (line.Length > 0 && line.IndexOf("не поддержано", StringComparison.Ordinal) >= 0)
                    Log.Warn("OWN", line);

            if (!compat.Ok) return "из стратегии нечего исполнять: " + compat.Summary();

            Zapret.Own.OwnEngineOptions options = new Zapret.Own.OwnEngineOptions
            {
                Profiles = compat.Profiles,
                Seconds = 0,            // до остановки кнопкой
                DryRun = false,
                FakeSwap = _settings.OwnFakeSwap,
                QuicFakeFile = ResolveFakePath(_settings.OwnQuicFake)
            };

            return StartOwnCore(options, strategy.Id, strategy.Name);
        }

        /// <summary>
        /// Запуск в отдельном потоке с ожиданием факта старта.
        ///
        /// Почему не просто Run() в этом же потоке: Run блокируется до
        /// остановки, а вызывающему нужно вернуть результат — «поднялось» или
        /// «нет» — чтобы кнопка питания не висела в неопределённом состоянии.
        /// </summary>
        private string StartOwnCore(Zapret.Own.OwnEngineOptions options, string strategyId, string strategyName)
        {
            System.Threading.CancellationTokenSource cancel;

            lock (_ownGate)
            {
                if (_ownEngine != null) return "свой движок уже запущен — сначала остановите";

                _ownCancel = new System.Threading.CancellationTokenSource();
                cancel = _ownCancel;

                _ownStartedAt = DateTime.UtcNow;
                _ownStrategyName = strategyName ?? "";
                _ownStrategyId = strategyId ?? "";
            }

            Zapret.Own.OwnEngine engine = new Zapret.Own.OwnEngine(options);

            // сигнал «драйвер открыт»; ошибка до сигнала — это ошибка старта
            System.Threading.ManualResetEventSlim started = new System.Threading.ManualResetEventSlim(false);
            string startupError = null;
            bool startupFailed = false;
            bool startedOk = false;

            lock (_ownGate) _ownEngine = engine;

            Thread worker = new Thread(delegate ()
            {
                string error;

                try
                {
                    error = engine.Run(cancel.Token, delegate
                    {
                        startedOk = true;
                        started.Set();
                    });
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    Log.Exception("OWN", "движок", ex);
                }

                if (!started.IsSet)
                {
                    // не дошли до открытия драйвера: это ошибка старта, и её
                    // надо вернуть вызывающему, а не только записать в лог
                    lock (_ownGate)
                    {
                        if (!startupFailed) startupError = error;
                        startupFailed = true;
                    }

                    started.Set();
                }
                else
                {
                    Log.Info("OWN", "движок остановлен: " + engine.Stats.Summary());
                }

                lock (_ownGate)
                {
                    _ownLastStats = engine.Stats;
                    _ownEngine = null;
                    _ownCancel = null;
                    _ownThread = null;
                    _ownStartedAt = DateTime.MinValue;
                    _ownStrategyName = "";
                    _ownStrategyId = "";
                }

                SendOwnState();
                PushState();
            })
            {
                IsBackground = true,
                Name = "own-main"
            };

            lock (_ownGate) _ownThread = worker;

            worker.Start();

            // Ждём факт старта. 10 секунд — с запасом: WinDivert ставит драйвер
            // при первом открытии, и на холодной системе это не мгновенно.
            started.Wait(10000);

            lock (_ownGate)
            {
                if (startupFailed)
                {
                    _ownEngine = null;
                    _ownCancel = null;
                    _ownThread = null;
                    _ownStartedAt = DateTime.MinValue;
                    _ownStrategyName = "";
                    _ownStrategyId = "";

                    return startupError ?? "движок не запустился";
                }
            }

            if (!startedOk)
            {
                // Поток ещё жив, но драйвер не открылся за 10 секунд. Гасим его
                // сами: оставить «запущенным» то, что не работает, — это кнопка,
                // которая показывает ВКЛ и ничего не обходит.
                StopOwnEngineNow();

                return "движок не открыл драйвер за 10 секунд";
            }

            Log.Info("OWN", "обход запущен своим движком: " + strategyId);

            return null;
        }

        /// <summary>
        /// Погасить свой движок и ДОЖДАТЬСЯ выгрузки драйвера.
        ///
        /// Join обязателен: без него следующий запуск (winws или снова свой)
        /// упрётся в занятый WinDivert и выдаст «драйвер занят другим
        /// перехватчиком» — то есть смена движка будет ломаться через раз.
        /// </summary>
        private void StopOwnEngineNow()
        {
            System.Threading.CancellationTokenSource cancel;
            Thread thread;

            lock (_ownGate)
            {
                cancel = _ownCancel;
                thread = _ownThread;
            }

            if (cancel == null) return;

            try { cancel.Cancel(); } catch { }

            try { if (thread != null) thread.Join(4000); } catch { }
        }

        private void SendOwnState()
        {
            Zapret.Own.OwnEngineStats stats;
            bool running;

            lock (_ownGate)
            {
                running = _ownEngine != null;
                stats = _ownLastStats;
            }

            _form.Bridge.Send(WebBridge.Msg("own.state",
                "running", running,
                "summary", stats == null ? "ещё не запускался" : stats.Summary()));
        }

        /// <summary>
        /// Запуск своего движка с выбранной техникой.
        ///
        /// Работает в фоне и живёт до Stop, конца времени или выхода из
        /// приложения. Статистика обновляется по таймеру в интерфейсе —
        /// опрашивать счётчики чаще раза в секунду смысла нет.
        /// </summary>
        private void StartOwnEngine(Dictionary<string, object> msg)
        {
            Zapret.Own.TechniqueOptions technique = new Zapret.Own.TechniqueOptions();

            string kind = Json.GetString(msg, "tech", "split");

            if (kind == "multisplit") technique.Kind = Zapret.Own.Technique.MultiSplit;
            else if (kind == "multidisorder") technique.Kind = Zapret.Own.Technique.MultiDisorder;
            else if (kind == "hostfakesplit") technique.Kind = Zapret.Own.Technique.HostFakeSplit;
            else if (kind == "fake") technique.Kind = Zapret.Own.Technique.Fake;
            else if (kind == "fakedsplit") technique.Kind = Zapret.Own.Technique.FakeSplit;
            else if (kind == "syndata") technique.Kind = Zapret.Own.Technique.SynData;
            else if (kind == "oob") technique.Kind = Zapret.Own.Technique.Oob;
            else if (kind == "wsize") technique.Kind = Zapret.Own.Technique.WindowSize;
            else if (kind == "udplen") technique.Kind = Zapret.Own.Technique.UdpLen;
            else if (kind == "uppersni") technique.Kind = Zapret.Own.Technique.SniUpper;
            else technique.Kind = Zapret.Own.Technique.Split;

            technique.Position = Math.Max(1, Json.GetInt(msg, "position", 1));
            technique.Repeats = Math.Max(1, Math.Min(16, Json.GetInt(msg, "repeats", 6)));
            technique.Overlap = Math.Max(0, Math.Min(1400, Json.GetInt(msg, "overlap", 0)));
            technique.BadSum = Json.GetBool(msg, "badsum", false);
            technique.BadSeq = Json.GetBool(msg, "badseq", false);
            technique.Md5Sig = Json.GetBool(msg, "md5sig", false);
            technique.DataNoAck = Json.GetBool(msg, "datanoack", false);

            string positions = Json.GetString(msg, "positions", "");
            if (positions.Length > 0)
            {
                foreach (string part in positions.Split(','))
                {
                    int p;
                    if (int.TryParse(part.Trim(), out p) && p > 0) technique.Positions.Add(p);
                }
            }

            int seconds = Json.GetInt(msg, "seconds", 30);

            // 0 = работать до нажатия «Остановить» (постоянный режим)
            if (seconds < 0) seconds = 0;

            // Без фильтра — весь трафик, и это режим «проверить технику».
            // Для постоянной работы фильтр обязателен: иначе движок лезет в банк.
            bool useFilter = Json.GetBool(msg, "filter", true);

            Zapret.Own.OwnFilter filter = useFilter ? Zapret.Own.OwnFilter.FromEngineLists() : null;

            // Стратегия из strategies.json: исполнять её нашим движком.
            // Это P10.5 — те же стратегии, другой движок, чтобы «встроенный /
            // zapret» были сравнимы, а не просто разными наборами.
            string strategyId = Json.GetString(msg, "strategy", "");
            Zapret.Own.CompatResult compat = null;

            if (strategyId.Length > 0)
            {
                Zapret.Strategy strategy = _zapret.Strategies.Find(strategyId);

                if (strategy == null)
                {
                    _form.Bridge.Send(WebBridge.Msg("own.state",
                        "running", false,
                        "error", "стратегия не найдена: " + strategyId));
                    return;
                }

                if (string.Equals(strategy.Engine, "v2", StringComparison.OrdinalIgnoreCase))
                {
                    _form.Bridge.Send(WebBridge.Msg("own.state",
                        "running", false,
                        "error", "стратегии zapret 2 написаны на Lua — своим движком их не исполнить"));
                    return;
                }

                compat = Zapret.Own.WinwsCompat.Parse(
                    strategy, _zapret.Engine.BuildPlaceholders(_settings.GameFilter));

                Log.Info("OWN", "стратегия " + strategyId + ": " + compat.Summary());

                foreach (string line in compat.Detail().Split('\n'))
                    if (line.Length > 0 && line.IndexOf("не поддержано", StringComparison.Ordinal) >= 0)
                        Log.Warn("OWN", line);

                if (!compat.Ok)
                {
                    _form.Bridge.Send(WebBridge.Msg("own.state",
                        "running", false,
                        "error", "из стратегии нечего исполнять: " + compat.Summary()));
                    return;
                }
            }

            // Профили: разные техники для разных целей, как `--new` у winws.
            // Включаются по умолчанию — это не отдельный режим, а уточнение
            // уже выбранной техники: для «остального» остаётся ровно она.
            bool useProfiles = Json.GetBool(msg, "profiles", true);
            bool fakeSwap = Json.GetBool(msg, "fakeswap", _settings.OwnFakeSwap);

            if (fakeSwap != _settings.OwnFakeSwap)
            {
                _settings.OwnFakeSwap = fakeSwap;
                _settings.Save();
            }

            if (msg.ContainsKey("quicFake"))
            {
                string chosen = Settings.NormalizeFakeFileName(Json.GetString(msg, "quicFake", ""));

                if (chosen != _settings.OwnQuicFake)
                {
                    _settings.OwnQuicFake = chosen;
                    _settings.Save();
                }
            }

            string quicFakePath = ResolveFakePath(_settings.OwnQuicFake);

            if (_settings.OwnQuicFake.Length > 0 && quicFakePath.Length == 0)
                Log.Warn("OWN", "выбранный QUIC-фейк не найден: " + _settings.OwnQuicFake +
                                " — будет ротация из библиотеки");

            Zapret.Own.OwnEngineOptions options = new Zapret.Own.OwnEngineOptions
            {
                Technique = technique,
                Seconds = seconds,
                DryRun = Json.GetBool(msg, "dry", false),
                FakeSwap = fakeSwap,
                QuicFakeFile = quicFakePath,
                // Списки читаем только когда они реально нужны: 33 000 подсетей
                // строятся заметное время, а в режиме проверки техники они
                // наоборот мешают — надо видеть весь трафик.
                Filter = useProfiles ? null : filter,
                Profiles = compat != null
                    ? compat.Profiles
                    : useProfiles
                        ? Zapret.Own.OwnProfileSet.ZapretLike(technique, filter)
                        : null
            };

            if (options.Filter != null && options.Filter.HasLimits)
                Log.Info("OWN", "фильтр: " + options.Filter.Describe());

            if (options.Profiles != null)
                Log.Info("OWN", "профили: " + options.Profiles.Describe());

            System.Threading.CancellationTokenSource cancel;

            lock (_ownGate)
            {
                if (_ownEngine != null)
                {
                    _form.Bridge.Send(WebBridge.Msg("own.state",
                        "running", true,
                        "error", "уже запущен — сначала остановите"));
                    return;
                }

                _ownCancel = new System.Threading.CancellationTokenSource();
                cancel = _ownCancel;
            }

            Zapret.Own.OwnEngine engine = new Zapret.Own.OwnEngine(options);

            lock (_ownGate) _ownEngine = engine;

            try
            {
                string error = engine.Run(cancel.Token);

                lock (_ownGate)
                {
                    _ownLastStats = engine.Stats;
                    _ownEngine = null;
                    _ownCancel = null;
                }

                if (error != null)
                {
                    Log.Warn("OWN", "движок не запустился: " + error);

                    _form.Bridge.Send(WebBridge.Msg("own.state",
                        "running", false,
                        "error", error,
                        "summary", engine.Stats.Summary()));
                    return;
                }

                Log.Info("OWN", "движок остановлен: " + engine.Stats.Summary());
                SendOwnState();
            }
            catch (Exception ex)
            {
                Log.Exception("OWN", "движок", ex);

                lock (_ownGate)
                {
                    _ownEngine = null;
                    _ownCancel = null;
                }

                _form.Bridge.Send(WebBridge.Msg("own.state",
                    "running", false,
                    "error", ex.Message));
            }
        }

        private void StopOwnEngine()
        {
            System.Threading.CancellationTokenSource cancel;

            lock (_ownGate) cancel = _ownCancel;

            if (cancel == null)
            {
                SendOwnState();
                return;
            }

            Log.Info("OWN", "остановка своего движка по кнопке");

            try { cancel.Cancel(); }
            catch (Exception ex) { Log.Exception("OWN", "отмена", ex); }
        }

        private void SendSystemDns()
        {
            bool pointed = Core.SystemDns.IsEnabled;
            bool running = _localDns.IsRunning;
            List<string> fallbacks = pointed
                ? Core.SystemDns.FallbackList()
                : new List<string>();

            // Опасное состояние: система смотрит на нас, а мы не отвечаем.
            // Это «нет интернета» целиком, и человек должен видеть причину
            // прямо на карточке DNS, а не догадываться.
            string problem = "";

            if (pointed && !running)
                problem = "Система смотрит на 127.0.0.1, а локальный DNS не работает — "
                        + "интернета не будет. Нажмите «Вернуть DNS».";

            // Отдельный случай: состояние потеряно, а DNS уже сломан прошлой
            // версией программы. Тогда `pointed` = false, и без этой проверки
            // карточка молчала бы о самой опасной поломке.
            string brokenAdapter, brokenServers;

            if (problem.Length == 0 && Core.SystemDns.IsBrokenWithoutState(out brokenAdapter, out brokenServers))
            {
                problem = "DNS адаптера «" + brokenAdapter + "» указывает на 127.0.0.1 (" + brokenServers +
                          "), а программы, которая его обслуживает, нет — интернета не будет. " +
                          "Нажмите «Вернуть DNS».";
            }

            _form.Bridge.Send(WebBridge.Msg("sysdns",
                "ok", true,
                "enabled", _settings.SystemDns && running,
                "pointed", pointed,
                "running", running,
                "fallback", fallbacks.Count > 0,
                // Запасные адреса показываем поимённо: человеку важно знать,
                // что именно спасёт его, если программа закроется.
                "fallbacks", string.Join(", ", fallbacks.ToArray()),
                "problem", problem,
                "status", _localDns.StatusLine(),
                "target", Core.SystemDns.StatusText(),
                "upstream", _localDns.Upstream));
        }

        private void CancelDiag()
        {
            CancellationTokenSource cancel;

            lock (_diagGate) cancel = _diagCancel;
            if (cancel == null) return;

            Log.Info("DIAG", "запрошена отмена проверки: " + (_diagRunningTitle ?? ""));

            try { cancel.Cancel(); }
            catch (Exception ex) { Log.Exception("DIAG", "отмена", ex); }
        }

        private void SendDiagState()
        {
            string title;
            lock (_diagGate) title = _diagRunningTitle;

            _form.Bridge.Send(WebBridge.Msg("diag.state",
                "running", title != null,
                "title", title ?? ""));
        }

        /// <summary>
        /// Выключает обход перед проверкой, которая меряет «как без обхода».
        /// Возвращает true, если обход был включён (значит, его надо вернуть).
        /// </summary>
        private bool StopEngineForDiag(CancellationToken token)
        {
            ProtectionState state = _zapret.State;

            bool wasRunning = state == ProtectionState.Running || state == ProtectionState.Starting;
            if (!wasRunning) return false;

            Log.Info("DIAG", "обход выключен на время проверки");
            DiagProgress("останавливаю обход — иначе замер врёт…");

            _zapret.Stop();

            // `sc stop`/Kill возвращаются раньше выгрузки WinDivert
            Thread.Sleep(1200);
            return true;
        }

        /// <summary>Возвращает обход в то состояние, в котором он был до проверки.</summary>
        private void RestoreEngineAfterDiag(bool wasRunning)
        {
            if (!wasRunning) return;

            string id = _settings.StrategyId;
            if (string.IsNullOrEmpty(id)) return;

            try
            {
                string error = StartEngine(id);

                if (error != null)
                {
                    Log.Warn("DIAG", "не удалось вернуть обход: " + error);
                    return;
                }

                Log.Info("DIAG", "обход включён обратно: " + id);
            }
            catch (Exception ex)
            {
                Log.Exception("DIAG", "возврат обхода", ex);
            }
        }

        /// <summary>Строка прогресса для экрана диагностики.</summary>
        private void DiagProgress(string line)
        {
            _form.Bridge.Send(WebBridge.Msg("diag.progress", "line", line, "done", false));
        }

        /// <summary>Проверка прервана пользователем — сообщаем экрану и выходим.</summary>
        private bool DiagCancelled(CancellationToken token, string message, string summary)
        {
            if (!token.IsCancellationRequested) return false;

            _form.Bridge.Send(WebBridge.Msg(message,
                "items", new List<object>(),
                "summary", summary,
                "cancelled", true));

            return true;
        }

        private void RunBundleUi(CancellationToken token)
        {
            string path = DiagnosticBundle.DefaultDirectory();

            // Архив можно собирать и при включённом обходе: это снимок
            // «как есть», а не замер. Единственное, что делаем, — говорим,
            // что внутри лог с работающим движком.
            BundleResult result = DiagnosticBundle.Create(path, _settings, _zapret.Strategies);

            if (!result.Ok)
            {
                _form.Bridge.Send(WebBridge.Msg("diag.bundle",
                    "ok", false,
                    "error", result.Error ?? "неизвестная ошибка"));
                return;
            }

            _form.Bridge.Send(WebBridge.Msg("diag.bundle",
                "ok", true,
                "path", result.Path,
                "size", result.SizeText(),
                "entries", result.Entries,
                "folder", DiagnosticBundle.DefaultDirectory()));
        }

        /// <summary>
        /// Настройка «включать обход при старте» (settings.zapret.autoStart).
        ///
        /// Осторожность здесь важнее функции:
        ///   * без прав администратора обход включить нельзя — но показывать UAC
        ///     при каждом входе в систему unacceptable, поэтому просто пишем в лог;
        ///   * уведомление в трей — только если приложение стартовало свёрнутым
        ///     (то есть из автозапуска), иначе это шум при каждом обычном запуске;
        ///   * пробуем один раз за сессию, чтобы не бороться с пользователем,
        ///     который только что выключил обход вручную.
        /// </summary>
        /// <summary>
        /// Первый запуск: списки из бандла — заглушки (ipset-all.txt 18 байт с
        /// одним тестовым адресом, остальные тоже почти пустые). Все профили
        /// «IP Bypass …» при этом не совпадают ни с чем, и обход выглядит
        /// нерабочим: движок жив, ошибок нет, эффекта нет.
        ///
        /// Flowseal качает списки при установке, поэтому у их сборки такой дыры
        /// не видно. Делаем так же: тихо, в фоне, один раз за запуск — и не
        /// заставляем человека идти в «Списки» до первого включения.
        /// </summary>
        private void TryAutoUpdateLists()
        {
            if (_listsTried) return;
            _listsTried = true;

            // Сначала запас: вшитые списки раскладываем БЕЗ сети. Даже если
            // GitHub недоступен, обход должен работать с первого запуска.
            List<RestoreEntry> restored = BundledLists.Restore();

            int restoredCount = 0;
            foreach (RestoreEntry entry in restored) if (entry.Restored) restoredCount++;

            if (restoredCount > 0)
            {
                Log.Info("LIST", "списки из бандла: восстановлено " + restoredCount);
                SendIpsetState();
            }

            if (!_settings.UpdateLists) return;

            // `*-user.txt` — личные дополнения. Их отсутствие ломает winws
            // («не открылся список»), поэтому создаём пустые заранее.
            EnsureUserLists();

            bool needIpset = TooSmall("ipset-all.txt", 1024);
            bool needExclude = TooSmall("list-exclude.txt", 256);
            bool needIpExclude = TooSmall("ipset-exclude.txt", 32);

            if (!needIpset && !needExclude && !needIpExclude) return;

            Log.Info("LIST", "списки неполные — скачиваю при запуске: " +
                             (needIpset ? "ipset " : "") +
                             (needExclude ? "домены-исключения " : "") +
                             (needIpExclude ? "локальные сети" : ""));

            RunInBackground("lists-auto", () =>
            {
                if (needIpset) ReportAuto("ipset", ListsUpdater.UpdateIpset());
                if (needExclude) ReportAuto("домены-исключения", ListsUpdater.UpdateExcludeDomains());
                if (needIpExclude) ReportAuto("локальные сети", ListsUpdater.UpdateIpsetExclude());

                SendIpsetState();
            });
        }

        private static void ReportAuto(string what, UpdateResult r)
        {
            if (r.Ok)
                Log.Info("LIST", what + " скачано автоматически: " + r.Message + ", записей " + r.Entries);
            else
                Log.Warn("LIST", what + " не скачалось автоматически: " + r.Message);
        }

        private static bool TooSmall(string fileName, long minBytes)
        {
            try
            {
                string path = System.IO.Path.Combine(Paths.EngineListsDir, fileName);

                if (!System.IO.File.Exists(path)) return true;

                return new System.IO.FileInfo(path).Length < minBytes;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Создать пустые `*-user.txt`, если их нет: winws открывает их по
        /// `--hostlist=` и без файла ругается, а человек ничего не делал.
        /// </summary>
        private static void EnsureUserLists()
        {
            string[] names = { "list-general-user.txt", "list-exclude-user.txt", "ipset-exclude-user.txt" };

            foreach (string name in names)
            {
                try
                {
                    string path = System.IO.Path.Combine(Paths.EngineListsDir, name);

                    if (System.IO.File.Exists(path)) continue;

                    System.IO.Directory.CreateDirectory(Paths.EngineListsDir);
                    System.IO.File.WriteAllText(path, "", new System.Text.UTF8Encoding(false));

                    Log.Info("LIST", "создан пустой " + name);
                }
                catch (Exception ex)
                {
                    Log.Debug("LIST", "не удалось создать " + name + ": " + ex.Message);
                }
            }
        }

        private void TryAutoStartProtection()
        {
            if (_autoStartTried) return;
            _autoStartTried = true;

            if (!_settings.AutoStart) return;
            if (_zapret.State != ProtectionState.Stopped) return;

            if (!Elevation.IsElevated)
            {
                Log.Info("WINWS", "автозапуск обхода пропущен: нет прав администратора");

                if (_startedMinimized)
                    _tray.Notify(AppInfo.Name,
                        "Обход не включён автоматически: нужны права администратора. " +
                        "Включите его вручную.",
                        ToolTipIcon.Warning);

                return;
            }

            Log.Info("WINWS", "автозапуск обхода: " + _settings.StrategyId);

            RunInBackground("autostart-protection", () =>
            {
                string error = StartEngine(_settings.StrategyId);
                if (error != null)
                {
                    Log.Error("WINWS", "автозапуск обхода не удался: " + error);
                    _tray.Notify(AppInfo.Name, error, ToolTipIcon.Error);
                }
            });
        }

        /// <summary>Допустимые языки интерфейса. Всё остальное — русский.</summary>
        public static string NormalizeLanguage(string value)
        {
            return Settings.NormalizeLanguage(value);
        }

        private void PushAutoStart()
        {
            AutoStartStatus status = AutoStartManager.Query();

            _form.Bridge.Send(WebBridge.Msg("autostart",
                "enabled", status.Enabled,
                "method", status.Method.ToString(),
                "where", status.Where ?? "",
                "target", status.Target ?? "",
                "stale", status.Stale,
                "problem", status.Problem ?? "",
                "text", status.Text(),
                "exe", AutoStartManager.ExePath,
                // «включать обход при старте» — отдельная настройка, не путать с автозапуском
                "protectAtStart", _settings.AutoStart));
        }

        /// <summary>
        /// Включение/выключение автозапуска.
        ///
        /// Задача планировщика требует прав, а GUI работает asInvoker (AGENTS.md:
        /// повышение — только на операцию). Поэтому создание задачи идёт отдельным
        /// короткоживущим процессом, а сам интерфейс права не получает.
        /// </summary>
        private void SetAutoStart(bool want)
        {
            AutoStartResult result = want
                ? AutoStartManager.Enable(true)
                : AutoStartManager.Disable();

            if (result.NeedsElevation && !Elevation.IsElevated)
            {
                string question = want
                    ? "Автозапуск без запроса UAC возможен только через планировщик заданий, " +
                      "а для его создания нужны права администратора.\r\n\r\n" +
                      "Повысить права на эту операцию?\r\n\r\n" +
                      "«Нет» — автозапуск через реестр: без прав, но Windows будет " +
                      "спрашивать UAC при каждом включении обхода."
                    : "Чтобы убрать задачу планировщика, нужны права администратора.\r\n\r\n" +
                      "Повысить права на эту операцию?";

                DialogResult answer = MessageBox.Show(question, AppInfo.Name,
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question);

                if (answer == DialogResult.Yes)
                {
                    int code = Elevation.RunElevatedOperation(
                        "--autostart " + (want ? "enable" : "disable"));

                    result = new AutoStartResult
                    {
                        Ok = code == 0,
                        Error = code == 0 ? "" : "повышенная операция: код " + code,
                        Status = AutoStartManager.Query()
                    };

                    if (result.Ok) result.Status = AutoStartManager.Query();
                }
                else if (want)
                {
                    // отказ от прав — не отказ от автозапуска: ставим через реестр
                    result = AutoStartManager.Enable(false);
                }
                else
                {
                    result = new AutoStartResult
                    {
                        Ok = false,
                        Error = "без прав администратора задачу не удалить",
                        Status = AutoStartManager.Query()
                    };
                }
            }

            if (result.Ok) Log.Info("APP", "автозапуск: " + result.Status.Text());
            else Log.Warn("APP", "автозапуск не изменён: " + result.Text());

            PushAutoStart();
        }

        private void PushPresets()
        {
            List<object> items = new List<object>();
            ProcessPreset active = _presets.Active;

            foreach (ProcessPreset preset in _presets.Presets)
            {
                List<object> processes = new List<object>();
                foreach (string p in preset.Processes) processes.Add(p);

                items.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "id", preset.Id },
                    { "name", preset.Name },
                    { "processes", processes },
                    { "strategy", preset.Strategy ?? "" },
                    { "gameFilter", preset.GameFilter ?? "" },
                    { "enabled", preset.Enabled },
                    { "changes", preset.ChangesSomething },
                    { "active", active != null && string.Equals(active.Id, preset.Id, StringComparison.OrdinalIgnoreCase) },
                    { "running", ProcessPresets.IsRunning(preset.Processes.Count > 0 ? preset.Processes[0] : "") }
                });
            }

            _form.Bridge.Send(WebBridge.Msg("presets",
                "items", items,
                "enabled", _settings.ProcessPresets,
                "active", active == null ? "" : active.Name,
                "file", ProcessPresets.FilePath));
        }

        /// <summary>
        /// Расширенный отчёт: то же, что обычный архив, плюс preflight, состояние
        /// hosts, полные аргументы всех стратегий, снимок сети и пофайловый
        /// список движка. Для случая «работать не хочет, а почему — непонятно».
        /// </summary>
        private void RunBundleDeepUi(CancellationToken token)
        {
            // Расширенный отчёт включает глубокий замер — он имеет смысл только
            // при выключенном обходе. Обход гасит RunDiag(engineStop: true).
            BundleResult result = DiagnosticBundle.Create(
                DiagnosticBundle.DefaultDirectory(), _settings, _zapret.Strategies,
                DeepReportOptions.Extended(line => _form.Bridge.Send(
                    WebBridge.Msg("diag.bundleProgress", "line", line))));

            if (!result.Ok)
            {
                _form.Bridge.Send(WebBridge.Msg("diag.bundle",
                    "ok", false, "error", result.Error ?? "неизвестная ошибка"));
                return;
            }

            Log.Info("DIAG", "расширенный отчёт: " + result.Entries.Count + " файлов, " + result.SizeText());

            _form.Bridge.Send(WebBridge.Msg("diag.bundle",
                "ok", true,
                "path", result.Path,
                "size", result.SizeText(),
                "entries", result.Entries,
                "folder", DiagnosticBundle.DefaultDirectory(),
                "deep", true));
        }

        private void RunSystemChecksUi(CancellationToken token)
        {
            List<CheckResult> results = SystemChecks.RunAll();

            if (DiagCancelled(token, "diag.system", "отменено"))
                return;

            List<object> items = new List<object>();
            int problems = 0, warnings = 0;

            foreach (CheckResult r in results)
            {
                if (r.Status == CheckStatus.Fail) problems++;
                else if (r.Status == CheckStatus.Warn) warnings++;

                items.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "name", r.Name },
                    { "status", r.Status.ToString() },
                    { "detail", r.Detail ?? "" },
                    { "advice", r.Advice ?? "" }
                });
            }

            string summary;
            if (problems == 0 && warnings == 0) summary = "всё в порядке — " + results.Count + " проверок пройдено";
            else if (problems == 0) summary = "предупреждений: " + warnings;
            else summary = "проблем: " + problems + ", предупреждений: " + warnings;

            _form.Bridge.Send(WebBridge.Msg("diag.system",
                "items", items,
                "problems", (long)problems,
                "warnings", (long)warnings,
                "summary", summary));
        }

        private void RunProbeUi(CancellationToken token)
        {
            DiagProgress("замеряю, что доступно без обхода…");

            ConnectivityProbe probe = new ConnectivityProbe();
            Baseline.Snapshot snapshot = Baseline.Measure(probe, 10, false, token);

            if (DiagCancelled(token, "diag.probe", "отменено"))
                return;

            List<object> items = new List<object>();
            foreach (ProbeTarget target in ConnectivityProbe.DefaultTargets())
            {
                bool blocked = snapshot.Blocked.Contains(target.Name);
                bool working = snapshot.Working.Contains(target.Name);
                if (!blocked && !working) continue;

                // Обрезка — отдельная причина: сервер ответил, страница не
                // догрузилась. Без этой строки человек видит «не работает» и
                // меняет стратегию, хотя проблема в объёме ответа.
                bool truncated = snapshot.Truncated.Contains(target.Name);

                items.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "name", target.Name },
                    { "url", target.Url },
                    { "ok", working },
                    { "engine", target.Engine },
                    { "detail", truncated
                        ? "ответ обрезан"
                        : (target.Engine == "proxy" && blocked ? "нужен прокси" : "") }
                });
            }

            List<string> proxyOnly = snapshot.ProxyOnly();
            string summary = "работает " + snapshot.Working.Count + " из " + snapshot.Total +
                             ", заблокировано " + snapshot.Blocked.Count + " · сеть " + snapshot.Network;
            if (snapshot.Truncated.Count > 0)
                summary += " · ответ обрезан: " + string.Join(", ", snapshot.Truncated.ToArray());
            if (proxyOnly.Count > 0)
                summary += " · zapret'ом не лечится: " + string.Join(", ", proxyOnly.ToArray());

            _form.Bridge.Send(WebBridge.Msg("diag.probe", "items", items, "summary", summary));
        }

        /// <summary>
        /// Проверка DNS на подмену: системный ответ против DoH.
        ///
        /// Показываем оба ответа рядом, а не только вердикт: человек, который
        /// видит «системный 0.0.0.0, DoH 140.82.121.4», понимает причину
        /// сразу, а «подмена найдена» без чисел заставляет верить на слово.
        /// </summary>
        private void RunDnsCheckUi(CancellationToken token)
        {
            DiagProgress("сравниваю системный DNS с DoH…");

            DnsCheckReport report = DnsCheck.Run(DnsCheck.DefaultHosts(), 5000);

            if (DiagCancelled(token, "dns.check", "проверка остановлена"))
                return;

            List<object> items = new List<object>();

            foreach (DnsCheckRow row in report.Rows)
            {
                items.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "host", row.Host },
                    { "system", row.SystemText() },
                    { "doh", row.DohText() },
                    { "verdict", row.Verdict },
                    { "detail", row.Detail }
                });
            }

            string summary = report.Summary();

            _form.Bridge.Send(WebBridge.Msg("dns.check",
                "items", items,
                "summary", summary,
                "problem", report.ProblemCount > 0 || !report.DohWorks,
                "dohServer", report.DohServer,
                "dohWorks", report.DohWorks));

            Log.Info("DNS", summary);
        }

        private void RunTcp16Ui(int count, CancellationToken token)
        {
            string path = System.IO.Path.Combine(Paths.BaseDir, "assets", "diag", "tcp16.json");
            List<Tcp16Target> targets = Tcp16Test.LoadTargets(path);

            string source = "assets\\diag\\tcp16.json";
            if (targets.Count == 0)
            {
                targets = Tcp16Test.BuiltinTargets();
                source = "встроенный список";
            }

            // разные провайдеры, а не первые N подряд
            List<Tcp16Target> picked = new List<Tcp16Target>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (Tcp16Target t in targets)
            {
                if (!seen.Add(t.Provider)) continue;
                picked.Add(t);
                if (picked.Count >= Math.Max(1, count)) break;
            }

            List<Tcp16Result> results = Tcp16Test.ProbeAll(picked, 6000, 4);

            if (DiagCancelled(token, "diag.tcp16", "отменено"))
                return;

            List<object> items = new List<object>();
            foreach (Tcp16Result r in results)
            {
                items.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "provider", r.Provider },
                    { "ip", r.Ip },
                    { "port", (long)r.Port },
                    { "bytes", (long)r.BytesSent },
                    { "survived", r.Survived },
                    { "blocked", r.LooksBlocked },
                    { "detail", r.Detail ?? "" }
                });
            }

            _form.Bridge.Send(WebBridge.Msg("diag.tcp16",
                "items", items,
                "verdict", Tcp16Test.Verdict(results) + " · источник: " + source));
        }

        /// <summary>
        /// Проверка сниффером: видит ли WinDivert трафик вообще.
        ///
        /// Это ответ на самый частый вопрос «движок запущен, аргументы есть, а
        /// ничего не работает». Если пакеты видны и TLS разбирается — виновата
        /// стратегия; если не видны — виноват драйвер/сеть, и перебирать
        /// двадцать две стратегии бессмысленно.
        /// </summary>
        private void RunNetCapUi(int seconds, CancellationToken token)
        {
            DiagProgress("слушаю TCP/443 " + seconds + " с — откройте youtube в браузере…");

            SniffResult result = TrafficSniffer.Run(seconds, token);

            List<object> snis = new List<object>();
            foreach (string s in result.Snis) snis.Add(s);

            // в лог — обязательно: без этого в архив поддержки попадает только
            // «проверка начата», и понять, видел ли драйвер трафик, невозможно
            if (result.Ok)
                Log.Info("DIAG", "сниффер: " + result.Summary() +
                                 (result.Snis.Count > 0 ? " | SNI: " + string.Join(", ", result.Snis.ToArray()) : ""));
            else
                Log.Warn("DIAG", "сниффер: " + result.Error);

            _form.Bridge.Send(WebBridge.Msg("diag.netcap",
                "ok", result.Ok,
                "error", result.Error ?? "",
                "summary", result.Summary(),
                "verdict", result.Verdict(),
                "total", (long)result.Total,
                "tls", (long)result.Tls,
                "snis", snis));
        }

        private void RunDeepUi(CancellationToken token)
        {
            Baseline.Snapshot baseline = Baseline.Load();
            if (baseline == null)
            {
                _form.Bridge.Send(WebBridge.Msg("error",
                    "message", "Сначала выполните «Проверить сеть»", "action", "deep"));
                return;
            }

            DeepProbe probe = new DeepProbe();

            List<string> hosts = new List<string>();
            foreach (ProbeTarget t in ConnectivityProbe.DefaultTargets())
                if (baseline.Blocked.Contains(t.Name)) hosts.Add(new Uri(t.Url).Host);
            probe.LearnStubIps(hosts);

            List<object> items = new List<object>();
            Dictionary<BlockKind, List<string>> byKind = new Dictionary<BlockKind, List<string>>();

            foreach (ProbeTarget target in ConnectivityProbe.DefaultTargets())
            {
                bool blocked = baseline.Blocked.Contains(target.Name);
                if (!blocked) continue;

                // между целями — проверяем отмену: одна классификация до 8 секунд
                if (token.IsCancellationRequested)
                {
                    DiagCancelled(token, "diag.deep", "отменено");
                    return;
                }

                string host = new Uri(target.Url).Host;
                string detail;
                BlockKind kind = probe.Classify(host, 8, out detail);

                items.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "name", target.Name },
                    { "kind", BlockKindText.Short(kind) },
                    { "russian", BlockKindText.Russian(kind) },
                    { "ok", BlockKindText.IsOk(kind) },
                    { "detail", detail ?? "" }
                });

                List<string> list;
                if (!byKind.TryGetValue(kind, out list)) { list = new List<string>(); byKind[kind] = list; }
                list.Add(target.Name);
            }

            List<object> advice = new List<object>();
            foreach (KeyValuePair<BlockKind, List<string>> kv in byKind)
            {
                if (BlockKindText.IsOk(kv.Key)) continue;

                List<object> suggest = new List<object>();
                foreach (string s in BlockKindText.Suggest(kv.Key)) suggest.Add(s);

                List<object> targets = new List<object>();
                foreach (string t in kv.Value) targets.Add(t);

                advice.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "kind", BlockKindText.Short(kv.Key) },
                    { "russian", BlockKindText.Russian(kv.Key) + ": " + string.Join(", ", kv.Value.ToArray()) },
                    { "suggest", suggest }
                });
            }

            _form.Bridge.Send(WebBridge.Msg("diag.deep", "items", items, "advice", advice));
        }

        /// <summary>
        /// Завершить подбор стратегий с объяснением.
        ///
        /// Раньше при любом раннем выходе кнопка оставалась в состоянии «…»
        /// навсегда: экран ждал `diag.test`, а его никто не отправлял. Пользователь
        /// видел «не стартует» и не знал, что на самом деле сработала блокировка.
        /// </summary>
        private void AbortTest(string reason)
        {
            Log.Warn("DIAG", "подбор стратегий отменён: " + reason);

            _form.Bridge.Send(WebBridge.Msg("diag.test",
                "items", new List<object>(),
                "summary", reason));
        }

        private void RunTestUi(List<string> selectedIds, int count, string engineOverride, CancellationToken token)
        {
            // Подбор стратегий запускает winws для каждой стратегии — без прав
            // это падало сырым Win32Exception, и выглядело как «подбор сломан».
            if (!EnsureElevation())
            {
                AbortTest("нужны права администратора");
                return;
            }

            // Окружение проверяем без привязки к стратегии: перебирать будем разные
            if (!RunPreflight(null))
            {
                AbortTest("проверка готовности нашла проблемы — см. список на главной");
                return;
            }

            Baseline.Snapshot baseline = Baseline.Load();

            // Чем мерить сейчас. Если снапшот мерили другим набором целей
            // (например, человек включил «свои домены» после прошлого замера),
            // старый снапшот не годится: он говорит про youtube, а перебор
            // будет проверять свои домены — и сравнение соврёт.
            List<ProbeTarget> targets = ProbeTargets.ForSettings();

            bool stale = baseline != null && !Baseline.MatchesTargets(baseline, targets);

            if (stale)
            {
                Log.Info("DIAG", "базовая линия от другого набора целей — замеряю заново");
                baseline = null;
            }

            // Замера нет или он пуст — не отфутболиваем человека «сначала нажмите
            // Проверить сеть», а замеряем сами. Пустой бывает и после hosts-правок:
            // сайт «открывается» через захардкоженный IP, значит «ничего не
            // заблокировано», и подбор отменялся ни с того ни с сего.
            if (baseline == null || baseline.Blocked.Count == 0)
            {
                // Обход уже выключен RunDiag(engineStop: true), но если проверку
                // запустили из другого места — гасим сами.
                if (_zapret.State == ProtectionState.Running || _zapret.State == ProtectionState.Starting)
                {
                    DiagProgress("останавливаю обход для замера…");

                    _zapret.Stop();
                    Thread.Sleep(1200);
                }

                DiagProgress("замеряю, что заблокировано (это ~20–40 с)…");

                baseline = Baseline.Measure(new ConnectivityProbe(), 10, true, token, targets);
            }

            if (token.IsCancellationRequested)
            {
                AbortTest("отменено");
                return;
            }

            if (baseline == null || baseline.Blocked.Count == 0)
            {
                AbortTest("ничего не заблокировано — похоже, обход не нужен или уже работает");
                return;
            }

            _zapret.EnsureStrategies();

            // Перебираем стратегии выбранного движка: у v2 другой exe и lua,
            // стратегии v1 под ним просто не запустятся.
            //
            // Через StrategyEngineFor, а не сырой EngineKind: у «своего»
            // движка (own) стратегии лежат под engine="v1", и ByEngine("own")
            // возвращал пусто — перебор отказывал «для движка own нет
            // стратегий», хотя они есть и именно этот движок их исполняет.
            //
            // engineOverride приходит из интерфейса: человек выбирает, каким
            // движком подбирать, не меняя основной выбор в настройках.
            string requested = string.IsNullOrEmpty(engineOverride)
                ? _settings.EngineKind
                : engineOverride;

            string engine = StrategyEngine(requested);

            // Движок мог быть выбран, но не установлен: v2 требует winws2.exe,
            // и без него каждая стратегия «не запустилась». Честнее сказать
            // это сразу, чем показывать таблицу из нулей.
            if (string.Equals(engine, "v2", StringComparison.OrdinalIgnoreCase) && !_zapret.Engine.HasV2)
            {
                AbortTest("движок zapret 2 (winws2.exe) не установлен — обновите движок на главной");
                return;
            }

            // Выбор галочками: проверяем ровно отмеченные (свои первыми, как
            // в SweepOrder). Без выбора — прежний лимит count (0 = все).
            List<Strategy> ordered;

            if (selectedIds != null)
            {
                if (selectedIds.Count == 0)
                {
                    AbortTest("не выбраны стратегии для проверки");
                    return;
                }

                ordered = _zapret.SweepSelection(engine, selectedIds);

                if (ordered.Count == 0)
                {
                    AbortTest("выбранные стратегии не найдены для движка " + engine);
                    return;
                }
            }
            else
            {
                // Порядок: СНАЧАЛА свои, потом остальные (см. SweepOrder).
                // count <= 0 — «все»: молча проверить 22 из 141 значит соврать
                // про результат.
                ordered = _zapret.SweepOrder(engine, count);
            }

            List<string> ids = new List<string>();

            foreach (Strategy s in ordered) ids.Add(s.Id);

            if (ids.Count == 0)
            {
                AbortTest("для движка " + engine + " нет стратегий");
                return;
            }

            List<Strategy> all = _zapret.Strategies.ByEngine(engine);

            int totalAvailable = all.Count;
            int customAvailable = 0;
            foreach (Strategy s in all) if (s.Custom) customAvailable++;

            int customSelected = 0;
            foreach (Strategy s in ordered) if (s.Custom) customSelected++;

            StrategyTester tester = new StrategyTester(_zapret, new ConnectivityProbe());

            // Прогресс с числами: человек должен видеть, что идёт 3 из 12 и сколько
            // уже прошло, а не «крутится что-то непонятное пять минут».
            System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();

            tester.StrategyStarted += (index, total, name) =>
                _form.Bridge.Send(WebBridge.Msg("diag.progress",
                    "line", "проверяю " + name,
                    "index", (long)index,
                    "total", (long)total,
                    "elapsedSec", (long)watch.Elapsed.TotalSeconds,
                    "done", false));

            tester.Progress += line => _form.Bridge.Send(WebBridge.Msg("diag.progress",
                "line", line,
                "elapsedSec", (long)watch.Elapsed.TotalSeconds,
                "done", false));

            List<StrategyScore> scores = tester.Run(ids, baseline, 5, 8, token);

            // ---- подтверждение победителя
            //
            // Основной перебор проверяет каждую стратегию один раз: этого хватает,
            // чтобы отсеять нерабочие. Но победителя человек поставит себе и будет
            // с ним жить, поэтому его проверяем отдельно — три независимых захода,
            // нужно два. Один заход может пройти случайно (DPI не успел, драйвер не
            // встал, маршрут дёрнулся), и тогда через минуту «проверенная» стратегия
            // перестаёт работать, а виноватой выглядит программа.
            //
            // Подтверждаем только полный проход: если победитель пробил не все цели,
            // повторять нечего — ответ уже «не всё работает».
            if (!token.IsCancellationRequested && scores.Count > 0 && scores[0].Rate >= 1.0)
            {
                _form.Bridge.Send(WebBridge.Msg("diag.progress",
                    "line", "подтверждаю лучшую: 3 захода",
                    "elapsedSec", (long)watch.Elapsed.TotalSeconds,
                    "done", false));

                List<ProbeTarget> confirmTargets = baseline != null ? baseline.BlockedTargets()
                                                                    : ConnectivityProbe.DefaultTargets();

                tester.Confirm(scores[0], confirmTargets, 5, 8, 3, 2, token);
            }

            // Снимок скана — чтобы результат был виден у выбора стратегии,
            // а не только здесь. Человек выбирает стратегию на главной, и
            // «проверена, 6/6, счёт 98» должно быть рядом с ней.
            if (scores.Count > 0 && !token.IsCancellationRequested)
                ScanResults.Save(scores, baseline.Network);

            // ---- те же результаты — в память автопилота
            //
            // Раньше скан писал только last-scan.json, то есть снимок для
            // интерфейса, а ScoreStore узнавал о стратегии лишь через 20 минут,
            // когда автопилот проверял её сам. Снаружи это выглядело так:
            // человек прогнал скан, увидел «0/6, счёт 20», включил авторежим —
            // и автопилот поставил именно эту стратегию, потому что в его
            // памяти о ней не было ничего. Две памяти об одном и том же не
            // имеют права расходиться.
            //
            // Сеть сверяем ДО и ПОСЛЕ: за перебор 141 стратегии человек мог
            // переключиться с Wi-Fi на мобильный, и тогда часть результатов
            // относится к другой сети. Правило проекта: «сеть сменилась во
            // время пробы — пробу выбросить».
            string netAfter = NetworkFingerprint.Hash();

            if (scores.Count > 0)
            {
                if (ScoreStore.ShouldRecord(baseline.Network, netAfter, token.IsCancellationRequested))
                {
                    List<ScoreInput> batch = new List<ScoreInput>(scores.Count);

                    foreach (StrategyScore s in scores) batch.Add(ToScoreInput(s, netAfter));

                    _scores.RegisterBatch(batch);

                    Log.Info("DIAG", "результаты скана записаны в статистику: " +
                                     batch.Count + " стратегий, сеть " + netAfter);
                }
                else
                {
                    Log.Info("DIAG", "результаты скана не записаны: " +
                        (token.IsCancellationRequested
                            ? "скан отменён"
                            : "сеть сменилась (" + baseline.Network + " -> " + netAfter + ")"));
                }
            }

            bool cancelled = token.IsCancellationRequested;

            _form.Bridge.Send(WebBridge.Msg("diag.progress",
                "line", cancelled ? "отменено" : "готово",
                "elapsedSec", (long)watch.Elapsed.TotalSeconds, "done", true));

            List<object> items = new List<object>();
            foreach (StrategyScore s in scores)
            {
                List<object> failed = new List<object>();
                foreach (string f in s.Failed) failed.Add(f);

                items.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "id", s.Id },
                    { "name", s.Name },
                    { "okCount", (long)s.OkCount },
                    { "total", (long)s.Total },
                    { "avgMs", (long)s.AvgMs },
                    { "score", (long)s.Score },
                    { "breakdown", s.Breakdown() },
                    { "failed", failed },
                    // почему не пробило: «таймаут ×4», «DNS», «TLS»…
                    { "reasons", s.ProbeReasons ?? "" },
                    { "error", s.Error ?? "" },
                    // подтверждение победителя: «2 из 3». 0 — не подтверждали.
                    { "confirmRounds", (long)s.ConfirmRounds },
                    { "confirmRequired", (long)s.ConfirmRequired },
                    { "confirmTotal", (long)s.ConfirmTotal }
                });
            }

            string summary;
            if (cancelled) summary = "отменено — проверено " + scores.Count + " стратегий";
            else if (scores.Count == 0) summary = "ничего не проверено";
            else
            {
                summary = "проверено " + scores.Count + " стратегий против " + baseline.Blocked.Count + " целей";

                // Если проверили не всё — говорим прямо. Иначе «проверено 22»
                // читается как «проверено всё», и человек делает вывод о
                // стратегиях, которых даже не запускали.
                if (scores.Count < totalAvailable)
                    summary += " (проверено " + scores.Count + " из " + totalAvailable + " доступных)";

                if (customAvailable > 0 && customSelected > 0)
                    summary += ". Своих в выборке: " + customSelected + " из " + customAvailable;
            }

            // Если ни одна стратегия не дала ни одной успешной пробы — это не
            // «нет подходящей», а «движок не влияет на трафик вообще». Говорим
            // прямо, иначе человек бесконечно перебирает и злится.
            if (!cancelled && scores.Count > 0 && AllZero(scores))
                summary += ". Ни одна стратегия не пробила ни одной цели — дело не в стратегиях: " +
                           "движок не перехватывает трафик или сеть блокирует иначе";

            _form.Bridge.Send(WebBridge.Msg("diag.test",
                "items", items,
                "summary", summary,
                "cancelled", cancelled));
        }

        private static bool AllZero(List<StrategyScore> scores)
        {
            foreach (StrategyScore s in scores)
                if (s.OkCount > 0) return false;
            return true;
        }

        /// <summary>
        /// Результат скана в вид, который понимает хранилище статистики.
        ///
        /// Сеть берём ту, что замерена ПОСЛЕ скана: писать результаты в сеть,
        /// на которой они не проверялись, — хуже, чем не писать вовсе.
        /// </summary>
        private static ScoreInput ToScoreInput(StrategyScore s, string network)
        {
            return new ScoreInput
            {
                StrategyId = s.Id,
                Network = network ?? "",
                OkCount = s.OkCount,
                Total = s.Total,
                Score = s.Score,
                AvgMs = s.AvgMs,
                Error = s.Error ?? "",
                Reasons = s.ProbeReasons ?? ""
            };
        }

        /// <summary>
        /// Отладочный прогон одной стратегии с `--debug=1`.
        ///
        /// Когда «движок запущен, а не работает», остаётся ровно один вопрос:
        /// применяет ли winws свои правила к нашим соединениям. Здесь мы его
        /// спрашиваем напрямую и показываем ответ как есть.
        /// </summary>
        private void RunExplainUi(string strategyId, int seconds, CancellationToken token)
        {
            if (!EnsureElevation())
            {
                _form.Bridge.Send(WebBridge.Msg("diag.explain",
                    "ok", false,
                    "error", "нужны права администратора: без них winws не запускается",
                    "engine", new List<object>(),
                    "probes", new List<object>()));
                return;
            }

            DiagProgress("запускаю стратегию с отладкой winws…");

            DebugRunResult result = StrategyDebugger.Run(_zapret, strategyId, seconds, token);

            // В лог — целиком: это то, что человек пришлёт в поддержку.
            if (result.Engine.Count > 0)
            {
                Log.Info("DIAG", "отладка " + strategyId + ": строк от winws " + result.Engine.Count);

                foreach (string line in result.Engine)
                    Log.Info("WINWS", line);
            }
            else
            {
                Log.Warn("DIAG", "отладка " + strategyId + ": winws не сказал ни слова");
            }

            // Пробы и шаги — тоже в лог: без них архив отвечает «0/4» и молчит
            foreach (string p in result.Probes) Log.Info("DIAG", "проба " + p);

            List<object> engine = new List<object>();
            foreach (string line in result.Engine) engine.Add(line);

            List<object> probes = new List<object>();
            foreach (string line in result.Probes) probes.Add(line);

            List<object> stages = new List<object>();
            foreach (TargetStage s in result.Stages)
            {
                stages.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "name", s.Name },
                    { "dns", s.Dns ?? "" },
                    { "tcp", s.Tcp ?? "" },
                    { "tls", s.Tls ?? "" },
                    { "verdict", s.Verdict() },
                    { "dnsOk", s.DnsOk },
                    { "tcpOk", s.TcpOk },
                    { "tlsOk", s.TlsOk },
                    { "note", s.SubstitutionNote ?? "" }
                });
            }

            List<object> stagesBefore = new List<object>();
            foreach (TargetStage s in result.StagesBefore)
            {
                stagesBefore.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "name", s.Name },
                    { "verdict", s.Verdict() },
                    { "tlsOk", s.TlsOk }
                });
            }

            _form.Bridge.Send(WebBridge.Msg("diag.explain",
                "ok", result.Ok,
                "error", result.Error ?? "",
                "id", strategyId,
                "name", result.StrategyName ?? "",
                "okCount", (long)result.OkCount,
                "total", (long)result.Total,
                "engine", engine,
                "probes", probes,
                "stages", stages,
                "stagesBefore", stagesBefore,
                "file", result.FileName ?? ""));
        }

        // --------------------------------------------------------------- control

        /// <summary>
        /// Единая точка «нужны права на запуск движка».
        ///
        /// Раньше проверка была только в кнопке питания: подбор стратегий и
        /// автопилот просто пытались стартовать winws и получали сырое
        /// «Запрошенная операция требует повышения» в лог. Пользователь видел
        /// «подбор не работает» и не понимал причины.
        ///
        /// Теперь без модального окна: на главной всегда висит баннер «нет прав»
        /// с кнопкой перезапуска, а мы лишь подсвечиваем его и пишем в трей.
        /// Модалка на каждое нажатие — это то самое раздражение, из-за которого
        /// люди перестают читать предупреждения.
        ///
        /// Возвращает true, если права есть.
        /// </summary>
        private bool EnsureElevation()
        {
            if (Elevation.IsElevated) return true;

            Log.Warn("APP", "действие требует прав администратора");

            _form.Bridge.Send(WebBridge.Msg("needs.elevation"));

            _tray.Notify(AppInfo.Name,
                "Нужны права администратора. На главной есть кнопка «Перезапустить от админа»",
                ToolTipIcon.Warning);

            return false;
        }

        /// <summary>
        /// Быстрая проверка готовности перед запуском движка. Возвращает false,
        /// если есть блокеры. Список уходит в интерфейс — человек должен видеть,
        /// чего именно не хватает, а не «не удалось запустить».
        /// </summary>
        private bool RunPreflight(string strategyId)
        {
            if (!string.IsNullOrEmpty(strategyId)) _zapret.EnsureStrategies();
            List<PreflightProblem> problems = Preflight.Run(
                _zapret.Engine, _zapret.Strategies, strategyId,
                _settings.GameFilter, KindOf(_settings.EngineKind) == EngineKind.V2 ? EngineKind.V2 : EngineKind.V1);

            List<object> items = new List<object>();

            foreach (PreflightProblem p in problems)
            {
                items.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "level", p.Level == PreflightLevel.Blocker ? "blocker" : "warning" },
                    { "title", p.Title ?? "" },
                    { "hint", p.Hint ?? "" }
                });

                Log.Warn("CHECK", p.Level + ": " + p.Text());
            }

            _form.Bridge.Send(WebBridge.Msg("preflight",
                "items", items,
                "blockers", (long)CountBlockers(problems),
                "summary", Preflight.Summary(problems)));

            return !Preflight.HasBlockers(problems);
        }

        private static int CountBlockers(List<PreflightProblem> problems)
        {
            int count = 0;
            foreach (PreflightProblem p in problems)
                if (p.Level == PreflightLevel.Blocker) count++;
            return count;
        }

        /// <summary>Включить/выключить обход. Выполняется в фоне: старт winws не быстрый.</summary>
        private void ToggleProtection()
        {
            if (Volatile.Read(ref _selectionBusy) != 0) return;
            ProtectionState state = _zapret.State;
            bool ownRunning = OwnEngineRunning();

            if (state == ProtectionState.Starting || state == ProtectionState.Stopping)
            {
                Log.Debug("WINWS", "переключение проигнорировано: идёт переход");
                return;
            }

            // Включение требует прав администратора: winws.exe и WinDivert без них не стартуют.
            if (state != ProtectionState.Running && !ownRunning && !EnsureElevation()) return;

            bool own = KindOf(_settings.EngineKind) == EngineKind.Own;

            ChangeSelection("power-toggle", () =>
            {
                if (ServiceRunningCached()) return;
                if (state == ProtectionState.Running)
                {
                    _zapret.Stop();
                    return;
                }

                // Свой движок гасим отдельно: у него свой цикл и своё владение
                // драйвером, и Stop() от winws его не тронет.
                if (ownRunning)
                {
                    StopOwnEngineNow();
                    PushState();
                    return;
                }

                // Проверка готовности ДО запуска: 200 мс вместо тихого «не сработало».
                // Для своего движка набор проверок другой: winws ему не нужен,
                // а фейки он генерирует сам — проверять нечего, кроме драйвера.
                if (own)
                {
                    if (!_zapret.Engine.IsAvailable(EngineKind.Own))
                    {
                        string reason = _zapret.Engine.UnavailableReason(EngineKind.Own);

                        Log.Warn("OWN", "включение отменено: " + reason);
                        _tray.Notify(AppInfo.Name, "Обход не включён: " + reason, ToolTipIcon.Warning);

                        PushState();
                        return;
                    }
                }
                else if (!RunPreflight(_settings.StrategyId))
                {
                    Log.Warn("WINWS", "включение отменено: проверка готовности нашла проблемы");
                    _tray.Notify(AppInfo.Name, "Обход не запущен: см. список проблем на главной",
                        ToolTipIcon.Warning);
                    return;
                }

                string error = StartEngine(_settings.StrategyId);
                if (error != null)
                {
                    Log.Error("WINWS", "не удалось включить: " + error);
                    _tray.Notify(AppInfo.Name, error, ToolTipIcon.Error);
                }

                PushState();
            });
        }

        // ------------------------------------------------------------------ state

        // Захватываем до постановки работы в очередь, чтобы повторный клик
        // не запустил второй цикл остановки и запуска поверх первого.
        private void ChangeSelection(string operation, Action change)
        {
            if (_installingUpdate)
            {
                _form.Bridge.Send(WebBridge.Msg("notice", "text", "Дождитесь окончания обновления."));
                PushState();
                return;
            }
            if (Interlocked.CompareExchange(ref _selectionBusy, 1, 0) != 0) { PushState(); return; }
            RunInBackground(operation, () =>
            {
                try { if (!_exiting) { PushState(); change(); } }
                finally
                {
                    Interlocked.Exchange(ref _selectionBusy, 0);
                    if (!_exiting) PushState();
                }
            });
        }

        private string SelectionProblem(Strategy strategy, string kind)
        {
            if (strategy == null) return "Стратегия отсутствует в каталоге. Выберите другую.";
            if (kind == "own" && strategy.Engine == "v1")
            {
                var compat = Zapret.Own.WinwsCompat.Parse(strategy, _zapret.Engine.BuildPlaceholders(_settings.GameFilter));
                return compat.Ok ? null : "Свой движок не поддерживает стратегию: " + compat.Summary();
            }
            if (strategy.Engine == StrategyEngine(kind)) return null;
            if (kind != "v2" || strategy.Engine != "v1") return "Стратегия несовместима с выбранным движком.";
            var args = strategy.BuildArguments(_zapret.Engine.BuildPlaceholders(_settings.GameFilter));
            var converted = V2Converter.Convert(args, V2Converter.LoadBlobs(_zapret.Engine.LuaDir), strategy.Name, _zapret.Engine.LuaDir);
            return converted.Ok ? null : converted.Reason;
        }

        /// <summary>
        /// Перезапуск обхода на выбранной стратегии. Вызывается при смене
        /// стратегии, если включена настройка «переподключать».
        /// </summary>
        private void ReconnectWithStrategy(string strategyId)
        {
            Log.Info("WINWS", "переподключение на стратегию " + strategyId);

            try
            {
                StopOwnEngineNow();
                _zapret.Stop();
                if (_shutdown.Token.WaitHandle.WaitOne(1500)) return;

                if (KindOf(_settings.EngineKind) != EngineKind.Own && !RunPreflight(strategyId)) return;

                string error = StartEngine(strategyId);
                if (error != null)
                {
                    _form.Bridge.Send(WebBridge.Msg("error", "action", "strategy-switch", "message", error));
                    Log.Error("WINWS", "переподключение не удалось: " + error);
                    _tray.Notify(AppInfo.Name, error, ToolTipIcon.Error);
                }
            }
            catch (Exception ex)
            {
                Log.Exception("WINWS", "переподключение", ex);
                throw;
            }

            PushState();
        }

        /// <summary>Сохранённая стратегия для конкретного движка.</summary>
        private string SavedStrategy(string engineKind)
        {
            return string.Equals(engineKind, "v2", StringComparison.OrdinalIgnoreCase)
                ? _settings.StrategyIdV2
                : _settings.StrategyIdV1;
        }

        /// <summary>
        /// Движок по строке из настроек. Строка, а не enum, потому что значение
        /// лежит в settings.json и переживает обновления: незнакомое значение
        /// должно вести себя как v1, а не падать.
        /// </summary>
        private static EngineKind KindOf(string kind)
        {
            if (string.Equals(kind, "v2", StringComparison.OrdinalIgnoreCase)) return EngineKind.V2;
            if (string.Equals(kind, "own", StringComparison.OrdinalIgnoreCase)) return EngineKind.Own;

            return EngineKind.V1;
        }

        /// <summary>
        /// Какой движок исполняет стратегии этого режима.
        ///
        /// Свой движок исполняет ТЕ ЖЕ стратегии, что zapret 1 (v2 написан на
        /// Lua и не исполним). Поэтому список стратегий у них общий, и слот
        /// запоминания тоже общий: переключение «zapret 1 ↔ свой» не должно
        /// менять выбранную стратегию — иначе сравнивать движки бессмысленно.
        /// </summary>
        private static string StrategyEngine(string kind)
        {
            return ZapretService.StrategyEngineFor(kind);
        }

        /// <summary>Запомнить выбор стратегии за движком.</summary>
        private void RememberStrategy(string engineKind, string id)
        {
            if (string.IsNullOrEmpty(id)) return;

            if (string.Equals(engineKind, "v2", StringComparison.OrdinalIgnoreCase))
                _settings.StrategyIdV2 = id;
            else
                _settings.StrategyIdV1 = id;
        }

        /// <summary>
        /// Та же стратегия для другого движка: flowseal.general-alt12 <->
        /// zapret2.general-alt12. Наборы почти совпадают по именам, поэтому при
        /// первом переключении человек получает не «первую из списка», а ту же
        /// самую стратегию на другом движке.
        /// </summary>
        private Strategy FindSameStrategyOtherEngine(string id, string engineKind)
        {
            if (string.IsNullOrEmpty(id)) return null;

            int dot = id.IndexOf('.');
            string suffix = dot >= 0 ? id.Substring(dot + 1) : id;

            foreach (Strategy s in _zapret.Strategies.ByEngine(engineKind))
            {
                int otherDot = s.Id.IndexOf('.');
                string otherSuffix = otherDot >= 0 ? s.Id.Substring(otherDot + 1) : s.Id;

                if (string.Equals(otherSuffix, suffix, StringComparison.OrdinalIgnoreCase)) return s;
            }

            return null;
        }

        private void SwitchEngine(string kind)
        {
            // Обход мог держать любой из двух исполнителей: winws или наш.
            bool wasRunning = _zapret.State == ProtectionState.Running ||
                              _zapret.State == ProtectionState.Starting ||
                              OwnEngineRunning();

            // Запоминаем ДО записи нового значения: от него зависит, меняется
            // ли вообще список стратегий (zapret 1 и «свой» — один и тот же).
            string previousKind = _settings.EngineKind;

            Log.Info("WINWS", "смена движка на " + kind + (wasRunning ? " (обход был включён)" : ""));

            // Проверяем, что движок вообще установлен. Раньше переключение
            // проходило молча, настройка сохранялась, и только потом выяснялось,
            // что нет lua или exe — уже в виде непонятной ошибки стратегии.
            EngineKind wanted = KindOf(kind);

            try { _zapret.Engine.Refresh(); } catch { }

            if (!_zapret.Engine.IsAvailable(wanted))
            {
                string reason = _zapret.Engine.Problem ?? _zapret.Engine.UnavailableReason(wanted);

                Log.Warn("WINWS", "движок " + kind + " недоступен: " + reason);
                _tray.Notify(AppInfo.Name, "Движок не переключён: " + reason, ToolTipIcon.Warning);

                // Раньше причина уходила только в трей, а список движков просто
                // возвращался к прежнему пункту — со стороны это выглядело как
                // «выбрал, а оно перекинуло на первый». Теперь причина на экране.
                _form.Bridge.Send(WebBridge.Msg("engine.result",
                    "ok", false,
                    "kind", kind,
                    "message", reason));

                PushState();
                PushStrategies();
                return;
            }

            // Выбор стратегии на каждый движок свой. Порядок: сохранённый слот
            // этого движка -> та же стратегия по имени -> первая из списка.
            //
            // Но главное правило здесь другое, и оно важнее порядка: если
            // списки стратегий у старого и нового движка СОВПАДАЮТ (zapret 1
            // и «свой» исполняют одни и те же стратегии), выбор трогать нельзя
            // вообще. Иначе получается «переключил движок — стратегия слетела
            // на первую», хотя человек ничего не менял. Меняется исполнитель,
            // а не правила.
            _zapret.EnsureStrategies();

            string fromList = StrategyEngine(previousKind);
            string toList = StrategyEngine(kind);

            Strategy candidate;

            if (string.Equals(fromList, toList, StringComparison.OrdinalIgnoreCase))
            {
                candidate = _zapret.Strategies.Find(_settings.StrategyId);
            }
            else
            {
                string remembered = SavedStrategy(kind);
                candidate = string.IsNullOrEmpty(remembered) ? null : _zapret.Strategies.Find(remembered);

                if (SelectionProblem(candidate, kind) != null)
                {
                    candidate = FindSameStrategyOtherEngine(_settings.StrategyId, toList);

                    if (candidate == null)
                    {
                        List<Strategy> pool = _zapret.Strategies.ByEngine(toList);
                        candidate = pool.Count > 0 ? pool[0] : null;
                    }
                }
            }

            string problem = SelectionProblem(candidate, kind);
            if (problem != null)
            {
                _form.Bridge.Send(WebBridge.Msg("engine.result", "ok", false, "kind", kind, "message", problem));
                return;
            }
            if (wasRunning)
            {
                StopOwnEngineNow();
                _zapret.Stop();
                if (_shutdown.Token.WaitHandle.WaitOne(1500)) return;
            }
            _settings.EngineKind = kind;
            _settings.StrategyId = candidate.Id;
            RememberStrategy(kind, candidate.Id);
            _settings.Save();
            _autoPilot.NoticeManualSelection(candidate.Id);
            if (ServiceRunningCached())
                _form.Bridge.Send(WebBridge.Msg("service.stale", "strategy", candidate.Name));

            string error = null;
            if (wasRunning)
            {
                error = StartEngine(_settings.StrategyId);

                if (error != null)
                {
                    Log.Error("WINWS", "движок " + kind + " не запустился: " + error);
                    _tray.Notify(AppInfo.Name, "Движок " + kind + ": " + error, ToolTipIcon.Error);
                }
                else
                {
                    _tray.Notify(AppInfo.Name, "Движок переключён: " + EngineTitle(kind), ToolTipIcon.Info);
                }
            }

            PushState();
            PushStrategies();

            _form.Bridge.Send(WebBridge.Msg("engine.result",
                "ok", error == null,
                "kind", kind,
                "message", error ?? ("Выбрано: " + EngineTitle(kind) + " · " + candidate.Name)));
        }

        /// <summary>Название движка для человека, а не код из настроек.</summary>
        private static string EngineTitle(string kind)
        {
            if (string.Equals(kind, "v2", StringComparison.OrdinalIgnoreCase)) return "zapret 2";
            if (string.Equals(kind, "own", StringComparison.OrdinalIgnoreCase)) return "свой движок";

            return "zapret 1";
        }

        /// <summary>
        /// Запустить обход выбранным движком. Возвращает null при успехе.
        ///
        /// Одна точка входа на два исполнителя: иначе кнопка питания, смена
        /// движка и автозапуск начнут расходиться в том, что именно они
        /// запускают — и «включилось, но не то» будет ловиться только руками.
        /// </summary>
        private string StartEngine(string strategyId)
        {
            // Один запуск за раз.
            //
            // В живом логе было два старта в одну миллисекунду: оба подняли
            // winws, второй получил «A copy of winws is already running with
            // the same filter» и вышел с кодом 1. Первый остался работать, но
            // второй успел записать ошибку — со стороны «обход не включился».
            // А хуже того, неудачная копия могла остаться висеть и держать
            // фильтр для всех следующих запусков.
            lock (_engineStartGate)
            {
                if (_engineStarting)
                {
                    Log.Warn("WINWS", "запуск уже идёт — повторный запрос отклонён");
                    return "Запуск уже выполняется.";
                }

                _engineStarting = true;
            }

            try
            {
                bool own = KindOf(_settings.EngineKind) == EngineKind.Own;

                // Пишем ЯВНО, кого запускаем. Раньше в логе было «старт V1 стратегии»
                // без указания, почему выбран winws, и разобраться, что настройка
                // движка потерялась, можно было только чтением кода.
                Log.Info("WINWS", "запуск обхода: движок " + _settings.EngineKind +
                                  " → " + (own ? "свой, без winws" : "winws"));

                if (_exiting) return "Приложение закрывается.";
                if (!own)
                {
                    // Эволюции ИИ хранятся в реестре, а не в файле каталога:
                    // без этого сохранённая автопилотом `ai.evolved.*` после
                    // перезапуска не нашлась бы при старте обхода.
                    try { _autoPilot.EnsureEvolvedStrategies(); } catch { }
                    return _zapret.Start(strategyId, null, null, KindOf(_settings.EngineKind));
                }

                return StartOwnWithStrategy(strategyId);
            }
            finally
            {
                lock (_engineStartGate) _engineStarting = false;
            }
        }

        private readonly object _engineStartGate = new object();
        private bool _engineStarting;

        /// <summary>
        /// Работает ли служба. Кэш на 2 секунды: PushState вызывается часто,
        /// а каждый Query() — это запуск cmd.exe, и без кэша интерфейс начнёт
        /// тормозить на ровном месте.
        /// </summary>
        private bool ServiceRunningCached()
        {
            lock (_serviceGate)
            {
                if (DateTime.UtcNow - _serviceCheckedAt < TimeSpan.FromSeconds(2))
                    return _serviceRunning;
                if (!_form.InvokeRequired)
                {
                    if (Interlocked.CompareExchange(ref _serviceQueryPending, 1, 0) == 0)
                        RunInBackground("service-refresh", () =>
                        {
                            try { SendServiceState(); PushState(); }
                            finally { Interlocked.Exchange(ref _serviceQueryPending, 0); }
                        });
                    return _serviceRunning;
                }
            }
            bool running;
            try { running = ServiceManager.Query().Running; }
            catch { return _serviceRunning; }
            lock (_serviceGate)
            {
                _serviceCheckedAt = DateTime.UtcNow;
                return _serviceRunning = running;
            }
        }

        private int _serviceQueryPending;
        private readonly object _serviceGate = new object();
        private DateTime _serviceCheckedAt = DateTime.MinValue;
        private bool _serviceRunning;

        private void PushState()
        {
            ProtectionState protection = _zapret.State;

            // Свой движок — отдельный исполнитель: у него нет ни ProtectionState,
            // ни uptime от winws. Если он работает, обход включён именно им, и
            // показывать состояние winws (остановлен) было бы прямой ложью.
            string ownStrategy, ownId;
            DateTime ownStarted;
            bool ownRunning;

            lock (_ownGate)
            {
                ownRunning = _ownEngine != null;
                ownStrategy = _ownStrategyName;
                ownId = _ownStrategyId;
                ownStarted = _ownStartedAt;
            }

            string activeStrategy = ownRunning ? ownStrategy : (_zapret.ActiveStrategyName ?? "");
            string protectionError = ownRunning ? "" : (_zapret.LastError ?? "");
            long uptime = ownRunning
                ? (ownStarted == DateTime.MinValue ? 0 : (long)(DateTime.UtcNow - ownStarted).TotalSeconds)
                : (long)_zapret.Uptime.TotalSeconds;

            // Служба работает? Тогда обход уже включён — и не нами. Кнопка
            // питания должна быть заблокирована, иначе человек нажмёт её,
            // получит «уже запущено» и решит, что программа сломалась.
            bool serviceRunning = ServiceRunningCached();

            string protectionText;

            if (ownRunning)
            {
                protectionText = "on";
            }
            else
            {
                switch (protection)
                {
                    case ProtectionState.Running: protectionText = "on"; break;
                    case ProtectionState.Starting: protectionText = "starting"; break;
                    case ProtectionState.Stopping: protectionText = "stopping"; break;
                    case ProtectionState.Error: protectionText = "error"; break;
                    default: protectionText = "off"; break;
                }
            }

            EngineLocator engine = _zapret.Engine;

            bool fresh, good;
            EngineKind selectedKind = KindOf(_settings.EngineKind);
            bool available = engine.IsAvailable(selectedKind);
            string scanLine = ScanResults.Describe(_settings.StrategyId, out fresh, out good);

            Dictionary<string, object> state = WebBridge.Msg("state",
                "version", AppInfo.Version,
                // Платформа нужна интерфейсу, чтобы говорить правду о правах:
                // на Linux нет ни WinDivert, ни UAC, и совет «перезапустить от
                // админа» там бессмыслен.
                "platform", "windows",
                "os", AppInfo.OsDescription,
                "admin", AppInfo.IsAdmin,
                "portable", Paths.IsPortable,
                "dataDir", Paths.DataDir,
                "webview2", AppInfo.WebView2RuntimeVersion() ?? "",
                // Готовность движка — это готовность ВЫБРАННОГО движка, а не
                // «папки engine». Свой движок не требует winws, и блокировать
                // им кнопку питания было бы неправдой.
                "engineReady", available,
                "engineProblem", available ? "" : (engine.Problem ?? engine.UnavailableReason(selectedKind)),
                "selectionBusy", Volatile.Read(ref _selectionBusy) != 0,
                "activeStrategyId", ownRunning ? ownId : _zapret.ActiveStrategyId,
                "activeEngineKind", ownRunning ? "own" : (protection == ProtectionState.Running ?
                    (_zapret.ActiveKind == EngineKind.V2 ? "v2" : "v1") : ""),
                "engineVersion", engine.VersionOf(KindOf(_settings.EngineKind)),
                "engineKind", _settings.EngineKind,
                "engineV1", engine.HasV1,
                "engineV2", engine.HasV2,
                "engineV2Reason", engine.HasV2 ? "" : engine.UnavailableReason(EngineKind.V2),
                "engineOwn", engine.IsAvailable(EngineKind.Own),
                "engineOwnReason", engine.IsAvailable(EngineKind.Own)
                    ? "" : engine.UnavailableReason(EngineKind.Own),
                "protection", protectionText,
                "protectionError", protectionError,
                "activeStrategy", activeStrategy,
                "uptimeSec", uptime,
                "strategyId", _settings.StrategyId,
                // результат последнего скана именно для выбранной стратегии
                "scan", scanLine,
                "scanFresh", fresh,
                "scanGood", good,
                "scanCount", (long)ScanResults.Count(),
                "gameFilter", _settings.GameFilter,
                "ipsetMode", _settings.IpsetMode,
                "autoPilot", _settings.AutoPilot,
                "proxyEnabled", _settings.ProxyEnabled,
                "proxyRunning", _proxy.IsRunning,
                "proxyHost", _settings.ProxyHost,
                "proxyPort", (long)_settings.ProxyPort,
                "proxyRelay", _settings.ProxyRelay,
                "cfProxy", _settings.ProxyCfProxy,
                "theme", _settings.Theme,
                "simpleMode", _settings.SimpleMode,
                "minimizeToTray", _settings.MinimizeToTray,
                "startMinimized", _settings.StartMinimized,
                "ownQuicFake", _settings.OwnQuicFake,
                "captureFakes", _settings.CaptureFakes,
                "captureFakesRunning", _fakeCapture.IsRunning,
                "captureFakesStatus", FakeCaptureStatus(),
                "updateEngine", _settings.UpdateEngine,
                "updateApp", _settings.UpdateApp,
                "updateLists", _settings.UpdateLists,
                "updateChannel", _settings.UpdateChannel,
                "language", _settings.Language,
                "autoStartProtect", _settings.AutoStart,
                "reconnectOnStrategy", _settings.ReconnectOnStrategy,
                "serviceRestartOnStrategy", _settings.ServiceRestartOnStrategy,
                "probeOwnList", _settings.ProbeOwnList,
                "autoPilotCooldown", (long)_settings.AutoPilotCooldownMinutes,
                "autoPilotMaxPerHour", (long)_settings.AutoPilotMaxPerHour,
                "autoPilotMinTargets", (long)_settings.AutoPilotMinTargets,
                "processPresets", _settings.ProcessPresets,
                "logFile", Log.CurrentFile ?? "",
                // служба держит обход: наша кнопка питания должна это знать
                "serviceRunning", serviceRunning);

            _form.Bridge.Send(state);
        }

        private int _catalogRevision;
        private void PushStrategies()
        {
            int revision = Interlocked.Increment(ref _catalogRevision);
            string kind = _settings.EngineKind;
            RunInBackground("strategy-list", () => SendStrategies(revision, kind));
        }

        private void SendStrategies(int revision, string kind)
        {
            // Свой движок исполняет стратегии v1, поэтому и список берём v1 —
            // иначе переключение движка показывало бы пустой список.
            string strategyEngine = StrategyEngine(kind);

            List<Dictionary<string, object>> list;
            try
            {
                list = _zapret.DescribeStrategies(strategyEngine);
            }
            catch (Exception ex)
            {
                Log.Exception("WINWS", "список стратегий", ex);
                throw;
            }

            // UI показывает только стратегии выбранного движка.
            //
            // Исключение — движок v2: там дополнительно показываем стратегии
            // v1, которые удаётся перевести. Иначе человек с набором .bat от
            // zapret 1, переключившись на zapret 2, видел пустой список и
            // решал, что его набор пропал.
            //
            // Непереводимые помечаем сразу, а не в момент запуска: выбрать
            // стратегию и узнать, что она не запустится, — хуже, чем увидеть
            // это в списке.
            string engine = strategyEngine;
            List<object> items = new List<object>();

            // Стратегии zapret 1 при движке v2 — только по явной просьбе
            // (галочка в интерфейсе). По умолчанию список остаётся обычной
            // длины: 141 лишняя строка в выпадающем списке — это не «больше
            // возможностей», а невозможность найти нужное.
            var selected = _zapret.Strategies.Find(_settings.StrategyId);
            bool addV1 = engine == "v2" && (_includeV1Strategies || selected?.Engine == "v1");

            List<Dictionary<string, object>> v1List = null;
            Dictionary<string, string> blobs = null;

            if (addV1)
            {
                try
                {
                    v1List = _zapret.DescribeStrategies("v1");
                    blobs = V2Converter.LoadBlobs(_zapret.Engine.LuaDir);
                }
                catch (Exception ex)
                {
                    Log.Warn("WINWS", "список v1 для перевода: " + ex.Message);
                }
            }

            foreach (Dictionary<string, object> s in list)
            {
                string itemEngine = s.ContainsKey("engine") ? Convert.ToString(s["engine"]) : "v1";
                if (!string.Equals(itemEngine, engine, StringComparison.OrdinalIgnoreCase)) continue;
                if (revision != Volatile.Read(ref _catalogRevision) || _exiting) return;
                if (kind == "own")
                {
                    string reason = SelectionProblem(_zapret.Strategies.Find((string)s["id"]), "own");
                    s["compatible"] = reason == null;
                    if (reason != null) s["note"] = reason;
                }
                items.Add(s);
            }

            if (addV1 && v1List != null)
            {
                foreach (Dictionary<string, object> s in v1List)
                {
                    if (revision != Volatile.Read(ref _catalogRevision) || _exiting) return;
                    string id = s.ContainsKey("id") ? Convert.ToString(s["id"]) : "";
                    if (!_includeV1Strategies && id != selected?.Id) continue;

                    Strategy strategy = id.Length > 0 ? _zapret.Strategies.Find(id) : null;
                    if (strategy == null) continue;

                    // Проверяем переводимость тем же кодом, которым будем
                    // запускать: расхождение «в списке можно, при запуске нет»
                    // — это ложь интерфейса.
                    List<string> args = strategy.BuildArguments(_zapret.Engine.BuildPlaceholders(_settings.GameFilter));
                    V2Conversion converted = V2Converter.Convert(args, blobs, strategy.Name, _zapret.Engine.LuaDir);

                    Dictionary<string, object> copy =
                        new Dictionary<string, object>(StringComparer.Ordinal);

                    foreach (KeyValuePair<string, object> kv in s) copy[kv.Key] = kv.Value;

                    copy["engine"] = "v1";
                    copy["converted"] = true;
                    copy["convertedOk"] = converted.Ok;

                    copy["note"] = converted.Ok ? "из zapret 1, переводится на zapret 2" : converted.Reason;

                    items.Add(copy);
                }
            }

            if (revision != Volatile.Read(ref _catalogRevision) || _exiting || kind != _settings.EngineKind) return;

            // Свой движок исполняет стратегии v1. Если в настройках остался id
            // от zapret 2 (например, после ручной правки или старой версии),
            // список честно не находил выбранного пункта и выглядел как
            // «стратегию выбрать нельзя». Подставляем первый исполнимый и
            // запоминаем — тогда в окне всегда есть действующий выбор.
            if (kind == "own" && (selected == null || selected.Engine != "v1"))
            {
                foreach (object item in items)
                {
                    Dictionary<string, object> candidate = item as Dictionary<string, object>;
                    if (candidate == null) continue;
                    if (candidate.ContainsKey("compatible") && candidate["compatible"] is bool && !(bool)candidate["compatible"]) continue;

                    string repairId = Convert.ToString(candidate["id"]);
                    Strategy repair = _zapret.Strategies.Find(repairId);
                    if (repair == null || repair.Engine != "v1") continue;

                    _settings.StrategyId = repair.Id;
                    RememberStrategy("own", repair.Id);
                    _settings.Save();
                    Log.Info("WINWS", "свой движок: выбранная стратегия не из v1 — подставлена " + repair.Id);
                    break;
                }
            }

            _form.Bridge.Send(WebBridge.Msg("strategies",
                "items", items,
                "strategyId", _settings.StrategyId,
                "includeV1", _includeV1Strategies,
                "engine", engine,
                // режим движка отдельно: «own» — это не engine стратегий, и
                // путать их значит однажды отфильтровать список не по тому полю
                "engineKind", kind,
                "sections", DescribeSections(engine),
                "engines", _zapret.DescribeEngines()));
        }

        private List<StrategySection> _sectionsCache;

        private List<StrategySection> Sections()
        {
            // Файл — часть поставки, в рантайме не меняется. Читаем один раз,
            // чтобы список стратегий не перечитывал его на каждый показ.
            if (_sectionsCache == null)
                _sectionsCache = StrategySections.Load(StrategySections.DefaultPath);

            return _sectionsCache;
        }

        /// <summary>
        /// Секции «только YouTube» / «только Discord» для интерфейса.
        ///
        /// Правило отбора живёт ЗДЕСЬ, а не в `app.js`: иначе оно разъедется
        /// с тем, что проверяет selftest, и в секцию попадёт общий обход.
        ///
        /// Для чужого движка секция отдаётся с нулём стратегий и честной
        /// причиной: у zapret 2 ютубных записей две, и «секция пуста» без
        /// объяснения выглядит как «стратегии пропали».
        /// </summary>
        private List<object> DescribeSections(string engine)
        {
            List<object> result = new List<object>();

            foreach (StrategySection sec in Sections())
            {
                List<Strategy> matched = StrategySections.ForSection(sec, _zapret.Strategies.All);
                List<Strategy> ordered = StrategySections.OrderForDisplay(sec, matched);

                List<object> ids = new List<object>();
                List<object> curated = new List<object>();

                bool sameEngine = string.Equals(sec.Engine, engine, StringComparison.OrdinalIgnoreCase);

                if (sameEngine)
                {
                    foreach (Strategy s in ordered) ids.Add(s.Id);

                    foreach (string id in sec.Curated)
                        if (matched.Exists(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase)))
                            curated.Add(id);
                }

                List<object> probeTargets = new List<object>();
                foreach (string t in sec.ProbeTargets) probeTargets.Add(t);

                string note = sec.Note;

                if (!sameEngine)
                {
                    note = "для движка " + engine + " эта секция не заполнена: " +
                           "её стратегии собраны под " + sec.Engine;
                }

                result.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "id", sec.Id },
                    { "title", sec.Title },
                    { "note", note },
                    { "engine", sec.Engine },
                    { "hostlist", sec.Hostlist },
                    { "curated", curated },
                    { "ids", ids },
                    { "count", (long)ids.Count },
                    { "probeTargets", probeTargets }
                });
            }

            return result;
        }

        private void ApplySettings(Dictionary<string, object> msg)
        {
            string oldFilter = _settings.GameFilter;
            string oldProxyHost = _settings.ProxyHost;
            int oldProxyPort = _settings.ProxyPort;

            _settings.GameFilter = Json.GetString(msg, "gameFilter", _settings.GameFilter);
            _settings.IpsetMode = Json.GetString(msg, "ipsetMode", _settings.IpsetMode);
            _settings.ProxyEnabled = Json.GetBool(msg, "proxyEnabled", _settings.ProxyEnabled);
            if (msg.ContainsKey("proxyHost"))
                _settings.ProxyHost = Settings.NormalizeHost(Json.GetString(msg, "proxyHost", _settings.ProxyHost));
            _settings.ProxyPort = Json.GetInt(msg, "proxyPort", _settings.ProxyPort);
            _settings.Theme = Json.GetString(msg, "theme", _settings.Theme);
            _settings.ProxyRelay = (Json.GetString(msg, "proxyRelay", _settings.ProxyRelay) ?? "").Trim();
            _settings.ProxyCfProxy = Json.GetBool(msg, "cfProxy", _settings.ProxyCfProxy);
            _settings.HttpProxyKeepOnExit = Json.GetBool(msg, "httpKeepOnExit", _settings.HttpProxyKeepOnExit);
            _settings.SimpleMode = Json.GetBool(msg, "simpleMode", _settings.SimpleMode);
            if (msg.ContainsKey("minimizeToTray"))
            {
                _settings.MinimizeToTray = Json.GetBool(msg, "minimizeToTray", _settings.MinimizeToTray);
                _settings.CloseToTrayChosen = true;
            }
            _settings.StartMinimized = Json.GetBool(msg, "startMinimized", _settings.StartMinimized);
            _settings.AutoStart = Json.GetBool(msg, "autoStart", _settings.AutoStart);
            _settings.ReconnectOnStrategy = Json.GetBool(msg, "reconnectOnStrategy", _settings.ReconnectOnStrategy);
            _settings.ServiceRestartOnStrategy = Json.GetBool(msg, "serviceRestartOnStrategy", _settings.ServiceRestartOnStrategy);
            _settings.ProbeOwnList = Json.GetBool(msg, "probeOwnList", _settings.ProbeOwnList);
            _settings.AutoPilotCooldownMinutes = Json.GetInt(msg, "autoPilotCooldown", _settings.AutoPilotCooldownMinutes);
            _settings.AutoPilotMaxPerHour = Json.GetInt(msg, "autoPilotMaxPerHour", _settings.AutoPilotMaxPerHour);
            _settings.AutoPilotMinTargets = Json.GetInt(msg, "autoPilotMinTargets", _settings.AutoPilotMinTargets);
            _settings.Language = NormalizeLanguage(Json.GetString(msg, "language", _settings.Language));

            if (msg.ContainsKey("captureFakes"))
                _settings.CaptureFakes = Json.GetBool(msg, "captureFakes", _settings.CaptureFakes);

            if (msg.ContainsKey("ownQuicFake"))
                _settings.OwnQuicFake = Settings.NormalizeFakeFileName(
                    Json.GetString(msg, "ownQuicFake", _settings.OwnQuicFake));

            _settings.UpdateEngine = Json.GetBool(msg, "updateEngine", _settings.UpdateEngine);
            _settings.UpdateApp = Json.GetBool(msg, "updateApp", _settings.UpdateApp);
            _settings.UpdateLists = Json.GetBool(msg, "updateLists", _settings.UpdateLists);
            _settings.UpdateChannel = Json.GetString(msg, "updateChannel", _settings.UpdateChannel);
            if (_settings.UpdateChannel != "beta" && _settings.UpdateChannel != "stable")
                _settings.UpdateChannel = "stable";

            _settings.Save();

            // Галочка фонового снятия фейков применяется сразу, без перезапуска.
            SyncFakeCapture();

            // Пороги автопилота могли измениться — применяем сразу, иначе
            // «сохранил, а не действует» до перезапуска программы.
            SyncAutoPilotSettings();

            // Настройки могли изменить транспорт на ходу: прокси читает релей
            // на каждом соединении, поэтому перезапуск не нужен.
            _proxy.UpdateRelay(_settings.ProxyRelay, _settings.ProxyCfProxy);

            // А вот адрес и порт на ходу не меняются — их слушает уже открытый
            // TcpListener. Работающий прокси перезапускаем, чтобы «поменял
            // порт» не значило «работает старый до перезапуска вручную».
            bool proxyEndpointChanged = oldProxyHost != _settings.ProxyHost || oldProxyPort != _settings.ProxyPort;
            if (proxyEndpointChanged && _proxy.IsRunning) RestartProxyForEndpoint();

            // То же со своими доменами CfProxy: пул читает их на каждом
            // соединении, и вписанный домен обязан начать работать без
            // перезапуска прокси.
            Proxy.CfProxyPool.SetOwnDomains(_settings.ProxyOwnDomains);

            if (_settings.GameFilter != oldFilter && _settings.EngineKind != "v1") PushStrategies();
            Log.Info("APP", "настройки сохранены");
        }

        // ------------------------------------------------------------------ exit

        private void RequestExit()
        {
            if (_exiting) return;
            _exiting = true;
            _shutdown.Cancel();

            Log.Info("APP", "выход по запросу");

            // Незавершённый подбор фейка останавливаем сразу: он держит движок
            // запущенным и перехватывает трафик, а выход должен быть быстрым.
            // Ждать его окончания нельзя — впереди полный перебор.
            CancelFakeTune();

            try { _fakeCapture.Stop(); } catch { }

            // ---- DNS: СНАЧАЛА вернуть системе прежние серверы, только потом
            // гасить свой резолвер.
            //
            // Порядок критичен, и раньше он был обратным. Резолвер живёт в этом
            // процессе: остановили его, а система всё ещё смотрит на 127.0.0.1 —
            // интернета нет вовсе. Человек закрыл программу, открыл браузер,
            // ничего не грузится, и «включить/выключить обход» не помогает,
            // потому что дело не в обходе. Именно это и случилось на живом ПК.
            try
            {
                if (Core.SystemDns.IsEnabled)
                {
                    string dnsError = Core.SystemDns.Disable();

                    if (dnsError != null)
                        Log.Error("DNS", "не удалось вернуть системный DNS при выходе: " + dnsError);
                    else
                        Log.Info("DNS", "системный DNS возвращён при выходе");
                }
            }
            catch (Exception ex) { Log.Exception("APP", "возврат DNS при выходе", ex); }

            // сначала гасим winws, потом всё остальное
            try { _autoPilot.Dispose(); } catch (Exception ex) { Log.Exception("APP", "остановка автопилота", ex); }

            // HTTP-прокси гасим ДО движка: сокет и переменные окружения не
            // должны пережить процесс. Мёртвый 127.0.0.1 в HTTPS_PROXY —
            // это «интернет пропал у всех программ».
            try { ShutdownHttpProxyOnExit(); } catch (Exception ex) { Log.Exception("APP", "остановка HTTP-прокси", ex); }
            try { _httpProxy.Dispose(); } catch { }

            try { _zapret.Dispose(); } catch (Exception ex) { Log.Exception("APP", "остановка движка", ex); }
            try { _proxy.Dispose(); } catch (Exception ex) { Log.Exception("APP", "остановка прокси", ex); }

            // Локальный DNS гасим последним — уже после того, как система на
            // него больше не смотрит.
            try { _localDns.Dispose(); } catch (Exception ex) { Log.Exception("APP", "остановка DNS", ex); }

            try
            {
                _settings.LastRunVersion = AppInfo.Version;
                _settings.LastRunAt = DateTime.Now.ToString("o", CultureInfo.InvariantCulture);
                _settings.Save();
            }
            catch (Exception ex) { Log.Exception("APP", "не удалось сохранить настройки при выходе", ex); }

            try { _tray.Dispose(); } catch { }
            try { _form.CloseForReal(); } catch { }
        }

        private static void OpenPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            try
            {
                if (System.IO.File.Exists(path) || System.IO.Directory.Exists(path))
                    Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch (Exception ex) { Log.Warn("APP", "не удалось открыть " + path + ": " + ex.Message); }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _exiting = true;
            _shutdown.Cancel();

            try { _autoPilot.Dispose(); } catch { }
            try { _presets.Dispose(); } catch { }
            try { _fakeCapture.Stop(); } catch { }

            // Последний рубеж: если выход пошёл не через RequestExit (аварийное
            // закрытие, исключение в UI), система не должна остаться с DNS,
            // который указывает на уже мёртвый 127.0.0.1.
            try
            {
                if (Core.SystemDns.IsEnabled)
                {
                    string error = Core.SystemDns.Disable();

                    if (error != null) Log.Error("DNS", "аварийный возврат DNS: " + error);
                    else Log.Info("DNS", "системный DNS возвращён при dispose");
                }
            }
            catch (Exception ex) { Log.Debug("DNS", "аварийный возврат: " + ex.Message); }

            // Свой движок держит драйвер: если не погасить его явно, процесс
            // завершится, а WinDivert останется захваченным до перезагрузки —
            // и следующий запуск скажет «драйвер занят».
            try { StopOwnEngineNow(); } catch { }

            // Тот же порядок, что и в RequestExit: переменные и сокет — до
            // движка. Здесь это последний рубеж (аварийное закрытие).
            try { ShutdownHttpProxyOnExit(); } catch { }
            try { _httpProxy.Dispose(); } catch { }

            try { _localDns.Dispose(); } catch { }
            try { _zapret.Dispose(); } catch { }
            try { _proxy.Dispose(); } catch { }
            try { _tray.Dispose(); } catch { }
            try { _form.Dispose(); } catch { }
        }
    }
}
