using System;
using System.Net.NetworkInformation;
using System.Threading;
using AutoZapret.Core;

namespace AutoZapret.Orchestrator
{
    /// <summary>
    /// Следит за сменой сети и сообщает об этом один раз на «дёргание».
    ///
    /// Зачем вообще: автопилот проверял сеть только по расписанию (раз в 20 минут)
    /// и переключал стратегию после двух неудач подряд. Переезд «дом → LTE» стоил
    /// человеку до 40 минут, в течение которых обход включён, а сайты не открываются.
    /// Смена сети известна системе сразу — её и слушаем.
    ///
    /// Почему дебаунс: NetworkChange сыплет событиями пачками. При переходе на LTE
    /// приходит 4-6 сигналов подряд (адрес снят, интерфейс погас, поднялся новый,
    /// адрес получен), и без паузы автопилот перезапускал бы движок шесть раз.
    /// Каждый перезапуск — это разрыв всех соединений и выгрузка/загрузка WinDivert,
    /// то есть «починили» выглядело бы хуже, чем «не трогали».
    ///
    /// Почему счётчик поколений растёт ДО дебаунса: «ушла и вернулась» — это тоже
    /// событие (человек вышел из зоны Wi-Fi и вернулся), но отпечаток сети у него
    /// совпадёт с прежним. Сравнивай мы только отпечаток — такой случай неотличим
    /// от «ничего не происходило», и автопилот промолчал бы. Поколение считает
    /// сами сигналы, поэтому «было 2, стало 5» видно всегда.
    ///
    /// Обработчик события приходит из ЧУЖОГО потока: он только увеличивает счётчик
    /// и метку времени. Никакого I/O, логов и блокировок — иначе мы задержим
    /// системный поток, который в этот момент обходит все сетевые интерфейсы.
    /// </summary>
    public sealed class NetworkWatcher : IDisposable
    {
        /// <summary>
        /// Пауза тишины перед сообщением, мс. Поле, а не константа: selftest
        /// проверяет дебаунс и не должен ждать три секунды на каждую проверку.
        /// </summary>
        public int DebounceMs = 3000;

        private readonly object _gate = new object();

        private Thread _thread;
        private volatile bool _running;
        private volatile bool _disposed;

        private bool _addressHooked;
        private bool _availabilityHooked;

        /// <summary>Счётчик сигналов. Растёт сразу, до дебаунса.</summary>
        private int _generation;

        /// <summary>Момент последнего сигнала (монотонные мс, не часы: их можно перевести).</summary>
        private long _lastSignalMs;

        /// <summary>Поколение, о котором уже сообщили. Пишет только поток дебаунса.</summary>
        private int _announced;

        /// <summary>Сеть изменилась (после паузы тишины). Приходит из потока дебаунса.</summary>
        public event Action Changed;

        /// <summary>Сколько сигналов пришло. Сравнивать «до» и «после» — так ловится смена сети.</summary>
        public int Generation
        {
            get { return Volatile.Read(ref _generation); }
        }

        /// <summary>
        /// То же значение под именем, которое читает автопилот: «поколение сети сейчас».
        /// Отдельное имя нужно, чтобы в коде вызывающего было видно смысл, а не счётчик.
        /// </summary>
        public int CurrentGeneration
        {
            get { return Generation; }
        }

        public bool IsRunning
        {
            get { return _running; }
        }

        // ---------------------------------------------------------------- start

        /// <summary>Подписаться на события системы и запустить дебаунс.</summary>
        public void Start()
        {
            StartCore(true);
        }

        /// <summary>
        /// То же, но БЕЗ подписки на NetworkChange.
        ///
        /// Нужно selftest-у: дебаунс проверяется вызовом <see cref="NotifySignal"/>,
        /// а настоящая подписка сделала бы тест зависимым от того, дёрнется ли
        /// реальная сеть в эти две секунды (на CI с виртуальным адаптером — дёрнется).
        /// </summary>
        internal void StartWithoutSubscription()
        {
            StartCore(false);
        }

        private void StartCore(bool subscribe)
        {
            lock (_gate)
            {
                if (_disposed) return;

                if (subscribe)
                {
                    // Две подписки независимы: если вторая бросит, первую всё равно
                    // надо будет снять в Stop(), поэтому и флагов два.
                    if (!_addressHooked)
                    {
                        try
                        {
                            NetworkChange.NetworkAddressChanged += OnAddressChanged;
                            _addressHooked = true;
                        }
                        catch (Exception ex)
                        {
                            Log.Warn("NET", "не удалось слушать смену адреса: " + ex.Message);
                        }
                    }

                    if (!_availabilityHooked)
                    {
                        try
                        {
                            NetworkChange.NetworkAvailabilityChanged += OnAvailabilityChanged;
                            _availabilityHooked = true;
                        }
                        catch (Exception ex)
                        {
                            Log.Warn("NET", "не удалось слушать доступность сети: " + ex.Message);
                        }
                    }
                }

                if (_thread != null) return;

                // Сигналы, пришедшие до запуска, уже не новость: иначе первое же
                // событие после Start выглядело бы как «сеть только что сменилась».
                _announced = Volatile.Read(ref _generation);

                _running = true;
                _thread = new Thread(Loop)
                {
                    IsBackground = true,
                    Name = "net-watch"
                };
                _thread.Start();
            }
        }

        public void Stop()
        {
            Thread thread;

            lock (_gate)
            {
                Unsubscribe();
                _running = false;
                thread = _thread;
                _thread = null;
            }

            // Поток спит не дольше 100 мс, но ждать его надо: иначе событие
            // может прийти уже после закрытия окна.
            try { if (thread != null) thread.Join(1500); } catch { }
        }

        /// <summary>
        /// Подписку обязательно снимать: NetworkChange — СТАТИЧЕСКОЕ событие.
        /// Забытый обработчик держит объект живым после закрытия окна, а при
        /// выходе из процесса вызовется на уже освобождённых ресурсах.
        /// </summary>
        private void Unsubscribe()
        {
            if (_addressHooked)
            {
                try { NetworkChange.NetworkAddressChanged -= OnAddressChanged; } catch { }
                _addressHooked = false;
            }

            if (_availabilityHooked)
            {
                try { NetworkChange.NetworkAvailabilityChanged -= OnAvailabilityChanged; } catch { }
                _availabilityHooked = false;
            }
        }

        // ------------------------------------------------------------- signals

        private void OnAddressChanged(object sender, EventArgs e)
        {
            NotifySignal();
        }

        private void OnAvailabilityChanged(object sender, NetworkAvailabilityEventArgs e)
        {
            NotifySignal();
        }

        /// <summary>
        /// Отметить сигнал. Вызывается из чужого потока, поэтому: только счётчик
        /// и метка времени, без блокировок и без работы.
        /// </summary>
        public void NotifySignal()
        {
            // Сначала метка, потом поколение: поток дебаунса, увидев новое поколение,
            // обязан увидеть и свежую метку, иначе решит, что тишина уже наступила.
            Volatile.Write(ref _lastSignalMs, Environment.TickCount64);
            Interlocked.Increment(ref _generation);
        }

        // ---------------------------------------------------------------- loop

        private void Loop()
        {
            while (_running)
            {
                try
                {
                    int generation = Volatile.Read(ref _generation);

                    if (generation != _announced)
                    {
                        long idle = Environment.TickCount64 - Volatile.Read(ref _lastSignalMs);

                        if (idle >= Math.Max(0, DebounceMs))
                        {
                            // Отмечаем ДО вызова: если обработчик бросит, сигнал
                            // не должен повторяться каждые 100 мс бесконечно.
                            _announced = generation;

                            Log.Info("NET", "сеть изменилась, поколение " + generation);

                            Action handler = Changed;
                            if (handler != null)
                            {
                                try { handler(); }
                                catch (Exception ex) { Log.Exception("NET", "обработчик смены сети", ex); }
                            }

                            continue;   // мог прийти новый сигнал — проверим сразу
                        }
                    }

                    Thread.Sleep(100);
                }
                catch (Exception ex)
                {
                    Log.Exception("NET", "дебаунс сети", ex);
                    Thread.Sleep(500);
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            try { Stop(); } catch { }
        }
    }
}
