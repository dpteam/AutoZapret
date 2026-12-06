using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace AutoZapret.Android.Engine
{
    /// <summary>
    /// UDP-путь через движок ciadpi (SOCKS5 UDP ASSOCIATE).
    ///
    /// ЗАЧЕМ ЭТО
    ///   До этой правки весь UDP уходил напрямую (`Socks5Proxy.UdpRelay`), то
    ///   есть мимо движка. Для TCP это неважно, а для UDP означало ровно одно:
    ///   ни QUIC (YouTube, Google), ни STUN/DTLS (голос и показ экрана Discord)
    ///   обхода не получали вообще. Снаружи это «текст грузится, голос не
    ///   подключается», и виноватой выглядела стратегия.
    ///
    /// ЧТО УМЕЕТ ДВИЖОК
    ///   `refs\byedpi\proxy.c:941-948` — на `S_CMD_AUDP` при `params.udp`
    ///   вызывается `udp_associate`. `proxy.c:555-629` открывает ДВА сокета:
    ///   `ufd` (в сеть) и `cfd` (к клиенту), и отвечает
    ///   `05 00 00 01 <ip> <port>` — это и есть relay-порт.
    ///   `proxy.c:800-894` (`on_udp_tunnel`) разбирает заголовок SOCKS5,
    ///   `extend.c:812-836` (`udp_hook`) выбирает группу, а
    ///   `desync.c:706-744` (`desync_udp`) шлёт `udp_fake_count` подставных
    ///   датаграмм с TTL `dp->ttl` и только потом настоящую.
    ///
    /// ГЛАВНОЕ ОГРАНИЧЕНИЕ ДВИЖКА — ОДИН АДРЕСАТ НА АССОЦИАЦИЮ
    ///   `proxy.c:857-872`: при первой датаграмме движок делает
    ///   `connect(pair->fd, &addr, ...)` и запоминает адрес в `pair->addr`.
    ///   Второй адресат в ТОЙ ЖЕ ассоциации уже не проверяется — датаграмма
    ///   молча уходит на первый. Для голосового звонка это форма отказа:
    ///   десятки адресатов, звук уходит не туда, и в журнале тишина.
    ///   Поэтому ключ ассоциации здесь — пара (адрес, порт), а не одна
    ///   ассоциация на сессию.
    ///
    /// ЧЕГО ДВИЖОК НЕ УМЕЕТ
    ///   IPv6. При `-I 0.0.0.0` (`params.baddr` = AF_INET) `map_fix(addr, 0)`
    ///   (`proxy.c:81-100`) оставляет настоящий IPv6 как есть, и проверка
    ///   `proxy.c:861` (`params.baddr.sa.sa_family != addr.sa.sa_family`)
    ///   возвращает -1 — то есть ассоциация умирает целиком. Такой трафик
    ///   отдаём прямому пути: лучше без обхода, чем без связи.
    /// </summary>
    internal sealed class EngineUdp : IDisposable
    {
        /// <summary>
        /// Потолок одновременных ассоциаций.
        ///
        /// Каждая — это TCP-сокет управления, UDP-сокет и поток чтения, то есть
        /// три дескриптора. Звонок Discord держит 3-6 адресатов, видео по QUIC
        /// ещё несколько. 32 — с запасом; всё сверх этого вытесняет самую
        /// старую ассоциацию, а не отказывает в обслуживании.
        /// </summary>
        private const int MaxAssociations = 32;

        /// <summary>
        /// Простой, после которого ассоциация закрывается.
        ///
        /// 45 с: голос шлёт пакеты десятки раз в секунду и до таймаута не
        /// доживает, а вот брошенный QUIC-поток после закрытия вкладки иначе
        /// держал бы три дескриптора до выхода из приложения.
        /// </summary>
        private const int IdleTimeoutMs = 45000;

        /// <summary>Бюджет на подключение к движку. Он локальный, это запас.</summary>
        private const int ConnectBudgetMs = 1500;

        /// <summary>Бюджет на ответ ASSOCIATE.</summary>
        private const int ReplyBudgetMs = 1500;

        private sealed class Association
        {
            public string Key;
            public IPEndPoint Target;
            public TcpClient Control;
            public UdpClient Socket;
            public IPEndPoint Relay;
            public long LastUsed;
            public volatile bool Dead;
        }

        private readonly object _gate = new object();
        private readonly Dictionary<string, Association> _map =
            new Dictionary<string, Association>(StringComparer.Ordinal);

        private readonly int _enginePort;
        private readonly Action<IPEndPoint, byte[]> _deliver;
        private readonly Action<string> _log;

        private volatile bool _disposed;

        private long _created;
        private long _failed;
        private long _sent;
        private long _received;

        /// <summary>
        /// Счётчики «одна строка в журнал». Раздельные, а не один общий:
        /// иначе десять строк об открытых ассоциациях съедают бюджет, и
        /// сообщение о настоящей ошибке уже не печатается — снаружи «UDP
        /// молча не работает».
        /// </summary>
        private long _createNotes;

        /// <summary>Сколько раз движок закрывал ассоциацию. Только для журнала.</summary>
        private long _deadNotes;
        private long _deliverNotes;

        /// <summary>Сколько раз приём остановился на настоящей ошибке. Для журнала.</summary>
        private long _readErrors;

        /// <param name="enginePort">Порт ciadpi на 127.0.0.1 (`Config.ForwardPort`).</param>
        /// <param name="deliver">Куда отдавать ответ: (адрес отправителя, полезная нагрузка).</param>
        /// <param name="log">Журнал (`Socks5Proxy.Say`), не `Console`.</param>
        public EngineUdp(int enginePort, Action<IPEndPoint, byte[]> deliver, Action<string> log)
        {
            _enginePort = enginePort;
            _deliver = deliver;
            _log = log;
        }

        public long Sent { get { return Interlocked.Read(ref _sent); } }
        public long Received { get { return Interlocked.Read(ref _received); } }
        public long Created { get { return Interlocked.Read(ref _created); } }
        public long Failed { get { return Interlocked.Read(ref _failed); } }

        /// <summary>
        /// Отправить датаграмму через движок.
        ///
        /// `false` означает «не смог» и НЕ является ошибкой сам по себе:
        /// вызывающий обязан отправить датаграмму прямым путём. Так UDP не
        /// пропадает целиком, если движок умер или не умеет этот адрес.
        /// </summary>
        public bool TrySend(IPAddress target, int port, byte[] data, int offset, int count)
        {
            if (_disposed || target == null || _enginePort <= 0) return false;
            if (count <= 0 || offset < 0 || offset + count > data.Length) return false;

            IPAddress address = Normalize(target);

            // null — адрес, который движок обслужить не может (настоящий IPv6).
            if (address == null) return false;

            // Петля: наш же relay-порт и локальные сервисы движку не нужны.
            if (IPAddress.IsLoopback(address)) return false;

            long now = Environment.TickCount64;
            string key = address + "|" + port.ToString();

            Association assoc = Find(key, now);

            // Движок мог снять ассоциацию сам (ошибка, ICMP, перезапуск).
            // Признак дешёвый и точный: управляющий сокет читаем, а движок
            // после ответа ASSOCIATE по нему НИЧЕГО не пишет (`on_ignore`,
            // `proxy.c:599`), значит читаемость = конец связи. Без этой
            // проверки датаграммы уходили бы в закрытый relay-порт и молча
            // терялись до таймаута простоя — снаружи «звук пропал».
            if (assoc != null && IsControlClosed(assoc))
            {
                if (Interlocked.Increment(ref _deadNotes) <= 10)
                    Note("UDP через движок: ассоциация закрыта движком, открываю новую");

                Retire(assoc);
                assoc = null;
            }

            if (assoc == null)
            {
                Association fresh = Open(address, port, key);

                if (fresh == null) return false;

                assoc = Publish(key, fresh);

                if (assoc == null) return false;
            }

            byte[] packet = BuildHeader(address, port, data, offset, count);

            // ДВЕ попытки, потому что гонка здесь неизбежна.
            //
            // Поток чтения (`ReadLoop`) закрывает сокет ассоциации, когда
            // движок рвёт relay — и делает это в любой момент. Между `Find`
            // (вернул живую) и `Send` сокет может быть уже закрыт: тогда
            // приходит `ObjectDisposedException`, а датаграмма теряется.
            //
            // Замерено на Nothing A015 (Android 16, 05.12.2026): из 12
            // QUIC-датаграмм 10 падали именно так, и YouTube не получал
            // ответов вовсе — снаружи «лента не грузится» при живом TCP.
            //
            // Поэтому на закрытый сокет не сдаёмся, а открываем новую
            // ассоциацию и отправляем ещё раз. Больше двух попыток не нужно:
            // если и вторая сорвалась, дело не в гонке, а в движке.
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    // Отправляем ИМЕННО с сокета ассоциации: движок на первой
                    // датаграмме делает `connect(cfd, ...)` (`proxy.c:843`), и
                    // пакет с другого порта он уже не примет.
                    assoc.Socket.Send(packet, packet.Length, assoc.Relay);

                    assoc.LastUsed = now;

                    Interlocked.Increment(ref _sent);

                    return true;
                }
                catch (ObjectDisposedException)
                {
                    // Сокет закрыт другим потоком — это не отказ движка.
                    Retire(assoc);

                    if (attempt > 0)
                    {
                        if (Interlocked.Increment(ref _failed) <= 5)
                            Note("UDP через движок: сокет закрылся дважды подряд — " +
                                 "датаграмма уйдёт напрямую");

                        return false;
                    }

                    Association again = Open(address, port, key);

                    if (again == null) return false;

                    assoc = Publish(key, again);

                    if (assoc == null) return false;

                    continue;
                }
                catch (Exception ex)
                {
                    long failures = Interlocked.Increment(ref _failed);

                    if (failures <= 5)
                        Note("UDP через движок: отправка не удалась — " +
                             ex.GetType().Name + ": " + ex.Message + ", иду напрямую");

                    Retire(assoc);

                    return false;
                }
            }

            return false;
        }

        /// <summary>
        /// Привести адрес к тому виду, который движок примет.
        ///
        /// v4-mapped (`::ffff:a.b.c.d`) — это IPv4, и `map_fix` развернёт его
        /// сам; настоящий IPv6 вернёт `null`, потому что при `-I 0.0.0.0`
        /// движок отвергает такое семейство и рвёт ассоциацию целиком
        /// (`proxy.c:861`).
        /// </summary>
        private static IPAddress Normalize(IPAddress target)
        {
            if (target.AddressFamily == AddressFamily.InterNetwork) return target;

            if (target.IsIPv4MappedToIPv6) return target.MapToIPv4();

            return null;
        }

        /// <summary>
        /// Проверить, жив ли управляющий сокет ассоциации.
        ///
        /// Движок после ответа ASSOCIATE по нему НИЧЕГО не пишет: управляющее
        /// событие переводится в `on_ignore` (`proxy.c:599`), а закрытие
        /// ловится через `POLLRDHUP`. Значит любая читаемость = конец связи.
        /// Проверка неблокирующая (`Poll(0)`), поэтому её можно делать на
        /// каждой датаграмме.
        /// </summary>
        private static bool IsControlClosed(Association assoc)
        {
            try
            {
                // Проверка «управляющий сокет закрыт» БЕЗ блокировки и без
                // чтения.
                //
                // История:
                //   1. Сначала стояло `Poll(0, SelectRead)`, и ассоциация
                //      объявлялась мёртвой сразу: Poll возвращает true и
                //      когда ПРИШЛИ данные, а не только при закрытии.
                //   2. Потом добавил `Receive` после Poll — и получил
                //      блокировку на сокете с `ReceiveTimeout`, то есть
                //      ObjectDisposedException вместо ответа.
                //
                // Правильно: смотреть САМО состояние сокета, не трогая поток
                // данных. `Available > 0` означает «есть непрочитанные байты»,
                // что для управляющего сокета движка эквивалентно закрытию
                // (после ASSOCIATE он по нему молчит, `on_ignore`,
                // proxy.c:599). Если байтов нет — сокет жив, и это НЕ ошибка.
                if (assoc.Control == null || assoc.Control.Client == null) return true;

                Socket socket = assoc.Control.Client;

                if (!socket.Connected) return true;

                return socket.Available > 0;
            }
            catch (ObjectDisposedException)
            {
                return true;
            }
            catch (SocketException)
            {
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Найти живую ассоциацию. Просроченную снимает и гасит.</summary>
        private Association Find(string key, long now)
        {
            Association stale = null;
            Association found = null;

            lock (_gate)
            {
                Association assoc;

                if (_map.TryGetValue(key, out assoc))
                {
                    if (assoc.Dead || now - assoc.LastUsed > IdleTimeoutMs)
                    {
                        _map.Remove(key);
                        stale = assoc;
                    }
                    else
                    {
                        assoc.LastUsed = now;
                        found = assoc;
                    }
                }
            }

            // I/O (закрытие сокетов) — только вне блокировки.
            if (stale != null) Retire(stale);

            return found;
        }

        /// <summary>
        /// Положить новую ассоциацию в таблицу.
        ///
        /// Если между `Open` и этим вызовом такую же успел создать другой поток,
        /// побеждает уже лежащая, а свежую гасим: два сокета на один адресат
        /// означают, что движок соединит `cfd` с одним из них, и второй будет
        /// молча терять ответы.
        /// </summary>
        private Association Publish(string key, Association fresh)
        {
            Association existing = null;
            List<Association> evicted = null;

            lock (_gate)
            {
                Association assoc;

                // `fresh.Dead` проверяем ОБЯЗАТЕЛЬНО.
                //
                // `ReadLoop` новой ассоциации стартует внутри `Open`, ДО этого
                // вызова. Если движок успел закрыть relay, поток уже вышел и
                // поставил `Dead`. Без проверки в таблицу попадала МЁРТВАЯ
                // ассоциация, и `TrySend` падал на ней с
                // `ObjectDisposedException` — то самое «сокет закрылся дважды
                // подряд» на «свежей» ассоциации.
                if (fresh.Dead)
                {
                    existing = null;
                }
                else if (_map.TryGetValue(key, out assoc) && !assoc.Dead)
                {
                    existing = assoc;
                }
                else
                {
                    evicted = EvictLocked();

                    _map[key] = fresh;
                }
            }

            if (fresh.Dead)
            {
                Retire(fresh);

                return null;
            }

            if (existing != null)
            {
                Retire(fresh);

                return existing;
            }

            // Вытесненные гасим ПОСЛЕ блокировки: закрытие сокета — это I/O,
            // а внутри lock его быть не должно (иначе поток чтения, которому
            // нужен тот же lock, ждёт закрытия своего же сокета).
            if (evicted != null) foreach (Association a in evicted) Retire(a);

            return fresh;
        }

        /// <summary>
        /// Освободить место под новую ассоциацию. Вызывается ПОД блокировкой,
        /// поэтому ничего не закрывает — только вынимает из таблицы.
        /// </summary>
        private List<Association> EvictLocked()
        {
            List<Association> removed = null;

            while (_map.Count >= MaxAssociations)
            {
                string oldestKey = null;
                long oldest = long.MaxValue;

                foreach (KeyValuePair<string, Association> pair in _map)
                {
                    if (pair.Value.LastUsed < oldest)
                    {
                        oldest = pair.Value.LastUsed;
                        oldestKey = pair.Key;
                    }
                }

                if (oldestKey == null) break;

                if (removed == null) removed = new List<Association>();

                removed.Add(_map[oldestKey]);
                _map.Remove(oldestKey);
            }

            return removed;
        }

        /// <summary>Убрать ассоциацию из таблицы (если она там) и закрыть её.</summary>
        private void Retire(Association assoc)
        {
            if (assoc == null) return;

            assoc.Dead = true;

            lock (_gate)
            {
                Association current;

                if (_map.TryGetValue(assoc.Key, out current) && ReferenceEquals(current, assoc))
                    _map.Remove(assoc.Key);
            }

            try { assoc.Socket.Close(); } catch { }
            try { assoc.Control.Close(); } catch { }
        }

        /// <summary>
        /// Открыть ассоциацию: TCP к движку, приветствие, ASSOCIATE, UDP-сокет.
        ///
        /// Порядок обязателен: UDP-сокет создаётся ПОСЛЕ ответа, потому что до
        /// него неизвестен relay-порт, а отправить датаграмму некуда.
        /// </summary>
        private Association Open(IPAddress address, int port, string key)
        {
            TcpClient control = null;
            UdpClient socket = null;

            try
            {
                control = new TcpClient(AddressFamily.InterNetwork);

                IAsyncResult ar = control.BeginConnect(IPAddress.Loopback, _enginePort, null, null);

                if (!ar.AsyncWaitHandle.WaitOne(ConnectBudgetMs))
                {
                    try { ar.AsyncWaitHandle.Close(); } catch { }
                    control.Close();
                    return null;
                }

                try { ar.AsyncWaitHandle.Close(); } catch { }

                control.EndConnect(ar);

                control.NoDelay = true;
                control.ReceiveTimeout = ReplyBudgetMs;
                control.SendTimeout = ReplyBudgetMs;

                NetworkStream stream = control.GetStream();

                stream.Write(new byte[] { 5, 1, 0 }, 0, 3);

                byte[] hello = ReadExact(stream, 2);

                if (hello == null || hello[1] != 0)
                {
                    control.Close();
                    return null;
                }

                // 05 03 00 01 0.0.0.0 0000 — «адрес узнаешь из первой датаграммы».
                //
                // Ноль в адресе не оплошность: `udp_associate` берёт семейство
                // из dst (`proxy.c:558-560`), и при `-I 0.0.0.0` любой IPv6 в
                // запросе отвергается сразу. Настоящий адресат уходит в
                // заголовке каждой датаграммы.
                byte[] request = new byte[10];

                request[0] = 5;
                request[1] = 3;
                request[3] = 1;

                stream.Write(request, 0, request.Length);

                IPEndPoint relay;

                if (!ReadReply(stream, out relay) || relay == null)
                {
                    control.Close();
                    return null;
                }

                socket = new UdpClient(AddressFamily.InterNetwork);

                // Без protect() у UDP нет маршрута наружу: приложение исключено
                // из VPN, а `default` живёт в таблице физической сети, куда
                // ведёт fwmark. Симптом ровно один: `connect()`/`send()` падает
                // за миллисекунды, и «UDP не работает» выглядит как отказ DPI.
                Socks5Proxy.ProtectSocket(socket);

                Association assoc = new Association();

                assoc.Key = key;
                assoc.Target = new IPEndPoint(address, port);
                assoc.Control = control;
                assoc.Socket = socket;
                assoc.Relay = relay;
                assoc.LastUsed = Environment.TickCount64;

                Thread reader = new Thread(delegate () { ReadLoop(assoc); });

                reader.IsBackground = true;
                reader.Name = "udp-assoc-" + port;

                reader.Start();

                Interlocked.Increment(ref _created);

                if (Interlocked.Increment(ref _createNotes) <= 10)
                    Note("UDP через движок: " + address + ":" + port +
                         " → relay 127.0.0.1:" + relay.Port);

                return assoc;
            }
            catch (Exception ex)
            {
                long failures = Interlocked.Increment(ref _failed);

                if (failures <= 5)
                    Note("UDP через движок: ассоциация не открылась — " +
                         ex.GetType().Name + ": " + ex.Message);

                try { if (control != null) control.Close(); } catch { }
                try { if (socket != null) socket.Close(); } catch { }

                return null;
            }
        }

        /// <summary>
        /// Читать ответ ASSOCIATE. Длина зависит от ATYP, поэтому читать всегда
        /// 10 байт нельзя: хвост остался бы в потоке и пришёл клиенту мусором
        /// перед настоящими данными (та же грабля, что в `ConnectViaEngine`).
        /// </summary>
        private static bool ReadReply(NetworkStream stream, out IPEndPoint relay)
        {
            relay = null;

            byte[] head = ReadExact(stream, 4);

            if (head == null || head[1] != 0) return false;

            int length;

            switch (head[3])
            {
                case 1:
                    length = 6;      // 4 адреса + 2 порта
                    break;

                case 4:
                    length = 18;     // 16 адресов + 2 порта
                    break;

                case 3:
                    {
                        byte[] size = ReadExact(stream, 1);

                        if (size == null) return false;

                        length = size[0] + 2;
                        break;
                    }

                default:
                    return false;
            }

            byte[] tail = ReadExact(stream, length);

            if (tail == null) return false;

            int addressLength = length - 2;

            byte[] raw = new byte[addressLength];
            Buffer.BlockCopy(tail, 0, raw, 0, addressLength);

            int port = (tail[addressLength] << 8) | tail[addressLength + 1];

            try
            {
                relay = new IPEndPoint(new IPAddress(raw), port);
            }
            catch
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// Читать из relay и отдавать полезную нагрузку наверх.
        ///
        /// Заголовок ответа — тот же SOCKS5 (RSV|FRAG|ATYP|ADDR|PORT), только
        /// адрес в нём настоящий адрес отправителя. Берём именно его, а не
        /// ключ ассоциации: для connected-сокета движка они совпадают, но если
        /// сервер ответит с другого порта, клиент должен увидеть правду.
        /// </summary>
        private void ReadLoop(Association assoc)
        {
            IPEndPoint from = new IPEndPoint(IPAddress.Any, 0);

            while (!assoc.Dead && !_disposed)
            {
                byte[] packet;

                try
                {
                    packet = assoc.Socket.Receive(ref from);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException ex)
                {
                    // ВРЕМЕННЫЕ ОШИБКИ НЕ ГАСЯТ АССОЦИАЦИЮ.
                    //
                    // byedpi в своём UDP-цикле считает `ECONNREFUSED` и
                    // `EMSGSIZE` не fatal (`proxy.c:825-826`, `:887-888`) и
                    // просто продолжает. Мы же гасили ассоциацию на ЛЮБОЙ
                    // ошибке, кроме `Interrupted`.
                    //
                    // На Android `recvfrom` на UDP регулярно отдаёт
                    // `ConnectionRefused` (пришёл ICMP), `MessageSize` и
                    // `NoBufferSpaceAvailable`. Каждая такая ошибка убивала
                    // живую ассоциацию, и датаграммы переставали ходить —
                    // снаружи «голос пропал», «QUIC не работает».
                    //
                    // Замерено 05.12.2026 (Nothing A015, Android 16): из 30
                    // QUIC-датаграмм 15 уходили в «сокет закрылся дважды
                    // подряд».
                    switch (ex.SocketErrorCode)
                    {
                        case SocketError.Interrupted:
                        case SocketError.WouldBlock:
                        case SocketError.TryAgain:
                        case SocketError.ConnectionRefused:
                        case SocketError.MessageSize:
                        case SocketError.NoBufferSpaceAvailable:
                            continue;
                    }

                    // Остальное — действительно конец ассоциации. Но сказать
                    // об этом ОБЯЗАТЕЛЬНО: раньше здесь стоял голый `break`,
                    // и причина смерти ассоциации не попадала никуда.
                    if (Interlocked.Increment(ref _readErrors) <= 5)
                        Note("UDP через движок: приём остановлен — " +
                             ex.SocketErrorCode + ": " + ex.Message);

                    break;
                }
                catch
                {
                    break;
                }

                if (packet == null || packet.Length < 4) continue;

                // FRAG: фрагментацию SOCKS-датаграмм не делаем и не ждём.
                if (packet[2] != 0) continue;

                IPEndPoint source;
                int offset;

                if (!Parse(packet, out source, out offset)) continue;

                int payload = packet.Length - offset;

                if (payload <= 0) continue;

                byte[] data = new byte[payload];

                Buffer.BlockCopy(packet, offset, data, 0, payload);

                assoc.LastUsed = Environment.TickCount64;

                Interlocked.Increment(ref _received);

                try
                {
                    if (_deliver != null) _deliver(source != null ? source : assoc.Target, data);
                }
                catch (Exception ex)
                {
                    if (Interlocked.Increment(ref _deliverNotes) <= 10)
                        Note("UDP через движок: ответ не отдан клиенту — " +
                             ex.GetType().Name + ": " + ex.Message);
                }
            }

            Retire(assoc);
        }

        /// <summary>Разобрать заголовок SOCKS5-датаграммы.</summary>
        private static bool Parse(byte[] packet, out IPEndPoint source, out int offset)
        {
            source = null;
            offset = 0;

            if (packet.Length < 5) return false;
            if (packet[0] != 0 || packet[1] != 0) return false;

            int cursor;

            switch (packet[3])
            {
                case 1:
                    {
                        if (packet.Length < 10) return false;

                        byte[] raw = new byte[4];
                        Buffer.BlockCopy(packet, 4, raw, 0, 4);

                        int port = (packet[8] << 8) | packet[9];

                        source = new IPEndPoint(new IPAddress(raw), port);
                        cursor = 10;
                        break;
                    }

                case 3:
                    {
                        int length = packet[4];

                        if (packet.Length < 5 + length + 2) return false;

                        // Имя в ответе не разворачиваем: резолв — это сеть, а у
                        // нас уже есть адрес в ключе ассоциации. `source = null`
                        // означает «взять адрес ассоциации».
                        source = null;

                        cursor = 5 + length + 2;
                        break;
                    }

                case 4:
                    {
                        if (packet.Length < 22) return false;

                        byte[] raw = new byte[16];
                        Buffer.BlockCopy(packet, 4, raw, 0, 16);

                        int port = (packet[20] << 8) | packet[21];

                        source = new IPEndPoint(new IPAddress(raw), port);
                        cursor = 22;
                        break;
                    }

                default:
                    return false;
            }

            offset = cursor;

            return true;
        }

        /// <summary>
        /// Собрать датаграмму для движка: RSV(2) FRAG(1) ATYP(1) ADDR PORT payload.
        ///
        /// Один буфер, без промежуточных массивов: голос — это десятки пакетов
        /// в секунду, и лишняя копия на каждый заметна в профиле.
        /// </summary>
        private static byte[] BuildHeader(IPAddress address, int port, byte[] data, int offset, int count)
        {
            bool ipv6 = address.AddressFamily == AddressFamily.InterNetworkV6;

            byte[] raw = address.GetAddressBytes();

            int head = 4 + raw.Length + 2;

            byte[] packet = new byte[head + count];

            packet[3] = (byte)(ipv6 ? 4 : 1);

            Buffer.BlockCopy(raw, 0, packet, 4, raw.Length);

            int cursor = 4 + raw.Length;

            packet[cursor] = (byte)(port >> 8);
            packet[cursor + 1] = (byte)(port & 0xFF);

            Buffer.BlockCopy(data, offset, packet, head, count);

            return packet;
        }

        /// <summary>Прочитать ровно `count` байт или вернуть null.</summary>
        private static byte[] ReadExact(NetworkStream stream, int count)
        {
            byte[] buffer = new byte[count];
            int done = 0;

            while (done < count)
            {
                int n;

                try
                {
                    n = stream.Read(buffer, done, count - done);
                }
                catch
                {
                    return null;
                }

                if (n <= 0) return null;

                done += n;
            }

            return buffer;
        }

        private void Note(string message)
        {
            Action<string> handler = _log;

            if (handler == null) return;

            try { handler(message); } catch { }
        }

        /// <summary>Закрыть все ассоциации. Вызывается при закрытии UDP-сессии.</summary>
        public void Dispose()
        {
            _disposed = true;

            List<Association> all;

            lock (_gate)
            {
                all = new List<Association>(_map.Values);
                _map.Clear();
            }

            foreach (Association assoc in all) Retire(assoc);
        }
    }
}
