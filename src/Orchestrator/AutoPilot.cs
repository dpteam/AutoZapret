using System;
using System.Collections.Generic;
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
    ///   * генетической эволюции стратегий: она меняет аргументы winws,
    ///     а непроверенная комбинация легко ломает обход полностью. Перебор
    ///     готовых 44 стратегий даёт почти тот же эффект без этого риска.
    ///
    /// Антифлаппинг обязателен: одна турбулентная проба не должна ронять
    /// рабочую стратегию. Порог — 2 неудачи подряд и успех < 50%.
    /// </summary>
    public sealed class AutoPilot : IDisposable
    {
        private readonly ZapretService _zapret;
        private readonly ScoreStore _store;
        private readonly Bandit _bandit;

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
        }

        /// <summary>Интервал проверки в минутах.</summary>
        public int CheckIntervalMinutes = 20;

        /// <summary>Сколько неудач подряд терпим перед переключением.</summary>
        public int FailuresBeforeSwitch = 2;

        /// <summary>Порог «стратегия работает» — доля успешных целей.</summary>
        public double SuccessThreshold = 0.5;

        public event Action<AutoPilotStatus> StatusChanged;

        /// <summary>Стратегия сменилась (нужно обновить настройки и UI).</summary>
        public event Action<string> StrategySwitched;

        public bool IsRunning { get { return _running; } }

        public AutoPilotStatus Status
        {
            get { lock (_gate) return _status; }
        }

        // ---------------------------------------------------------------- start

        public void Start(string strategyId)
        {
            Thread thread;

            lock (_gate)
            {
                if (_running) return;

                _current = strategyId ?? "";
                _network = NetworkFingerprint.Hash();
                _running = true;
                _networkChangePending = false;

                // Сигналы, пришедшие до включения, уже не новость: иначе первое же
                // событие сети сразу после старта выглядело бы как смена сети.
                _seenGeneration = _net.CurrentGeneration;

                thread = new Thread(Loop)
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

            thread.Start();

            Log.Info("AUTO", "автопилот запущен, сеть " + _network + ", стратегия " + strategyId);
            SetStatus(AutoPilotState.Waiting, "автопилот включён", 0);
        }

        public void Stop()
        {
            Thread thread;

            lock (_gate)
            {
                if (!_running) return;
                _running = false;
                thread = _thread;
                _thread = null;
            }

            // Сначала снимаем подписку: NetworkChange — статическое событие, и
            // обработчик, оставшийся после выключения, будил бы остановленный
            // автопилот (а после закрытия окна — падал бы).
            try { _net.Changed -= OnNetworkChanged; } catch { }
            try { _net.Stop(); } catch { }

            try { _wake.Set(); } catch { }   // чтобы поток не досыпал секунду

            try { if (thread != null) thread.Join(3000); } catch { }

            try { _store.Save(); } catch { }

            Log.Info("AUTO", "автопилот остановлен");
            SetStatus(AutoPilotState.Off, "автопилот выключен", 0);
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
            lock (_gate)
            {
                if (string.IsNullOrEmpty(_current)) _current = strategyId ?? "";
                if (string.IsNullOrEmpty(_network)) _network = NetworkFingerprint.Hash();
            }

            RunCycle();
        }

        // ----------------------------------------------------------------- loop

        private void Loop()
        {
            // первая проверка — через минуту после включения, чтобы обход успел подняться
            DateTime next = DateTime.Now.AddMinutes(1);

            while (_running)
            {
                try
                {
                    // Смена сети важнее расписания: на новой сети старая стратегия
                    // может не работать вовсе, и ждать до двух проверок незачем.
                    if (TakeNetworkChange())
                    {
                        RepickForNetwork();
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

                    RunCycle();

                    next = DateTime.Now.AddMinutes(Math.Max(1, CheckIntervalMinutes));
                    lock (_gate) _status.NextCheck = next;
                }
                catch (Exception ex)
                {
                    Log.Exception("AUTO", "цикл автопилота", ex);
                    Thread.Sleep(5000);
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
        private void RepickForNetwork()
        {
            string strategy;
            string network;
            lock (_gate)
            {
                strategy = _current;
                network = _network;
            }

            if (string.IsNullOrEmpty(strategy)) return;

            string currentNetwork = NetworkFingerprint.Hash();
            if (!string.Equals(currentNetwork, network, StringComparison.OrdinalIgnoreCase))
            {
                Log.Info("AUTO", "сеть сменилась: " + network + " -> " + currentNetwork +
                                 " — переподбираю сразу");
                lock (_gate) _network = currentNetwork;
                network = currentNetwork;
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

            string best = PickBestKnown(_store.ForNetwork(network));

            if (string.IsNullOrEmpty(best))
            {
                Log.Info("AUTO", "по сети " + network + " статистики нет — обычный цикл");
                RunCycle();
                return;
            }

            if (string.Equals(best, strategy, StringComparison.OrdinalIgnoreCase))
            {
                Log.Info("AUTO", "лучшее известное для сети " + network + " уже стоит: " + best +
                                 " — проверяю");
                RunCycle();
                return;
            }

            SetStatus(AutoPilotState.Switching, "сеть сменилась — ставлю лучшее известное: " + best, 0);
            ApplySwitch(network, strategy, best);

            try { _store.Save(); } catch { }
        }

        /// <summary>Один цикл: проверить, при необходимости переключить.</summary>
        private void RunCycle()
        {
            string strategy;
            string network;
            lock (_gate)
            {
                strategy = _current;
                network = _network;
            }

            if (string.IsNullOrEmpty(strategy)) return;

            // сеть могла смениться (дом -> мобильный интернет)
            string currentNetwork = NetworkFingerprint.Hash();
            if (!string.Equals(currentNetwork, network, StringComparison.OrdinalIgnoreCase))
            {
                Log.Info("AUTO", "сеть сменилась: " + network + " -> " + currentNetwork);
                lock (_gate)
                {
                    _network = currentNetwork;
                    network = currentNetwork;
                }
            }

            SetStatus(AutoPilotState.Probing, "проверяю стратегию…", 0);

            // проверяем против того, что реально заблокировано
            Baseline.Snapshot baseline = Baseline.Load();
            List<ProbeTarget> targets = baseline != null && baseline.Blocked.Count > 0
                ? baseline.BlockedTargets()
                : ConnectivityProbe.DefaultTargets();

            ConnectivityProbe probe = new ConnectivityProbe();
            ProbeReport report = probe.CheckAll(targets, 8, 4);

            bool ok = report.SuccessRate >= SuccessThreshold;
            int score = (int)Math.Round(report.SuccessRate * 100);

            _store.Register(strategy, network, ok, score, report.AvgMs,
                            ok ? "" : report.Summary());

            StrategyStats stats = _store.Get(strategy, network);

            Log.Info("AUTO", "проверка " + strategy + ": " + report.Summary() +
                             (ok ? " — работает" : " — не работает") +
                             ", неудач подряд " + stats.ConsecutiveFailures);

            lock (_gate) _status.ProbesDone++;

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

            // пора переключаться
            SwitchToBetter(network, strategy, report);
            try { _store.Save(); } catch { }
        }

        private void SwitchToBetter(string network, string currentStrategy, ProbeReport report)
        {
            SetStatus(AutoPilotState.Switching, "подбираю другую стратегию…", report.OkCount);

            _zapret.EnsureStrategies();

            string engine = Settings.Current.EngineKind;
            List<Strategy> pool = _zapret.Strategies.ByEngine(engine);
            if (pool.Count == 0) pool = new List<Strategy>(_zapret.Strategies.All);

            List<string> candidates = new List<string>();
            foreach (Strategy s in pool)
                if (!string.Equals(s.Id, currentStrategy, StringComparison.OrdinalIgnoreCase))
                    candidates.Add(s.Id);

            if (candidates.Count == 0)
            {
                SetStatus(AutoPilotState.Failed, "других стратегий нет", report.OkCount);
                return;
            }

            string next = _bandit.Pick(candidates, _store, network);
            if (string.IsNullOrEmpty(next))
            {
                SetStatus(AutoPilotState.Failed, "не удалось выбрать стратегию", report.OkCount);
                return;
            }

            ApplySwitch(network, currentStrategy, next);
        }

        /// <summary>
        /// Перезапустить движок на другой стратегии. Общий путь для «не пробило N раз»
        /// и для «сеть сменилась»: сам перезапуск одинаковый, различается только выбор.
        /// </summary>
        private void ApplySwitch(string network, string currentStrategy, string next)
        {
            Log.Info("AUTO", "переключаюсь: " + currentStrategy + " -> " + next);

            try
            {
                _zapret.Stop();
                Thread.Sleep(1200);   // ждём выгрузки WinDivert

                string error = _zapret.Start(next);
                if (error != null)
                {
                    Log.Warn("AUTO", "не удалось запустить " + next + ": " + error);
                    _store.Register(next, network, false, 0, 0, error);
                    SetStatus(AutoPilotState.Failed, "не удалось запустить " + next, 0);
                    return;
                }

                lock (_gate) _current = next;

                Action<string> handler = StrategySwitched;
                if (handler != null) { try { handler(next); } catch { } }

                SetStatus(AutoPilotState.Waiting, "переключился на " + next, 0);
            }
            catch (Exception ex)
            {
                Log.Exception("AUTO", "переключение", ex);
                SetStatus(AutoPilotState.Failed, ex.Message, 0);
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
                _status.Network = _network;
                _status.CurrentStrategy = _current;
                _status.LastScore = score;
                _status.ConsecutiveFailures = string.IsNullOrEmpty(_current)
                    ? 0
                    : _store.Get(_current, _network).ConsecutiveFailures;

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

            // Поток уже остановлен и подписка снята — можно освобождать дескрипторы.
            try { _net.Dispose(); } catch { }
            try { _wake.Dispose(); } catch { }
        }
    }
}