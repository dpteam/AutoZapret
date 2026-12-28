using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using AutoZapret.Core;
using AutoZapret.Diag;
using AutoZapret.Zapret;

namespace AutoZapret.Orchestrator
{
    public enum AutoPilotState
    {
        Off,
        Waiting,      // ждём следующей проверки
        Probing,      // проверяем текущую стратегию
        Switching,    // переключаемся на другую
        Failed        // ничего не работает
    }

    public sealed class AutoPilotStatus
    {
        public AutoPilotState State = AutoPilotState.Off;
        public string Message = "";
        public string Network = "";
        public string CurrentStrategy = "";
        public int LastScore;
        public int ConsecutiveFailures;
        public DateTime NextCheck = DateTime.MinValue;
        public int ProbesDone;

        /// <summary>Когда автопилот последний раз менял стратегию (MinValue — не менял).</summary>
        public DateTime LastSwitchAt = DateTime.MinValue;

        /// <summary>Сколько минут осталось до разрешённого переключения (0 — можно).</summary>
        public int CooldownLeftMinutes;

        // ---- ИИ-оркестратор (адаптация прототипа под каталог стратегий)
        public int AiGeneration;
        public int AiGenomes;
        public int AiEvolved;
        public string AiTop = "";
    }

    /// <summary>
    /// Автопилот: держит обход рабочим без участия пользователя.
    ///
    /// Цикл (раз в CheckInterval, по умолчанию 20 минут):
    ///   1. проверить, что текущая стратегия реально пробивает цели;
    ///   2. записать результат в статистику (по сети!);
    ///   3. после N неудач подряд — переключиться на другую по бандиту;
    ///   4. если ни одна не работает — честно сообщить, а не крутиться молча.
    ///
    /// Исключение из расписания — смена сети. Две неудачи по 20 минут имеют смысл
    /// только на ОДНОЙ сети: там турбулентная проба не должна ронять рабочую
    /// стратегию. Новая сеть — это не турбулентность, а другой провайдер, и ждать
    /// сорок минут «обход включён, сайты не открываются» нельзя. По событию
    /// NetworkWatcher автопилот сразу ставит лучшее известное для новой сети
    /// (см. PickBestKnown) и только при отсутствии данных идёт обычным циклом.
    ///
    /// Чего здесь СОЗНАТЕЛЬНО нет:
    ///   * никаких LLM и внешних API — только статистика;
    ///   * эволюция меняет только понимаемые параметры v1-стратегий и только
    ///     после проверки валидатором; v2/Lua-стратегии не эволюционируются,
    ///     а потомок материализуется в обычную стратегию каталога.
    ///
    /// ИИ-оркестратор (адаптация прототипа): геномы каталога, история проб,
    /// Beta-бандит по сетям с паузами и Wilson-рейтинг. Старые ScoreStore и
    /// Bandit остаются для совместимости и как резерв выбора.
    ///
    /// Антифлаппинг обязателен: одна турбулентная проба не должна ронять
    /// рабочую стратегию. Порог — 2 неудачи подряд и успех < 50%.
    /// </summary>
    public sealed class AutoPilot : IDisposable
    {
        private readonly ZapretService _zapret;
        private readonly ScoreStore _store;
        private readonly Bandit _bandit;

        // ---- ИИ-оркестратор: реестр геномов, история проб, бандит ИИ,
        // эволюция и отпечаток сети. Старые ScoreStore/Bandit остаются для
        // совместимости с интерфейсом и перебором стратегий.
        private readonly AiStrategyRegistry _aiRegistry;
        private readonly AiHistoryStore _aiHistory;
        private readonly BanditSelector _aiBandit;
        private readonly AiGenomeMaterializer _aiMaterializer = new AiGenomeMaterializer();
        private readonly StrategyEvolver _aiEvolver;
        private readonly NetworkFingerprintProvider _aiNet = new NetworkFingerprintProvider();
        private readonly AiSettings _aiSettings = new AiSettings();
        private string _networkLabel = "";
        private int _aiProbesSinceEvolve;
        private DateTimeOffset _lastEvolutionUtc = DateTimeOffset.MinValue;
        private int _aiGeneration;
        private int _aiGenomes;
        private int _aiEvolved;
        private string _aiTop = "";

        /// <summary>
        /// Слушатель смены сети. Без него «дом → LTE» ждал двух неудач по 20 минут.
        /// </summary>
        private readonly NetworkWatcher _net = new NetworkWatcher();

        /// <summary>Побудка цикла: смена сети не должна ждать опроса раз в секунду.</summary>
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);

        private readonly object _gate = new object();
        private Thread _thread;
        private volatile bool _running;
        private volatile bool _networkChangePending;
        private bool _disposed;

        private AutoPilotStatus _status = new AutoPilotStatus();
        private string _network = "";
        private string _current = "";

        /// <summary>Поколение сети, которое автопилот уже учёл.</summary>
        private int _seenGeneration;

        public AutoPilot(ZapretService zapret, ScoreStore store)
        {
            _zapret = zapret;
            _store = store;
            _bandit = new Bandit();

            string state = Paths.StateDir;
            _aiRegistry = new AiStrategyRegistry(System.IO.Path.Combine(state, "ai-orchestrator.json"));
            _aiRegistry.Load();
            _aiHistory = new AiHistoryStore(System.IO.Path.Combine(state, "ai-history.jsonl"));
            _aiBandit = new BanditSelector(_aiRegistry);
            _aiEvolver = new StrategyEvolver(_aiRegistry, _aiHistory, _aiMaterializer, () => _aiSettings);
        }

        /// <summary>Интервал проверки в минутах.</summary>
        public int CheckIntervalMinutes = 20;

        /// <summary>Сколько неудач подряд терпим перед переключением.</summary>
        public int FailuresBeforeSwitch = 2;

        /// <summary>Порог «стратегия работает» — доля успешных целей.</summary>
        public double SuccessThreshold = 0.5;

        /// <summary>
        /// Минимум целей, при котором вывод «стратегия не работает» считается
        /// доказанным.
        ///
        /// Меньше — это лотерея: одна цель даёт либо 0%, либо 100%, и сторож
        /// переключал бы стратегию из-за одного упавшего сайта. Та же причина,
        /// по которой `FakeTuner` не объявляет полный успех на 1 из 1.
        /// </summary>
        public int MinTargets = 3;

        /// <summary>
        /// Сколько минут обязано пройти между переключениями ПО ДЕГРАДАЦИИ.
        ///
        /// Каждый перезапуск движка рвёт все соединения, поэтому без паузы
        /// сторож превращается в «интернет мигает раз в 20 минут»: цикл
        /// проверки короче, чем время, за которое сеть успевает стабилизироваться.
        /// Смена сети это ограничение не касается — там причина внешняя.
        /// </summary>
        public int MinutesBetweenSwitches = 30;

        /// <summary>Потолок переключений в час — защита от шторма при «прыгающей» сети.</summary>
        public int MaxSwitchesPerHour = 2;

        /// <summary>
        /// Пауза после переключения, которое замер признал неудачным, минуты.
        ///
        /// Полная пауза нужна против «дёрнули зря». Когда замер доказал, что
        /// стратегия не пробивает, ждать её целиком значит продлевать простой:
        /// человек сидит без интернета, хотя известно, что дело не в паузе.
        /// </summary>
        public int RetryCooldownMinutes = 5;

        private DateTime _lastSwitchAt = DateTime.MinValue;
        private readonly List<DateTime> _switchLog = new List<DateTime>();

        /// <summary>
        /// Номер запуска потока. Растёт при каждом `Start`.
        ///
        /// ЗАЧЕМ. `Stop()` ждёт поток только `Join(3000)`, а проба может идти
        /// 8–16 секунд (6 целей × таймаут 8 с / 4 потока). Если человека
        /// выключил обход посреди пробы, старый поток досчитывает её и,
        /// не проверив ничего, идёт переключать стратегию — `ApplySwitch`
        /// вызывает `Starter(next)` и **сам заново поднимает движок** через
        /// 5–10 секунд после выключения, да ещё и переписывает
        /// `settings.StrategyId`. При быстром повторном `Start` (auto.toggle
        /// off→on) поверх живого старого потока появлялся второй `Loop`.
        ///
        /// Теперь у каждого запуска свой номер и свой `CancellationTokenSource`:
        /// после отмены поток не регистрирует пробу и не переключает стратегию.
        /// </summary>
        private int _runEpoch;

        private CancellationTokenSource _runCts;

        /// <summary>Цели последнего цикла — чтобы проверить стратегию сразу после переключения.</summary>
        private List<ProbeTarget> _probeTargets;

        /// <summary>На какой сети снят <see cref="_probeTargets"/>. Пусто — не снят.</summary>
        private string _probeNetwork = "";

        /// <summary>
        /// Чем запускать стратегию. Задаёт `AppHost`.
        ///
        /// ПОЧЕМУ НЕ `_zapret.Start` НАПРЯМУЮ. Там два слоя, которые нельзя
        /// обойти: гейт `_engineStartGate` (иначе два одновременных запуска
        /// дают «A copy of winws is already running with the same filter») и
        /// ветка «свой движок» (иначе при `EngineKind = own` автопилот поднимал
        /// winws вместо своего движка). Прямой вызов терял оба.
        /// </summary>
        public Func<string, string> Starter;

        public event Action<AutoPilotStatus> StatusChanged;

        /// <summary>Стратегия сменилась (нужно обновить настройки и UI).</summary>
        public event Action<string> StrategySwitched;

        public bool IsRunning { get { return _running; } }

        /// <summary>
        /// Автопилот прямо сейчас перезапускает движок.
        ///
        /// ЗАЧЕМ ЭТО НАРУЖУ. `ApplySwitch` выключает и включает обход, а хост на
        /// событие «Stopped» гасит автопилот (он живёт только с запущенным
        /// обходом). Получалось, что автопилот останавливал САМ СЕБЯ посреди
        /// переключения: поток выходил, следующий `Start` поднимал второй, и
        /// дальше два цикла мерили и переключали одновременно. Теперь хост
        /// спрашивает `IsSwitching` и не гасит того, кто сам инициировал
        /// остановку.
        /// </summary>
        public bool IsSwitching { get { return _switching; } }

        private volatile bool _switching;

        public AutoPilotStatus Status
        {
            get
            {
                lock (_gate)
                {
                    // Пауза считается В МОМЕНТ запроса, а не только при смене
                    // статуса: иначе интерфейс показывает снимок «ещё 30 мин»
                    // все 30 минут, потому что опроса состояния нет.
                    _status.CooldownLeftMinutes = CooldownLeft(DateTime.Now);
                    return _status;
                }
            }
        }

        /// <summary>Сколько минут осталось до разрешённого переключения (0 — можно).</summary>
        private int CooldownLeft(DateTime now)
        {
            if (_lastSwitchAt == DateTime.MinValue || MinutesBetweenSwitches <= 0) return 0;

            double left = MinutesBetweenSwitches - (now - _lastSwitchAt).TotalMinutes;

            return left > 0 ? (int)Math.Ceiling(left) : 0;
        }

        // ---------------------------------------------------------------- start

        public void Start(string strategyId)
        {
            Thread thread;

            NetworkFingerprintInfo initialNetwork = _aiNet.Capture();

            lock (_gate)
            {
                if (_running) return;

                _current = strategyId ?? "";
                _network = initialNetwork.Hash;
                _networkLabel = initialNetwork.Label;
                _running = true;
                _networkChangePending = false;

                // Прошлый набор целей относится к прошлому запуску (возможно,
                // к другой сети). Замер после переключения не должен брать его.
                _probeTargets = null;
                _probeNetwork = "";

                // Сигналы, пришедшие до включения, уже не новость: иначе первое же
                // событие сети сразу после старта выглядело бы как смена сети.
                _seenGeneration = _net.CurrentGeneration;

                // Новый запуск — новый номер и новый токен. Старый поток (если
                // он ещё жив после таймаута Join) видит чужой номер и токен и
                // молча выходит, ничего не трогая.
                _runEpoch++;

                int epoch = _runEpoch;

                try { if (_runCts != null) _runCts.Dispose(); } catch { }

                _runCts = new CancellationTokenSource();

                CancellationToken token = _runCts.Token;

                thread = new Thread(() => Loop(epoch, token))
                {
                    IsBackground = true,
                    Name = "auto-pilot"
                };
                _thread = thread;
            }

            // Подписка и поток дебаунса — вне lock: внутри блокировки не должно быть
            // ничего, что ходит наружу. Вычитание перед сложением защищает от
            // двойной подписки, если Start позвали повторно после сбоя.
            _net.Changed -= OnNetworkChanged;
            _net.Changed += OnNetworkChanged;
            _net.Start();

            // Реестр геномов и история ИИ: подтягиваем каталог стратегий,
            // помечаем сеть увиденной, чистим старую историю.
            try
            {
                _aiRegistry.MarkNetworkSeen(_network);
                _aiHistory.RotateOldEntries(_aiSettings.KeepHistoryDays);
                SyncAiGenomes();
                RefreshAiSummary(_network);
                _aiRegistry.Save();
            }
            catch (Exception ex)
            {
                Log.Exception("AIO", "подготовка оркестратора", ex);
            }

            _aiProbesSinceEvolve = 0;
            _lastEvolutionUtc = DateTimeOffset.MinValue;

            thread.Start();

            Log.Info("AUTO", "автопилот запущен, сеть " + _network +
                              (_networkLabel.Length > 0 ? " (" + _networkLabel + ")" : "") +
                              ", стратегия " + strategyId);
            SetStatus(AutoPilotState.Waiting, "автопилот включён", 0);
        }

        public void Stop()
        {
            Thread thread;
            CancellationTokenSource cts;

            lock (_gate)
            {
                if (!_running) return;
                _running = false;
                thread = _thread;
                _thread = null;
                cts = _runCts;
                _runCts = null;
            }

            // ОТМЕНА ПРОБ — до ожидания потока.
            //
            // CheckAll принимает токен, поэтому отмена не даёт потоку
            // досидеть 8–16 секунд на таймаутах, а после пробы поток обязан
            // увидеть отмену и не идти переключать стратегию. Раньше он
            // переживал Join(3000), сам вызывал Starter(next) и поднимал
            // движок после того, как человек его выключил.
            try { if (cts != null) cts.Cancel(); } catch { }

            // Сначала снимаем подписку: NetworkChange — статическое событие, и
            // обработчик, оставшийся после выключения, будил бы остановленный
            // автопилот (а после закрытия окна — падал бы).
            try { _net.Changed -= OnNetworkChanged; } catch { }
            try { _net.Stop(); } catch { }

            try { _wake.Set(); } catch { }   // чтобы поток не досыпал секунду

            // Join СВОЕГО ЖЕ потока — это 3 секунды простоя или
            // ThreadStateException. Автопилот зовёт Stop() косвенно: через
            // событие «движок остановлен» при своём переключении. Такой вызов
            // должен быть мгновенным и безобидным.
            bool joined = true;

            if (thread != null && thread != Thread.CurrentThread)
            {
                try { joined = thread.Join(3000); } catch { joined = false; }
            }

            if (!joined)
            {
                // Не притворяемся, что поток умер: с отменой он выйдет сам, но
                // если нет — это видно в журнале, а не «остановлен» под тишину.
                Log.Warn("AUTO", "поток автопилота не завершился за 3 с после отмены — " +
                                 "досиживает, переключать стратегию он уже не будет");
            }

            try { if (cts != null) cts.Dispose(); } catch { }

            try { _store.Save(); } catch { }
            try { _aiRegistry.Save(); } catch { }

            Log.Info("AUTO", "автопилот остановлен");
            SetStatus(AutoPilotState.Off, "автопилот выключен", 0);
        }

        /// <summary>
        /// Человек выбрал стратегию руками — автопилот обязан это знать.
        ///
        /// Без этого `_current` оставался прежним, и сторож на следующем цикле
        /// проверял СТАРУЮ стратегию: либо переключал «обратно» на неё, либо
        /// считал рабочей ту, которую уже никто не запускал. Снаружи это
        /// «выбрал свою — вернулось на прежнюю».
        /// </summary>
        public void NoticeManualSelection(string strategyId)
        {
            if (string.IsNullOrEmpty(strategyId)) return;

            bool changed = false;

            lock (_gate)
            {
                if (!_running) return;

                if (!string.Equals(_current, strategyId, StringComparison.OrdinalIgnoreCase))
                {
                    _current = strategyId;
                    changed = true;
                }

                // Паузу НЕ обнуляем. Раньше здесь стояло `_lastSwitchAt =
                // MinValue` с комментарием про счётчик неудач, которого тут
                // нет: строка снимала защиту от мигания по любому клику в
                // списке. Ручной выбор не расходует бюджет переключений, но и
                // не отменяет уже взятую паузу.
            }

            if (changed)
            {
                Log.Info("AUTO", "учтён ручной выбор стратегии: " + strategyId);

                try
                {
                    StrategyGenome genome = _aiRegistry.GetByStrategyId(strategyId);
                    if (genome != null) _aiBandit.RegisterSuccess(genome.Id);
                }
                catch { }
            }
        }

        // ------------------------------------------------------- ИИ-оркестратор

        /// <summary>
        /// Синхронизирует реестр геномов с текущим каталогом стратегий:
        /// каждая встроенная/своя стратегия получает стабильный геном,
        /// эволюционировавшие геномы материализуются в стратегии каталога.
        /// </summary>
        private void SyncAiGenomes()
        {
            try
            {
                _zapret.EnsureStrategies();

                string engine = ZapretService.StrategyEngineFor(Settings.Current.EngineKind);
                List<Strategy> pool = _zapret.Strategies.ByEngine(engine);

                foreach (Strategy s in pool)
                {
                    if (s == null || string.IsNullOrEmpty(s.Id)) continue;

                    // эволюционировавшие стратегии уже описаны геномами —
                    // не превращаем их обратно в «встроенные»
                    if (s.Id.StartsWith(AiGenomeMaterializer.StrategyPrefix, StringComparison.OrdinalIgnoreCase))
                        continue;

                    StrategyGenome fresh = StrategyGenomeFactory.FromStrategy(s);
                    StrategyGenome old = _aiRegistry.GetByStrategyId(s.Id);

                    if (old != null)
                    {
                        fresh.Id = old.Id;
                        fresh.CreatedAt = old.CreatedAt;
                        fresh.OrchestratorEnabled = old.OrchestratorEnabled;
                        fresh.LastVerificationScore = old.LastVerificationScore;
                        fresh.LastVerifiedAt = old.LastVerifiedAt;
                    }

                    _aiRegistry.Upsert(fresh);
                }

                foreach (StrategyGenome g in _aiRegistry.GetGenomes())
                {
                    if (g.Origin != StrategyOrigin.Evolved) continue;
                    if (!string.Equals(g.Engine ?? "v1", engine, StringComparison.OrdinalIgnoreCase))
                        continue;

                    Strategy materialized;
                    string error;
                    if (!_aiMaterializer.EnsureStrategy(g, _zapret.Strategies, out materialized, out error))
                        Log.Warn("AIO", "эволюция " + g.DisplayName + " не материализована: " + error);
                }

                _aiRegistry.Save();
            }
            catch (Exception ex)
            {
                Log.Exception("AIO", "синхронизация геномов", ex);
            }
        }

        /// <summary>
        /// Материализовать эволюционировавшие стратегии в каталог до запуска
        /// движка и показа списка. Иначе сохранённый в настройках id
        /// `ai.evolved.*` после перезапуска не нашёлся бы в каталоге: сами
        /// стратегии живут в реестре ИИ, а не в strategies.custom.json.
        /// </summary>
        public void EnsureEvolvedStrategies()
        {
            try { SyncAiGenomes(); }
            catch (Exception ex) { Log.Exception("AIO", "подготовка эволюций", ex); }
        }

        /// <summary>Краткая сводка ИИ для статуса/интерфейса.</summary>
        private void RefreshAiSummary(string network)
        {
            int generation = 0, genomes = 0, evolved = 0;
            string top = "";

            try
            {
                generation = _aiRegistry.GenerationCounter;
                List<StrategyGenome> active = new List<StrategyGenome>();
                string engine = ZapretService.StrategyEngineFor(Settings.Current.EngineKind);

                foreach (StrategyGenome g in _aiRegistry.GetGenomes())
                {
                    if (!g.OrchestratorEnabled) continue;
                    if (!string.Equals(g.Engine ?? "v1", engine, StringComparison.OrdinalIgnoreCase))
                        continue;
                    genomes++;
                    if (g.Origin == StrategyOrigin.Evolved) evolved++;
                    active.Add(g);
                }

                List<ProbeOutcome> outcomes = _aiHistory.LoadForNetwork(network);
                Dictionary<Guid, int[]> counts = new Dictionary<Guid, int[]>();

                foreach (ProbeOutcome o in outcomes)
                {
                    int[] pair;
                    if (!counts.TryGetValue(o.GenomeId, out pair))
                    {
                        pair = new int[2];
                        counts[o.GenomeId] = pair;
                    }
                    pair[1]++;
                    if (o.Score >= 50) pair[0]++;
                }

                List<GenomeSummary> ranked = new List<GenomeSummary>();

                foreach (StrategyGenome g in active)
                {
                    int[] pair;
                    if (!counts.TryGetValue(g.Id, out pair)) pair = new int[2];

                    ranked.Add(new GenomeSummary
                    {
                        Genome = g,
                        Wilson = WilsonScore.LowerBound(pair[0], pair[1]),
                        Trials = pair[1]
                    });
                }

                ranked.Sort((a, b) =>
                {
                    int cmp = b.Wilson.CompareTo(a.Wilson);
                    if (cmp != 0) return cmp;
                    return b.Trials.CompareTo(a.Trials);
                });

                List<string> parts = new List<string>();
                for (int i = 0; i < Math.Min(2, ranked.Count); i++)
                {
                    GenomeSummary s = ranked[i];
                    parts.Add(s.Genome.DisplayName +
                              (s.Trials > 0
                                  ? " (" + ((int)Math.Round(s.Wilson * 100)).ToString(CultureInfo.InvariantCulture) +
                                    "%, " + s.Trials.ToString(CultureInfo.InvariantCulture) + " проб)"
                                  : " (нет проб)"));
                }

                top = string.Join(" · ", parts.ToArray());
            }
            catch (Exception ex)
            {
                Log.Debug("AIO", "сводка ИИ: " + ex.Message);
            }

            lock (_gate)
            {
                _aiGeneration = generation;
                _aiGenomes = genomes;
                _aiEvolved = evolved;
                _aiTop = top;
            }
        }

        /// <summary>Записать исход пробы в историю и бандит ИИ.</summary>
        private void RecordAiOutcome(string strategyId, string network, bool ok, int score,
                                     ProbeReport report, bool processStable, string failureSignature)
        {
            try
            {
                StrategyGenome g = _aiRegistry.GetByStrategyId(strategyId);
                if (g == null)
                {
                    SyncAiGenomes();
                    g = _aiRegistry.GetByStrategyId(strategyId);
                }
                if (g == null) return;

                ProbeOutcome outcome = new ProbeOutcome
                {
                    GenomeId = g.Id,
                    NetworkHash = network ?? "",
                    Timestamp = DateTimeOffset.UtcNow,
                    Score = score,
                    SuccessRate = report != null ? report.SuccessRate : 0.0,
                    AvgLatencyMs = report != null ? report.AvgMs : 0.0,
                    ProcessStable = processStable,
                    FailureSignature = failureSignature,
                    FailedTargetKeys = new List<string>()
                };

                if (report != null && report.Results != null)
                {
                    foreach (ProbeResult r in report.Results)
                        if (!r.Ok && !string.IsNullOrEmpty(r.Name)) outcome.FailedTargetKeys.Add(r.Name);
                }

                _aiHistory.Append(outcome);

                if (ok)
                {
                    _aiRegistry.RecordBanditOutcome(g.Id, network,
                        Math.Clamp(score / 100.0, 0.0, 1.0));
                    _aiBandit.RegisterSuccess(g.Id);
                }
                else
                {
                    _aiRegistry.RecordBanditFailure(g.Id, network);
                    _aiBandit.RegisterFailure(g, failureSignature);
                }

                g.LastVerificationScore = score;
                g.LastVerifiedAt = DateTimeOffset.UtcNow;
                _aiRegistry.Upsert(g);
                _aiRegistry.MarkNetworkSeen(network);
                _aiRegistry.Save();

                _aiProbesSinceEvolve++;
                RefreshAiSummary(network);
            }
            catch (Exception ex)
            {
                Log.Exception("AIO", "запись исхода", ex);
            }
        }

        /// <summary>Стратегия генома есть в каталоге (эволюцию материализуем).</summary>
        private bool EnsureGenomeStrategy(StrategyGenome g)
        {
            if (g == null) return false;

            string engine = ZapretService.StrategyEngineFor(Settings.Current.EngineKind);

            if (g.Origin == StrategyOrigin.Evolved)
            {
                if (!string.Equals(g.Engine ?? "v1", engine, StringComparison.OrdinalIgnoreCase))
                    return false;

                Strategy strategy;
                string error;
                if (!_aiMaterializer.EnsureStrategy(g, _zapret.Strategies, out strategy, out error))
                {
                    Log.Warn("AIO", "эволюция " + g.DisplayName + " не готова: " + error);
                    return false;
                }
                return true;
            }

            Strategy found = _zapret.Strategies.Find(g.StrategyId);
            if (found == null) return false;

            // Исполнитель обязан совпадать: иначе бандит выберет стратегию
            // v2 при запущенном winws (или наоборот), и она не заработает.
            return string.Equals(found.Engine ?? "v1", engine, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Кандидаты для переключения: активные геномы, кроме текущего,
        /// с переносом статистики ScoreStore в бандита ИИ (для старых данных).
        /// </summary>
        private List<StrategyGenome> CandidateGenomes(string currentStrategy, string network)
        {
            List<StrategyGenome> result = new List<StrategyGenome>();
            string engine = ZapretService.StrategyEngineFor(Settings.Current.EngineKind);

            foreach (StrategyGenome g in _aiRegistry.GetActiveGenomes())
            {
                if (string.Equals(g.StrategyId, currentStrategy, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!string.Equals(g.Engine ?? "v1", engine, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!EnsureGenomeStrategy(g)) continue;

                StrategyStats st = _store.Get(g.StrategyId, network);
                if (st != null && st.Probes > 0)
                    _aiRegistry.SeedBandit(g.Id, network, st.Alpha, st.Beta);

                result.Add(g);
            }

            return result;
        }

        /// <summary>Периодическая эволюция и чистка слабых потомков.</summary>
        private void MaybeEvolve(NetworkFingerprintInfo fp, int epoch, CancellationToken token)
        {
            if (fp == null || !IsCurrentRun(epoch, token)) return;
            if (_aiProbesSinceEvolve < Math.Max(1, _aiSettings.MinProbesBeforeEvolve)) return;

            DateTimeOffset now = DateTimeOffset.UtcNow;
            TimeSpan interval = TimeSpan.FromMinutes(Math.Max(5, _aiSettings.EvolutionIntervalMinutes));
            if (now - _lastEvolutionUtc < interval) return;

            _lastEvolutionUtc = now;
            _aiProbesSinceEvolve = 0;

            try
            {
                _zapret.EnsureStrategies();
                StrategyGenome child = _aiEvolver.Evolve(fp, _zapret.Strategies);

                if (child != null)
                {
                    Log.Info("AIO", "эволюция создала " + child.DisplayName + ": " +
                                    child.Describe() + " (база " + child.BaseStrategyId + ")");
                }

                int removed = _aiEvolver.PurgeWeakEvolved(
                    _zapret.Strategies, fp.Hash, _aiSettings.AutoDeleteBelowScore);

                if (removed > 0) Log.Info("AIO", "слабых эволюций удалено: " + removed);

                RefreshAiSummary(fp.Hash);
                _aiRegistry.Save();
            }
            catch (Exception ex)
            {
                Log.Exception("AIO", "эволюция", ex);
            }
        }

        private sealed class GenomeSummary
        {
            public StrategyGenome Genome;
            public double Wilson;
            public int Trials;
        }

        /// <summary>Разбудить немедленно (кнопка «проверить сейчас»).</summary>
        public void WakeUp()
        {
            lock (_gate)
            {
                if (!_running) return;
                _status.NextCheck = DateTime.Now;
            }

            try { _wake.Set(); } catch { }
        }

        /// <summary>
        /// Один цикл синхронно — для CLI-проверки и кнопки «проверить сейчас».
        /// Требует, чтобы обход уже работал.
        /// </summary>
        public void RunOnce(string strategyId)
        {
            NetworkFingerprintInfo fp = _aiNet.Capture();

            lock (_gate)
            {
                if (string.IsNullOrEmpty(_current)) _current = strategyId ?? "";
                if (string.IsNullOrEmpty(_network)) _network = fp.Hash;
                if (string.IsNullOrEmpty(_networkLabel)) _networkLabel = fp.Label;
            }

            try
            {
                SyncAiGenomes();
                RefreshAiSummary(_network);
            }
            catch { }

            RunCycle();
        }

        // ----------------------------------------------------------------- loop

        /// <summary>
        /// Пора ли потоку действовать: тот ли запуск и не отменён ли он.
        ///
        /// `epoch == 0` — прямой вызов `RunOnce` (CLI-проверка), вне потока:
        /// там проверять нечего.
        /// </summary>
        private bool IsCurrentRun(int epoch, CancellationToken token)
        {
            if (epoch == 0) return true;

            return _runEpoch == epoch && !token.IsCancellationRequested;
        }

        private void Loop(int epoch, CancellationToken token)
        {
            // первая проверка — через минуту после включения, чтобы обход успел подняться
            DateTime next = DateTime.Now.AddMinutes(1);

            while (_runEpoch == epoch && !token.IsCancellationRequested)
            {
                try
                {
                    // Смена сети важнее расписания: на новой сети старая стратегия
                    // может не работать вовсе, и ждать до двух проверок незачем.
                    if (TakeNetworkChange())
                    {
                        RepickForNetwork(epoch, token);
                        next = DateTime.Now.AddMinutes(Math.Max(1, CheckIntervalMinutes));
                        lock (_gate) _status.NextCheck = next;
                        continue;
                    }

                    DateTime now = DateTime.Now;
                    if (now < next)
                    {
                        lock (_gate) _status.NextCheck = next;
                        _wake.WaitOne(1000);
                        continue;
                    }

                    RunCycle(epoch, token);

                    next = DateTime.Now.AddMinutes(Math.Max(1, CheckIntervalMinutes));
                    lock (_gate) _status.NextCheck = next;
                }
                catch (Exception ex)
                {
                    // Отмена — это не ошибка цикла, а штатный выход.
                    if (!IsCurrentRun(epoch, token)) break;

                    Log.Exception("AUTO", "цикл автопилота", ex);

                    // Терминальный статус: иначе крайним остаётся «проверяю
                    // стратегию…» и в интерфейсе это висит до следующего цикла.
                    SetStatus(AutoPilotState.Failed,
                        "ошибка цикла автопилота: " + ex.Message, 0);

                    // Ждём с оглядкой на отмену: Thread.Sleep(5000) не
                    // просыпается по Stop() и держит поток ещё 5 секунд.
                    for (int i = 0; i < 5 && IsCurrentRun(epoch, token); i++)
                        _wake.WaitOne(1000);
                }
            }
        }

        // --------------------------------------------------------------- сеть

        /// <summary>
        /// Событие смены сети. Приходит из потока дебаунса NetworkWatcher, поэтому
        /// здесь только флаг и побудка: работу сделает поток автопилота.
        /// </summary>
        private void OnNetworkChanged()
        {
            _networkChangePending = true;

            try { _wake.Set(); } catch { }
        }

        /// <summary>
        /// Пришёл ли сигнал смены сети, о котором автопилот ещё не знает.
        ///
        /// Флаг ставит чужой поток, а решение принимается здесь по поколению:
        /// два сигнала подряд — это одна смена сети, а не две. Поколение при этом
        /// растёт даже тогда, когда отпечаток сети в итоге совпал («ушла и вернулась»),
        /// поэтому такой случай не выглядит как «ничего не происходило».
        /// </summary>
        private bool TakeNetworkChange()
        {
            if (!_networkChangePending) return false;
            _networkChangePending = false;

            int generation = _net.CurrentGeneration;
            if (!ShouldRepick(_seenGeneration, generation)) return false;

            _seenGeneration = generation;
            return true;
        }

        /// <summary>
        /// Изменилось ли поколение сети. Назад — не изменение: счётчик монотонный,
        /// и «2 → 1» означает, что сигнал пришёл из прошлого (или его сбросили),
        /// а не новую сеть.
        /// </summary>
        public static bool ShouldRepick(int generationBefore, int generationAfter)
        {
            return generationAfter > generationBefore;
        }

        /// <summary>
        /// Лучшая ИЗВЕСТНАЯ стратегия: максимальное среднее alpha/(alpha+beta)
        /// среди тех, по кому уже есть хотя бы одна проба.
        ///
        /// Почему не Bandit.Pick: он сэмплирует, то есть намеренно иногда берёт
        /// непроверенное. Это правильно для исследования на СВОЕЙ сети, но на
        /// новой сети эксперимент означает «опять ничего не открывается» — здесь
        /// нужна стратегия, которая уже доказала работоспособность.
        ///
        /// Почему не «лучший score»: один удачный замер 100% ничего не значит,
        /// а среднее Beta учитывает и число проб. Стратегия без проб (Probes = 0)
        /// не участвует вовсе — иначе свежая запись с alpha = 1, beta = 1 обошла бы
        /// проверенную только потому, что она новее в списке.
        ///
        /// null — данных нет, вызывающий идёт обычным циклом.
        /// </summary>
        public static string PickBestKnown(IEnumerable<StrategyStats> stats)
        {
            if (stats == null) return null;

            string best = null;
            double bestMean = double.MinValue;

            foreach (StrategyStats s in stats)
            {
                if (s == null || string.IsNullOrEmpty(s.StrategyId)) continue;
                if (s.Probes < 1) continue;

                // Beta(1,1) — стартовое значение, а не «ноль»: alpha и beta
                // не могут быть нулевыми по смыслу распределения.
                double alpha = s.Alpha > 0 ? s.Alpha : 1.0;
                double beta = s.Beta > 0 ? s.Beta : 1.0;
                double mean = alpha / (alpha + beta);

                if (mean > bestMean)
                {
                    bestMean = mean;
                    best = s.StrategyId;
                }
            }

            return best;
        }

        /// <summary>
        /// Немедленный переподбор после смены сети.
        ///
        /// Порядок: обновить сеть → взять лучшее известное для неё → переключиться.
        /// Если данных по сети нет или лучшее уже стоит — обычный цикл (проверить
        /// и, при необходимости, переключиться по бандиту).
        /// </summary>
        private void RepickForNetwork(int epoch, CancellationToken token)
        {
            string strategy;
            string network;
            lock (_gate)
            {
                strategy = _current;
                network = _network;
            }

            if (string.IsNullOrEmpty(strategy)) return;

            NetworkFingerprintInfo fp = _aiNet.Capture();
            string currentNetwork = fp.Hash;
            _networkLabel = fp.Label;

            if (!string.Equals(currentNetwork, network, StringComparison.OrdinalIgnoreCase))
            {
                Log.Info("AUTO", "сеть сменилась: " + network + " -> " + currentNetwork +
                                 " (" + fp.Label + ") — переподбираю сразу");
                lock (_gate)
                {
                    _network = currentNetwork;
                    _networkLabel = fp.Label;
                }
                network = currentNetwork;
                _aiRegistry.MarkNetworkSeen(network);
            }
            else
            {
                // Отпечаток тот же: например, Wi-Fi переподключился к тому же роутеру.
                // Правила не изменились, а перезапуск движка рвёт все соединения —
                // поэтому не трогаем, но и не ждём: обычный цикл продолжит по расписанию.
                Log.Info("AUTO", "сеть дёрнулась, отпечаток тот же (" + network +
                                 ") — стратегию не меняю");
                SetStatus(AutoPilotState.Waiting, "сеть та же — стратегия не меняется", 0);
                return;
            }

            string best = null;

            try
            {
                _zapret.EnsureStrategies();
                SyncAiGenomes();

                List<StrategyGenome> genomes = CandidateGenomes(strategy, network);
                StrategyGenome known = _aiBandit.BestKnownForNetwork(genomes, network);

                if (known != null && EnsureGenomeStrategy(known))
                {
                    best = known.StrategyId;
                    Log.Info("AIO", "лучший известный геном для сети «" + fp.Label + "»: " +
                                    known.DisplayName + " (" + known.StrategyId + ")");
                }
            }
            catch (Exception ex)
            {
                Log.Exception("AIO", "переподбор по сети", ex);
            }

            // старый ScoreStore — резерв, если реестр ИИ ещё пуст
            if (string.IsNullOrEmpty(best))
                best = PickBestKnown(_store.ForNetwork(network));

            if (string.IsNullOrEmpty(best))
            {
                Log.Info("AUTO", "по сети " + network + " статистики нет — обычный цикл");
                RunCycle(epoch, token);
                return;
            }

            if (string.Equals(best, strategy, StringComparison.OrdinalIgnoreCase))
            {
                Log.Info("AUTO", "лучшее известное для сети " + network + " уже стоит: " + best +
                                 " — проверяю");
                RunCycle(epoch, token);
                return;
            }

            if (!IsCurrentRun(epoch, token)) return;

            SetStatus(AutoPilotState.Switching, "сеть сменилась — ставлю лучшее известное: " + best, 0);

            // Смена сети — внешняя причина, поэтому бюджет переключений она не
            // тратит. Иначе два перехода «Wi-Fi → LTE → Wi-Fi» за час съедали
            // потолок, и переключение по деградации блокировалось на 30 минут,
            // хотя причина была совсем другая.
            ApplySwitch(network, strategy, best, false, token);

            try { _store.Save(); } catch { }
        }

        /// <summary>Один цикл: проверить, при необходимости переключить.</summary>
        private void RunCycle(int epoch = 0, CancellationToken token = default(CancellationToken))
        {
            if (!IsCurrentRun(epoch, token)) return;

            string strategy;
            string network;
            lock (_gate)
            {
                strategy = _current;
                network = _network;
            }

            if (string.IsNullOrEmpty(strategy)) return;

            // сеть могла смениться (дом -> мобильный интернет)
            NetworkFingerprintInfo fp = _aiNet.Capture();
            string currentNetwork = fp.Hash;
            _networkLabel = fp.Label;

            if (!string.Equals(currentNetwork, network, StringComparison.OrdinalIgnoreCase))
            {
                Log.Info("AUTO", "сеть сменилась: " + network + " -> " + currentNetwork +
                                 " (" + fp.Label + ")");
                lock (_gate)
                {
                    _network = currentNetwork;
                    _networkLabel = fp.Label;
                    network = currentNetwork;
                }
            }
            else
            {
                _aiRegistry.MarkNetworkSeen(network);
            }

            SetStatus(AutoPilotState.Probing, "проверяю стратегию…", 0);

            // проверяем против того, что реально заблокировано НА ЭТОЙ СЕТИ
            //
            // Две поправки к прежнему коду:
            //   1. базовая линия применяется только если измерена на этой же
            //      сети. Иначе цели «дом» проверялись бы на LTE, и падение
            //      объяснялось бы стратегией, а не другой сетью;
            //   2. без базовой линии берём ZapretTargets(), а НЕ DefaultTargets().
            //      В DefaultTargets есть telegram с Engine="proxy": desync его
            //      не лечит никогда, поэтому он гарантированно тянул
            //      SuccessRate вниз и вызывал ложную деградацию.
            Baseline.Snapshot baseline = Baseline.Load();

            bool baselineMatchesNetwork = baseline != null &&
                (string.IsNullOrEmpty(baseline.Network) ||
                 string.Equals(baseline.Network, network, StringComparison.OrdinalIgnoreCase));

            List<ProbeTarget> targets = baselineMatchesNetwork && baseline.Blocked.Count > 0
                ? baseline.BlockedTargets()
                : ConnectivityProbe.ZapretTargets();

            if (!baselineMatchesNetwork && baseline != null)
            {
                Log.Info("AUTO", "базовая линия снята на другой сети (" + baseline.Network +
                                 "), для " + network + " беру встроенные цели");
            }

            // ДОБОР ЦЕЛЕЙ ДО МИНИМУМА.
            //
            // Базовая линия помнит только заблокированное, и при одном
            // заблокированном сайте набор был бы из одной цели. Вывод «не
            // работает» по одной цели — лотерея (0% или 100%), поэтому раньше
            // сторож в таком случае просто молчал: каждые 20 минут «целей 1 —
            // мало», и ни данных, ни переключения. Теперь добираем
            // встроенными целями: заблокированное остаётся первым, но вывод
            // опирается на достаточное число проверок.
            int need = Math.Max(1, MinTargets);

            if (targets.Count < need)
            {
                List<ProbeTarget> all = ConnectivityProbe.ZapretTargets();
                int before = targets.Count;

                foreach (ProbeTarget t in all)
                {
                    if (targets.Count >= need) break;

                    if (!targets.Exists(x => string.Equals(x.Name, t.Name, StringComparison.OrdinalIgnoreCase)))
                        targets.Add(t);
                }

                if (targets.Count > before)
                {
                    Log.Info("AUTO", "целей было " + before + ", добрал до " +
                                     targets.Count + " встроенными");
                }
            }

            // Запоминаем, чем мерили: этим же набором проверим стратегию сразу
            // после переключения. Иначе проверка шла бы по другим целям, и
            // «стало лучше» означало бы «сравнили разное».
            _probeTargets = targets;
            _probeNetwork = network;

            ConnectivityProbe probe = new ConnectivityProbe();
            ProbeReport report = probe.CheckAll(targets, 8, 4, token);

            // Отменили, пока шла проба (человек выключил автопилот/обход):
            // ни статистику, ни переключение делать нельзя.
            if (!IsCurrentRun(epoch, token))
            {
                Log.Info("AUTO", "проба отменена — результат выбрасываю");
                return;
            }

            // СЕТЬ МОГЛА СМЕНИТЬСЯ ЗА ВРЕМЯ ПРОБЫ (8–16 с).
            //
            // Отпечаток снят до пробы, а результат писался в статистику той
            // сети, которая была ДО. Правило проекта — «сеть сменилась во время
            // пробы → пробу выбросить» — здесь не применялось: данные сети A
            // загрязнялись замерами сети B.
            NetworkFingerprintInfo afterFp = _aiNet.Capture();
            string afterNetwork = afterFp.Hash;
            if (!string.Equals(afterNetwork, network, StringComparison.OrdinalIgnoreCase))
            {
                Log.Info("AUTO", "сеть сменилась во время пробы (" + network + " -> " +
                                 afterNetwork + " / " + afterFp.Label + ") — пробу выбрасываю");
                lock (_gate)
                {
                    _network = afterNetwork;
                    _networkLabel = afterFp.Label;
                }
                return;
            }
            fp = afterFp;

            // НЕТ СЕТИ ≠ СТРАТЕГИЯ СЛОМАЛАСЬ.
            //
            // Если не пробило НИ ОДНОЙ цели, виновата либо стратегия, либо
            // отсутствие интернета вообще (провайдер, роутер, Wi-Fi отвалился).
            // Разница принципиальна: во втором случае переключение не поможет,
            // а перезапуск движка ещё и рвёт то немногое, что держится.
            //
            // Контрольная цель — сайт, который не блокируют и который zapret
            // никогда не трогает. Открылся без обхода, а наши цели нет — значит
            // дело в стратегии. Не открылся и он — сеть.
            if (report.OkCount == 0 && !HasInternet(token))
            {
                Log.Warn("AUTO", "не пробило ни одной цели, и контрольный сайт тоже недоступен — " +
                                 "это сеть, а не стратегия; не переключаю");

                // В статистику пишем, но НЕ как провал стратегии: иначе бандит
                // перестанет выбирать рабочую стратегию из-за упавшего Wi-Fi.
                SetStatus(AutoPilotState.Waiting,
                    "нет интернета (контрольный сайт недоступен) — стратегию не меняю",
                    (int)Math.Round(report.SuccessRate * 100));

                return;
            }

            bool ok = report.SuccessRate >= SuccessThreshold;
            int score = (int)Math.Round(report.SuccessRate * 100);

            _store.Register(strategy, network, ok, score, report.AvgMs,
                            ok ? "" : report.Summary());

            StrategyStats stats = _store.Get(strategy, network);

            Log.Info("AUTO", "проверка " + strategy + ": " + report.Summary() +
                             (ok ? " — работает" : " — не работает") +
                             ", неудач подряд " + stats.ConsecutiveFailures);

            // ИИ-оркестратор: та же проба ложится в историю и бандита по
            // геному; подпись отказа — причина, по которой стратегия не прошла.
            string failureSignature = ok ? null : "network_failed";
            RecordAiOutcome(strategy, network, ok, score, report, true, failureSignature);

            lock (_gate) _status.ProbesDone++;

            MaybeEvolve(fp, epoch, token);

            if (ok)
            {
                SetStatus(AutoPilotState.Waiting,
                    "работает: " + report.OkCount + "/" + report.Total + " целей", score);
                try { _store.Save(); } catch { }
                return;
            }

            // не работает — сколько раз подряд?
            if (stats.ConsecutiveFailures < Math.Max(1, FailuresBeforeSwitch))
            {
                SetStatus(AutoPilotState.Waiting,
                    "не пробило (" + report.OkCount + "/" + report.Total +
                    "), жду подтверждения (" + stats.ConsecutiveFailures + "/" + FailuresBeforeSwitch + ")",
                    score);
                return;
            }

            // пора переключаться — но не чаще, чем разрешено
            if (!SwitchAllowed(DateTime.Now, out string why))
            {
                Log.Info("AUTO", "переключение отложено: " + why);

                SetStatus(AutoPilotState.Waiting,
                    "не пробило (" + report.OkCount + "/" + report.Total + "), " +
                    "но переключение отложено: " + why, score);

                return;
            }

            SwitchToBetter(network, strategy, report, epoch, token);
            try { _store.Save(); } catch { }
        }

        /// <summary>
        /// Есть ли интернет вообще — проверка одним сайтом, который не блокируют.
        ///
        /// Нужна, чтобы отличить «стратегия перестала работать» от «сети нет».
        /// Вызывается ТОЛЬКО когда ни одна цель не пробилась, поэтому лишнего
        /// запроса в обычном цикле не делает.
        /// </summary>
        private static bool HasInternet(CancellationToken token)
        {
            try
            {
                ConnectivityProbe probe = new ConnectivityProbe();

                List<ProbeTarget> control = new List<ProbeTarget>
                {
                    // Не блокируется в РФ и не входит ни в один наш список.
                    new ProbeTarget("control", "https://example.com")
                };

                ProbeReport report = probe.CheckAll(control, 6, 1, token);

                return report.OkCount > 0;
            }
            catch
            {
                // Не смогли проверить — считаем, что сеть есть. Иначе одна
                // ошибка проверки навсегда запретила бы переключение.
                return true;
            }
        }

        /// <summary>
        /// Можно ли сейчас переключать стратегию по деградации.
        ///
        /// Два ограничения, оба про одно: перезапуск движка рвёт соединения.
        ///   * пауза после прошлого переключения (MinutesBetweenSwitches);
        ///   * потолок в час (MaxSwitchesPerHour) — на случай «прыгающей» сети,
        ///     где пауза уже прошла, а причина никуда не делась.
        ///
        /// Чистая функция по времени, чтобы её можно было проверить в selftest
        /// без сети и без запуска движка.
        /// </summary>
        public static bool SwitchAllowed(DateTime now, DateTime lastSwitch,
                                         IList<DateTime> history, int minutesBetween, int maxPerHour,
                                         out string reason)
        {
            reason = null;

            if (minutesBetween > 0 && lastSwitch != DateTime.MinValue)
            {
                // Отрицательная разница — часы перевели назад (или NTP).
                // Считать это «пауза не прошла» нельзя: сторож замирал бы на
                // всё время отката, а в причину печаталось «прошло -30 мин».
                // Считаем такие часы «прошло достаточно».
                double minutes = (now - lastSwitch).TotalMinutes;

                if (minutes >= 0 && minutes < minutesBetween)
                {
                    reason = "прошло " + (int)minutes + " мин из " + minutesBetween;
                    return false;
                }
            }

            int lastHour = 0;

            if (history != null)
            {
                for (int i = 0; i < history.Count; i++)
                {
                    double age = (now - history[i]).TotalMinutes;

                    // Запись «из будущего» (откат часов) не должна съедать
                    // потолок: иначе он срабатывает ложно и не чистится.
                    if (age >= 0 && age < 60) lastHour++;
                }
            }

            if (maxPerHour > 0 && lastHour >= maxPerHour)
            {
                reason = "уже " + lastHour + " переключений за час (потолок " + maxPerHour + ")";
                return false;
            }

            return true;
        }

        private bool SwitchAllowed(DateTime now, out string reason)
        {
            DateTime last;
            List<DateTime> history;

            lock (_gate)
            {
                last = _lastSwitchAt;
                history = new List<DateTime>(_switchLog);
            }

            return SwitchAllowed(now, last, history, MinutesBetweenSwitches, MaxSwitchesPerHour, out reason);
        }

        /// <summary>Запомнить факт переключения — для паузы и потолка.</summary>
        private void NoteSwitch(DateTime now)
        {
            lock (_gate)
            {
                _lastSwitchAt = now;
                _switchLog.Add(now);

                // Держим только последний час: список не должен расти за сутки.
                // Записи «из будущего» (откат часов) тоже выбрасываем, иначе
                // они останутся навсегда и будут ложно съедать потолок.
                for (int i = _switchLog.Count - 1; i >= 0; i--)
                {
                    double age = (now - _switchLog[i]).TotalMinutes;
                    if (age >= 60 || age < 0) _switchLog.RemoveAt(i);
                }
            }
        }

        private void SwitchToBetter(string network, string currentStrategy, ProbeReport report,
                                    int epoch, CancellationToken token)
        {
            // score, а не OkCount: это поле — процент (0..100), а число целей
            // (0..6) интерфейс показывал как «счёт».
            int score = (int)Math.Round(report.SuccessRate * 100);

            SetStatus(AutoPilotState.Switching, "подбираю другую стратегию…", score);

            _zapret.EnsureStrategies();
            SyncAiGenomes();

            // Движок стратегий, а не режим движка.
            //
            // `Settings.Current.EngineKind` может быть `"own"`, а такого
            // значения в каталоге нет: стратегии лежат под `"v1"`. Сырое
            // значение давало пустой список, и автопилот переключался наугад
            // по всему каталогу, включая стратегии чужого движка.
            string engine = ZapretService.StrategyEngineFor(Settings.Current.EngineKind);
            List<Strategy> pool = _zapret.Strategies.ByEngine(engine);
            if (pool.Count == 0) pool = new List<Strategy>(_zapret.Strategies.All);

            List<string> candidates = new List<string>();
            foreach (Strategy s in pool)
                if (!string.Equals(s.Id, currentStrategy, StringComparison.OrdinalIgnoreCase))
                    candidates.Add(s.Id);

            if (candidates.Count == 0)
            {
                SetStatus(AutoPilotState.Failed, "других стратегий нет", score);
                return;
            }

            string next = null;

            // Новый бандит ИИ: Beta-состояние по геномам, паузы после отказов
            // и исследование наименее изученных. При неудаче/пустом реестре
            // откатываемся на старый Bandit по ScoreStore.
            try
            {
                List<StrategyGenome> genomes = CandidateGenomes(currentStrategy, network);

                if (genomes.Count > 0)
                {
                    StrategyGenome picked = _aiBandit.Pick(
                        genomes, network, _aiSettings.ExplorationRatePermil);

                    if (picked != null && EnsureGenomeStrategy(picked))
                    {
                        next = picked.StrategyId;
                        Log.Info("AIO", "бандит выбрал геном: " + picked.DisplayName +
                                        " (" + picked.StrategyId + ")" +
                                        (picked.Origin == StrategyOrigin.Evolved ? " [эволюция]" : ""));
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Exception("AIO", "выбор бандита", ex);
            }

            if (string.IsNullOrEmpty(next))
                next = _bandit.Pick(candidates, _store, network);

            if (string.IsNullOrEmpty(next))
            {
                SetStatus(AutoPilotState.Failed, "не удалось выбрать стратегию", score);
                return;
            }

            ApplySwitch(network, currentStrategy, next, true, token);
        }

        /// <summary>
        /// Перезапустить движок на другой стратегии. Общий путь для «не пробило N раз»
        /// и для «сеть сменилась»: сам перезапуск одинаковый, различается только выбор.
        /// </summary>
        private void ApplySwitch(string network, string currentStrategy, string next,
                                 bool countsBudget = true, CancellationToken token = default(CancellationToken))
        {
            Log.Info("AUTO", "переключаюсь: " + currentStrategy + " -> " + next);

            // Хост гасит автопилот на событии «движок остановлен». Без этого
            // флага мы останавливали бы себя сами посреди переключения.
            _switching = true;

            try
            {
                if (token.IsCancellationRequested) return;

                _zapret.Stop();
                Thread.Sleep(1200);   // ждём выгрузки WinDivert

                // Пока ждали выгрузку, автопилот могли выключить (или человек
                // сам нажал «Выключить обход»). Тогда НЕ поднимаем движок
                // заново: именно из-за этого обход «сам включался» через
                // 5–10 секунд после выключения.
                if (token.IsCancellationRequested)
                {
                    Log.Info("AUTO", "переключение отменено после остановки движка — не запускаю " + next);
                    return;
                }

                // Запуск — через хост, если он его дал: там гейт и ветка «свой
                // движок». Прямой `_zapret.Start` терял оба слоя.
                Func<string, string> starter = Starter;

                string error = starter != null ? starter(next) : _zapret.Start(next);

                // `StartEngine` отвечает null и когда запуск УЖЕ идёт (повторный
                // запрос отклонён). Это не успех: стратегия `next` не поднялась,
                // а движок работает на прежней. Проверяем по состоянию, а не по
                // коду возврата.
                if (error == null && _zapret.State != ProtectionState.Running)
                {
                    error = "движок не перешёл в состояние «работает» (" + _zapret.State + ")";
                }

                if (error != null)
                {
                    Log.Warn("AUTO", "не удалось запустить " + next + ": " + error);
                    _store.Register(next, network, false, 0, 0, error);
                    RecordAiOutcome(next, network, false, 0, null, false, "winws_failed");
                    SetStatus(AutoPilotState.Failed, "не удалось запустить " + next, 0);
                    return;
                }

                lock (_gate) _current = next;

                // Бюджет тратит только переключение ПО ДЕГРАДАЦИИ. Смена сети —
                // внешняя причина: ограничивать её паузой бессмысленно (на новой
                // сети старая стратегия может не работать вовсе), и тратить на
                // неё часовой потолок значит блокировать настоящую деградацию.
                if (countsBudget) NoteSwitch(DateTime.Now);
                else Log.Info("AUTO", "смена сети: пауза и потолок не расходуются");

                Action<string> handler = StrategySwitched;
                if (handler != null) { try { handler(next); } catch { } }

                // ПРОВЕРКА ПОСЛЕ ПЕРЕКЛЮЧЕНИЯ.
                //
                // Раньше здесь только запускали и объявляли успех. Если новая
                // стратегия тоже не пробивает, человек узнавал об этом через
                // полный цикл (20 минут) — всё это время интернета нет, а
                // статус говорит «переключился».
                //
                // Замер стоит секунды и отвечает на единственный важный вопрос:
                // стало ли лучше. Провал записываем в статистику, чтобы бандит
                // не выбирал эту стратегию снова.
                List<ProbeTarget> targets = _probeTargets;

                // Цели могли быть сняты на ДРУГОЙ сети (сеть сменилась, и
                // RepickForNetwork вызвал переключение раньше первого цикла).
                // Проверять стратегию на сети B целями сети A — это «сравнили
                // разное», ровно то, от чего защищает Baseline.MatchesTargets.
                if (!string.Equals(_probeNetwork, network, StringComparison.OrdinalIgnoreCase))
                {
                    Log.Info("AUTO", "цели замера сняты на другой сети (" + _probeNetwork +
                                     "), для проверки беру встроенные");
                    targets = ConnectivityProbe.ZapretTargets();
                }

                if (targets != null && targets.Count > 0)
                {
                    // Дать фильтру WinDivert встать: замер сразу после Start
                    // ловит ещё не поднятый обход и объявляет рабочую стратегию
                    // провалившейся.
                    Thread.Sleep(1500);

                    if (token.IsCancellationRequested) return;

                    ConnectivityProbe probe = new ConnectivityProbe();
                    ProbeReport check = probe.CheckAll(targets, 8, 4, token);

                    if (token.IsCancellationRequested) return;

                    int checkScore = (int)Math.Round(check.SuccessRate * 100);
                    bool checkOk = check.SuccessRate >= SuccessThreshold;

                    _store.Register(next, network, checkOk, checkScore, check.AvgMs,
                                    checkOk ? "" : check.Summary());

                    RecordAiOutcome(next, network, checkOk, checkScore, check, true,
                                    checkOk ? null : "network_failed");

                    Log.Info("AUTO", "после переключения " + next + ": " + check.Summary() +
                                     (checkOk ? " — работает" : " — не пробило"));

                    SetStatus(checkOk ? AutoPilotState.Waiting : AutoPilotState.Failed,
                        checkOk
                            ? "переключился на " + next + ": " + check.OkCount + "/" + check.Total
                            : "переключился на " + next + ", но не пробило (" +
                              check.OkCount + "/" + check.Total + ")",
                        checkScore);

                    if (!checkOk && countsBudget)
                    {
                        // Пауза защищает от «дёрнули зря». Но здесь мы ДОКАЗАЛИ,
                        // что работать нечем: полные 30 минут без интернета —
                        // это не осторожность, а простой. Укорачиваем паузу до
                        // RetryCooldownMinutes; от шторма защищает часовой
                        // потолок, который не трогаем.
                        lock (_gate)
                        {
                            // Не уходим в будущее: при паузе 0 «минус пять»
                            // дало бы время впереди, и пауза стала бы вечной.
                            int back = Math.Max(0, MinutesBetweenSwitches - RetryCooldownMinutes);
                            _lastSwitchAt = DateTime.Now.AddMinutes(-back);
                        }

                        Log.Info("AUTO", "пауза сокращена до " + RetryCooldownMinutes +
                                         " мин: стратегия проверена и не пробила");
                    }

                    return;
                }

                SetStatus(AutoPilotState.Waiting, "переключился на " + next, 0);
            }
            catch (Exception ex)
            {
                Log.Exception("AUTO", "переключение", ex);
                SetStatus(AutoPilotState.Failed, ex.Message, 0);
            }
            finally
            {
                // Снимаем флаг ВСЕГДА, иначе хост перестанет гасить автопилот
                // при ручном выключении обхода.
                _switching = false;
            }
        }

        // ---------------------------------------------------------------- state

        private void SetStatus(AutoPilotState state, string message, int score)
        {
            AutoPilotStatus snapshot;

            lock (_gate)
            {
                _status.State = state;
                _status.Message = message ?? "";
                _status.Network = string.IsNullOrEmpty(_networkLabel) ? _network : _networkLabel;
                _status.CurrentStrategy = _current;
                _status.AiGeneration = _aiGeneration;
                _status.AiGenomes = _aiGenomes;
                _status.AiEvolved = _aiEvolved;
                _status.AiTop = _aiTop ?? "";
                _status.LastScore = score;
                _status.ConsecutiveFailures = string.IsNullOrEmpty(_current)
                    ? 0
                    : _store.Get(_current, _network).ConsecutiveFailures;

                _status.LastSwitchAt = _lastSwitchAt;

                // Остаток паузы — чтобы интерфейс мог показать «следующее
                // переключение не раньше чем через N мин», а не молчать.
                _status.CooldownLeftMinutes = CooldownLeft(DateTime.Now);

                snapshot = _status;
            }

            Action<AutoPilotStatus> handler = StatusChanged;
            if (handler != null) { try { handler(snapshot); } catch { } }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            try { Stop(); } catch { }

            try { _aiRegistry.Save(); } catch { }

            // Поток уже остановлен и подписка снята — можно освобождать дескрипторы.
            try { _net.Dispose(); } catch { }
            try { _wake.Dispose(); } catch { }
        }
    }
}