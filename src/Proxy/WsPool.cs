using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Security;
using System.Net.Sockets;
using System.Threading;
using AutoZapret.Core;

namespace AutoZapret.Proxy
{
    /// <summary>
    /// Пул прогретых WebSocket-соединений к Telegram.
    ///
    /// ЗАЧЕМ
    ///   Одно соединение клиента стоит ДВУХ полных TLS-рукопожатий: до релея
    ///   и от релея до Telegram (плюс два WS-апгрейда). Telegram открывает
    ///   десятки соединений подряд, и каждое платит это заново — на медленном
    ///   канале это и есть «Соединение…» на несколько секунд.
    ///
    ///   Здесь держится несколько УЖЕ ПОДНЯТЫХ соединений на каждое
    ///   направление (DC + медиа). Новый клиент забирает готовое и сразу шлёт
    ///   свой relay_init — рукопожатия уже позади.
    ///
    /// ЧЕГО ЗДЕСЬ НЕТ
    ///   Это НЕ мультиплексирование. Соединение из пула достаётся ОДНОМУ
    ///   клиенту целиком и навсегда: внутри туннеля один obfuscated2-поток,
    ///   и двух клиентов в нём не развести. Пул — это предпрогрев, а не
    ///   разделение.
    ///
    /// ПОЧЕМУ ПРИ ПРОГРЕВЕ НЕ ШЛЁМ relay_init
    ///   Relay-init зависит не только от DC, но и от ТЕГА клиента (abridged /
    ///   intermediate / …): Telegram читает длины тем форматом, который
    ///   объявлен в init. Пока клиента нет, тег неизвестен. Поэтому прогреваем
    ///   только транспорт (TCP + TLS + WS-апгрейд), а init отправляет
    ///   вызывающий, когда клиент уже пришёл. Именно эти два рукопожатия и
    ///   стоили времени, так что экономия остаётся полной.
    ///
    /// СРОК ГОДНОСТИ
    ///   120 секунд. Соединение, которое просто лежало, могло быть закрыто
    ///   сервером (idle timeout у воркера или у kws-точки) — и узнать об этом
    ///   заранее нельзя. Просроченное закрываем и выбрасываем, а не отдаём
    ///   клиенту.
    /// </summary>
    public sealed class WsPool : IDisposable
    {
        public const int MinSize = 1;
        public const int MaxSize = 16;
        public const int DefaultSize = 4;
        public const int DefaultTtlSec = 120;

        /// <summary>Первая пауза после неудачи прогрева.</summary>
        private const int MinBackoffMs = 1000;

        /// <summary>Потолок паузы: час. Дальше ждать смысла нет — сеть меняется.</summary>
        private const int MaxBackoffMs = 60 * 60 * 1000;

        /// <summary>
        /// Пауза между созданиями соединений в одном проходе.
        ///
        /// Не косметика: четыре одновременных TLS-рукопожатия к Telegram — это
        /// рывок, который легко принять за «флуд» и получить отказ. Заодно
        /// ожидание будит поток при Stop(), поэтому выход из приложения не
        /// ждёт конца прогрева.
        /// </summary>
        private const int PerCreateDelayMs = 250;

        /// <summary>Обычное ожидание фонового потока, когда всё прогрето.</summary>
        private const int IdleWaitMs = 1000;

        /// <summary>
        /// Сколько РАЗНЫХ направлений держим одновременно.
        ///
        /// Каждое направление — это до PoolSize живых TLS-соединений. Без
        /// потолка перебор DC (1…5 плюс медиа) дал бы полсотни простаивающих
        /// сокетов к Telegram: лишний трафик, лишние сокеты в системе и
        /// подозрительная картина для сервера. На практике клиент живёт на
        /// одном-двух DC, остальные направления — старые.
        /// </summary>
        private const int MaxKeys = 4;

        /// <summary>
        /// Одно прогретое соединение.
        ///
        /// Tcp/Tls храним, чтобы закрыть их вместе с WS: у прямого пути это
        /// SslStream поверх TcpClient, у релея — только TcpClient, у публичного
        /// пула CfProxy — ни того, ни другого (там сокет живёт внутри WsClient).
        /// </summary>
        public sealed class Entry
        {
            public WsClient Ws;
            public TcpClient Tcp;
            public SslStream Tls;
            public DateTime CreatedUtc;
            public int Dc;
            public bool IsMedia;
        }

        /// <summary>Направление, которое надо прогревать, и его backoff.</summary>
        private sealed class Demand
        {
            public int Dc;
            public bool IsMedia;
            public DateTime LastAskedUtc;
            public DateTime BackoffUntil = DateTime.MinValue;
            public int BackoffMs;
        }

        private readonly Func<int, bool, Entry> _factory;
        private readonly int _size;
        private readonly int _ttlSec;

        /// <summary>Только для состояния: очередь сама по себе потокобезопасна.</summary>
        private readonly object _gate = new object();

        private readonly ConcurrentDictionary<int, ConcurrentQueue<Entry>> _queues =
            new ConcurrentDictionary<int, ConcurrentQueue<Entry>>();

        private readonly Dictionary<int, Demand> _demand = new Dictionary<int, Demand>();

        private readonly AutoResetEvent _wake = new AutoResetEvent(false);

        private volatile bool _running;
        private volatile bool _disposed;
        private Thread _thread;

        /// <summary>
        /// factory(dc, isMedia) должен поднять транспорт и вернуть соединение,
        /// которое ещё НИЧЕГО не отправляло. null — не вышло (причина уже в
        /// журнале у вызывающего).
        /// </summary>
        public WsPool(Func<int, bool, Entry> factory, int size, int ttlSec = DefaultTtlSec)
        {
            if (factory == null) throw new ArgumentNullException("factory");

            _factory = factory;
            _size = ClampSize(size);
            _ttlSec = ttlSec <= 0 ? DefaultTtlSec : ttlSec;
        }

        // ------------------------------------------------------------ состояние

        /// <summary>Сколько соединений лежит в пуле прямо сейчас.</summary>
        public int Count
        {
            get
            {
                int total = 0;

                foreach (KeyValuePair<int, ConcurrentQueue<Entry>> pair in _queues)
                    total += pair.Value.Count;

                return total;
            }
        }

        public int Size { get { return _size; } }

        public int TtlSec { get { return _ttlSec; } }

        /// <summary>Строка для журнала и проверки.</summary>
        public string StatusLine()
        {
            int keys;

            lock (_gate) keys = _demand.Count;

            return "готово " + Count + ", направлений " + keys +
                   ", до " + _size + " на направление, TTL " + _ttlSec + " с";
        }

        /// <summary>Размер в допустимых границах. Публично — чтобы проверять без сети.</summary>
        public static int ClampSize(int size)
        {
            if (size < MinSize) return MinSize;
            if (size > MaxSize) return MaxSize;
            return size;
        }

        /// <summary>
        /// Годно ли соединение, созданное в createdUtc.
        ///
        /// Ровно TTL — УЖЕ НЕ ГОДНО (`age &lt; ttl`, а не `&lt;=`). Обоснование:
        /// на границе мы не знаем, живёт сокет или сервер его только что
        /// закрыл, и цена ошибки несимметрична. Взять мёртвое — это лишний
        /// заход для клиента (он ждёт), выбросить живое — одно рукопожатие,
        /// которое фон тут же восполнит. Дешёвая сторона ошибки — выбросить.
        ///
        /// Возраст меньше нуля (часы прыгнули назад по NTP) тоже считаем
        /// негодным: иначе запись жила бы «вечно», пока время не догонит.
        ///
        /// ttlSec &lt;= 0 — пул выключен, годного нет ничего.
        /// </summary>
        public static bool IsUsable(DateTime createdUtc, DateTime nowUtc, int ttlSec)
        {
            if (ttlSec <= 0) return false;

            double age = (nowUtc - createdUtc).TotalSeconds;

            if (age < 0) return false;

            return age < ttlSec;
        }

        // --------------------------------------------------------------- запуск

        /// <summary>
        /// Запустить фоновое перезаполнение.
        ///
        /// Само по себе ничего не прогревает: до первого клиента НЕИЗВЕСТНО,
        /// какой DC ему нужен, а прогревать выдуманный DC — значит открывать
        /// соединения, о которых Telegram не просил. Направления добавляет
        /// Warmup(dc, isMedia) после handshake, дальше поток держит их полными.
        /// </summary>
        public void Warmup()
        {
            // После Dispose событие уже освобождено, и поток проснулся бы
            // мгновенно на каждой итерации — то есть крутился бы вхолостую.
            if (_disposed) return;

            lock (_gate)
            {
                if (_disposed) return;

                if (!_running)
                {
                    _running = true;

                    _thread = new Thread(FillLoop)
                    {
                        IsBackground = true,
                        Name = "ws-pool-fill"
                    };
                    _thread.Start();
                }
            }

            Signal();
        }

        /// <summary>
        /// Взять направление на обслуживание. Вызывается после того, как
        /// клиент назвал свой DC — то есть после handshake.
        /// </summary>
        public void Warmup(int dc, bool isMedia)
        {
            Warmup();

            int key = Key(dc, isMedia);
            List<Entry> trash = null;

            lock (_gate)
            {
                Demand demand;

                if (!_demand.TryGetValue(key, out demand))
                {
                    // Направлений больше потолка — выкидываем то, которое
                    // спрашивали раньше всех. Держать все DC разом незачем.
                    if (_demand.Count >= MaxKeys)
                    {
                        int victimKey = 0;
                        DateTime oldest = DateTime.MaxValue;

                        foreach (KeyValuePair<int, Demand> pair in _demand)
                        {
                            if (pair.Value.LastAskedUtc >= oldest) continue;
                            oldest = pair.Value.LastAskedUtc;
                            victimKey = pair.Key;
                        }

                        if (victimKey != 0 && victimKey != key)
                        {
                            _demand.Remove(victimKey);
                            trash = Drain(victimKey);
                        }
                    }

                    demand = new Demand { Dc = dc, IsMedia = isMedia };
                    _demand[key] = demand;
                }

                demand.LastAskedUtc = DateTime.UtcNow;

                // Направление спросили снова — значит клиент здесь, и старый
                // backoff от прошлой сети только мешает.
                demand.BackoffMs = 0;
                demand.BackoffUntil = DateTime.MinValue;
            }

            // Закрытие — вне блокировки: это системные вызовы, а под замком
            // держим только состояние.
            CloseAll(trash);

            Signal();
        }

        // ------------------------------------------------------------------ взять

        /// <summary>
        /// Забрать готовое соединение. false — пул пуст (или всё просрочено).
        ///
        /// Мёртвое соединение НЕ ошибка: молча выбрасываем и смотрим
        /// следующее. Клиент не должен узнать, что у нас был неудачный прогрев.
        /// </summary>
        public bool TryTake(int dc, bool isMedia, out WsClient ws)
        {
            TcpClient tcp;
            SslStream tls;

            return TryTake(dc, isMedia, out ws, out tcp, out tls);
        }

        /// <summary>
        /// То же, но с сокетами: вызывающий обязан закрыть их вместе с WS
        /// (у релея TLS-обёртки нет вовсе, у CfProxy нет и сокета).
        /// </summary>
        public bool TryTake(int dc, bool isMedia, out WsClient ws, out TcpClient tcp, out SslStream tls)
        {
            ws = null;
            tcp = null;
            tls = null;

            ConcurrentQueue<Entry> queue;

            if (!_queues.TryGetValue(Key(dc, isMedia), out queue)) return false;

            List<Entry> trash = new List<Entry>();
            DateTime now = DateTime.UtcNow;

            Entry entry;

            while (queue.TryDequeue(out entry))
            {
                if (entry == null) continue;

                // TTL и «сокет уже закрыт» — разные проверки, и обе нужны:
                // первая ловит то, что сервер закрыл по idle timeout, вторая —
                // то, что он закрыл секунду назад, пока запись лежала.
                if (IsUsable(entry.CreatedUtc, now, _ttlSec) && !LooksDead(entry))
                {
                    ws = entry.Ws;
                    tcp = entry.Tcp;
                    tls = entry.Tls;
                    break;
                }

                trash.Add(entry);
            }

            CloseAll(trash);

            // Попросить фон добрать: забрали — значит одного не хватает.
            Signal();

            return ws != null;
        }

        /// <summary>
        /// Похоже ли соединение на уже негодное.
        ///
        /// Проверяем СОКЕТ, а не поток: у SslStream нет «есть ли данные», а
        /// Poll(0) с SelectRead отвечает мгновенно.
        ///
        /// Читаемость трактуем как «негодно» в ЛЮБОМ случае, и это осознанно:
        /// до нашего relay_init соединение обязано молчать. Закрытие (FIN/RST)
        /// — очевидный отказ; посторонние байты — ответ воркера с ошибкой или
        /// кадр, который клиент получил бы как мусор MTProto. Единственное
        /// невинное исключение — PING, но цена ошибки несимметрична: выбросить
        /// живое соединение стоит одного рукопожатия (фон восполнит), а отдать
        /// клиенту чужие байты — это разорванная сессия и поиск причины в
        /// стратегии.
        ///
        /// Когда сокета под рукой нет (публичный пул CfProxy), остаётся TTL:
        /// придумывать проверку на закрытом потоке — значит закрывать рабочие
        /// соединения «на всякий случай».
        /// </summary>
        private static bool LooksDead(Entry entry)
        {
            if (entry.Ws == null || entry.Ws.IsClosed) return true;

            TcpClient client = entry.Tcp;

            if (client == null) return false;

            try
            {
                Socket socket = client.Client;

                if (socket == null || !socket.Connected) return true;

                return socket.Poll(0, SelectMode.SelectRead);
            }
            catch
            {
                return true;
            }
        }

        // ----------------------------------------------------------------- фон

        private void FillLoop()
        {
            while (_running)
            {
                try
                {
                    FillOnce();
                }
                catch (Exception ex)
                {
                    // Фон не имеет права уронить приложение: любой сбой здесь —
                    // это «пул не работает», а не «прокси сломался».
                    Log.Debug("PROXY", "пул WS: цикл: " + ex.GetType().Name + ": " + ex.Message);
                }

                if (!_running) break;

                WaitWake(IdleWaitMs);
            }
        }

        private void FillOnce()
        {
            List<Demand> snapshot;

            lock (_gate) snapshot = new List<Demand>(_demand.Values);

            foreach (Demand demand in snapshot)
            {
                if (!_running) return;

                if (demand.BackoffUntil > DateTime.UtcNow) continue;

                int have = TrimExpired(Key(demand.Dc, demand.IsMedia));

                while (have < _size && _running)
                {
                    Entry entry = null;

                    try
                    {
                        entry = _factory(demand.Dc, demand.IsMedia);
                    }
                    catch (Exception ex)
                    {
                        Log.Debug("PROXY", "пул WS: прогрев: " + ex.GetType().Name + ": " + ex.Message);
                    }

                    if (entry == null)
                    {
                        Backoff(demand);
                        break;
                    }

                    // Пока шло подключение, прокси могли остановить: такое
                    // соединение уже никому не нужно, и оставлять его открытым
                    // значит держать сокет после выхода из приложения.
                    if (!_running)
                    {
                        CloseAll(new List<Entry> { entry });
                        return;
                    }

                    entry.CreatedUtc = DateTime.UtcNow;

                    int key = Key(demand.Dc, demand.IsMedia);
                    bool wanted;

                    lock (_gate) wanted = _demand.ContainsKey(key);

                    // Направление вытеснили (потолок MaxKeys), пока шло
                    // подключение: такое соединение уже никому не нужно, и
                    // оставлять его в очереди — значит держать сокет, который
                    // фон больше никогда не проверит.
                    if (!wanted)
                    {
                        CloseAll(new List<Entry> { entry });
                        break;
                    }

                    lock (_gate)
                    {
                        demand.BackoffMs = 0;
                        demand.BackoffUntil = DateTime.MinValue;
                    }

                    QueueFor(key).Enqueue(entry);
                    have++;

                    // Пауза между созданиями; она же — точка отклика на Stop().
                    WaitWake(PerCreateDelayMs);
                }
            }
        }

        /// <summary>
        /// Разбудить фоновый поток.
        ///
        /// Событие могло быть уже освобождено (Dispose) — это не ошибка: пул
        /// закрывают, и будить некого. Исключение из пути подключения клиента
        /// здесь недопустимо: оно выглядело бы как отказ прокси.
        /// </summary>
        private void Signal()
        {
            try { _wake.Set(); } catch { }
        }

        /// <summary>
        /// Ждать сигнала или таймаута.
        ///
        /// true — «проснулись» (или событие уже освобождено): в обоих случаях
        /// вызывающий просто проверяет _running. Закрытое событие не должно
        /// превращаться в исключение в фоновом потоке — это команда «выходить»,
        /// а не сбой.
        /// </summary>
        private bool WaitWake(int ms)
        {
            try { return _wake.WaitOne(ms); }
            catch (ObjectDisposedException) { return true; }
            catch (Exception) { return true; }
        }

        private void Backoff(Demand demand)
        {
            int next;
            bool first;

            lock (_gate)
            {
                first = demand.BackoffMs == 0;

                next = first ? MinBackoffMs : demand.BackoffMs * 2;

                if (next > MaxBackoffMs) next = MaxBackoffMs;

                demand.BackoffMs = next;
                demand.BackoffUntil = DateTime.UtcNow.AddMilliseconds(next);
            }

            // Первый отказ — Warn: без него «пул не работает» выглядит как
            // «фича не включена». Дальше — Debug: пауза уже растёт, и писать
            // одно и то же каждый час незачем.
            string message = "пул WS: прогрев не удался, пауза " + (next / 1000) + " с";

            if (first) Log.Warn("PROXY", message);
            else Log.Debug("PROXY", message);
        }

        /// <summary>
        /// Убрать просроченное и мёртвое С НАЧАЛА очереди.
        ///
        /// Записи добавляются в порядке создания, поэтому просроченные всегда
        /// впереди — можно остановиться на первом годном и не перебирать всё.
        /// </summary>
        private int TrimExpired(int key)
        {
            ConcurrentQueue<Entry> queue;

            if (!_queues.TryGetValue(key, out queue)) return 0;

            List<Entry> trash = new List<Entry>();
            DateTime now = DateTime.UtcNow;

            Entry entry;

            while (queue.TryPeek(out entry))
            {
                if (entry != null && IsUsable(entry.CreatedUtc, now, _ttlSec) && !LooksDead(entry))
                    break;

                if (queue.TryDequeue(out entry) && entry != null) trash.Add(entry);
            }

            CloseAll(trash);

            return queue.Count;
        }

        // -------------------------------------------------------------- уборка

        /// <summary>Остановить фон и закрыть всё, что лежало в пуле.</summary>
        public void Stop()
        {
            Thread thread;

            lock (_gate)
            {
                thread = _thread;

                _running = false;
                _thread = null;

                _demand.Clear();
            }

            Signal();

            // Ждём недолго: поток фоновый, и ждать его сетевой таймаут
            // (до 25 с) при выходе из приложения нельзя — «закрыл, а оно
            // висит» выглядит как зависание.
            if (thread != null) { try { thread.Join(1500); } catch { } }

            List<Entry> all = new List<Entry>();

            foreach (int key in new List<int>(_queues.Keys))
                all.AddRange(Drain(key));

            CloseAll(all);
        }

        public void Dispose()
        {
            _disposed = true;

            try { Stop(); } catch { }

            try { _wake.Close(); } catch { }
        }

        /// <summary>Забрать всё из направления и убрать саму очередь.</summary>
        private List<Entry> Drain(int key)
        {
            List<Entry> result = new List<Entry>();

            ConcurrentQueue<Entry> queue;

            if (!_queues.TryRemove(key, out queue)) return result;

            Entry entry;

            while (queue.TryDequeue(out entry))
                if (entry != null) result.Add(entry);

            return result;
        }

        private ConcurrentQueue<Entry> QueueFor(int key)
        {
            return _queues.GetOrAdd(key, delegate(int unused) { return new ConcurrentQueue<Entry>(); });
        }

        private static void CloseAll(List<Entry> entries)
        {
            if (entries == null) return;

            foreach (Entry entry in entries)
            {
                if (entry == null) continue;

                try { if (entry.Ws != null) entry.Ws.Close(); } catch { }
                try { if (entry.Tls != null) entry.Tls.Dispose(); } catch { }
                try { if (entry.Tcp != null) entry.Tcp.Close(); } catch { }
            }
        }

        /// <summary>Ключ направления: DC + медиа. DC 203 — отдельный, как в DcTable.</summary>
        private static int Key(int dc, bool isMedia)
        {
            return dc * 2 + (isMedia ? 1 : 0);
        }
    }
}
