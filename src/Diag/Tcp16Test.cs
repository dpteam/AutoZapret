using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using AutoZapret.Core;

namespace AutoZapret.Diag
{
    public sealed class Tcp16Target
    {
        public string Id = "";
        public string Provider = "";
        public string Ip = "";
        public int Port = 443;
    }

    /// <summary>
    /// Что показала проверка. Три состояния вместо «прошло / не прошло»,
    /// потому что «сервер молчит» и «сервер отдал 5 КБ и замолк» — разные
    /// диагнозы: первое может быть сетью или маршрутом, второе — почти
    /// наверняка DPI, который перестаёт пропускать после N КБ.
    /// </summary>
    public enum Tcp16Verdict
    {
        /// <summary>Проверить не удалось (не тот IP, отказ в соединении).</summary>
        Unknown = 0,

        /// <summary>Поток прошёл порог — обрыва по объёму нет.</summary>
        Ok,

        /// <summary>Поток начался и оборвался до порога — это обрезка.</summary>
        Detected,

        /// <summary>Ни байта не пришло: сервер молчит, обрезки мы не видели.</summary>
        Timeout
    }

    public sealed class Tcp16Result
    {
        public string Provider = "";
        public string Ip = "";
        public int Port;

        /// <summary>Сколько байт удалось протолкнуть до обрыва.</summary>
        public int BytesSent;

        /// <summary>true = соединение пережило целевой объём.</summary>
        public bool Survived;

        /// <summary>true = похоже на блокировку по объёму (обрыв до 12 КБ).</summary>
        public bool LooksBlocked;

        /// <summary>true = ни байта не пришло, то есть это НЕ обрезка.</summary>
        public bool TimedOut;

        public Tcp16Verdict Verdict = Tcp16Verdict.Unknown;

        /// <summary>Измеренный RTT до сервера (время установки TCP), мс.</summary>
        public int RttMs;

        /// <summary>Таймаут, который был вычислен из RTT для этого прогона, мс.</summary>
        public int TimeoutMs;

        public int ElapsedMs;
        public string Detail = "";

        public string ToLine()
        {
            if (Survived) return Provider + ": пережило " + BytesSent + " Б";
            if (LooksBlocked)
                return Provider + ": ОБРЫВ на " + BytesSent + " Б (RTT " + RttMs +
                       " мс, таймаут " + TimeoutMs + " мс)";
            if (TimedOut) return Provider + ": не ответил (" + Detail + ")";
            return Provider + ": " + Detail;
        }
    }

    /// <summary>
    /// Тест «обрыв на 16-20 КБ».
    ///
    /// Суть блокировки: TCP-соединение устанавливается нормально, TLS-рукопожатие
    /// проходит, но после передачи ~16-20 КБ провайдер рвёт поток. Сайт «открывается»
    /// и висит. Ни одна проверка по коду ответа это не ловит, а desync-стратегии
    /// с seqovl как раз лечат именно это.
    ///
    /// Как тестируем:
    ///   1. TCP до IP (не домена!) — чтобы исключить блокировку по SNI;
    ///   2. замеряем время установки соединения — это RTT до сервера;
    ///   3. по keep-alive соединению шлём POST с Content-Length и доливаем
    ///      тело случайными байтами, проталкивая данные через поток;
    ///   4. смотрим, на каком объёме соединение умерло.
    ///
    /// Таймаут чтения считается от RTT (max(rtt * 3, 1.5 с)), а не берётся
    /// фиксированным. Фиксированный врал в обе стороны: на медленном канале
    /// объявлял БЛОКИРОВКУ живому, но далёкому серверу, а на быстром заставлял
    /// проверку ждать впустую.
    ///
    /// ВАЖНО: тест идёт на «голом» HTTP. TLS здесь не нужен и мешает: нам важен
    /// объём, а не содержимое. Поэтому по 443 сначала пробуем TLS-запись, а если
    /// сервер её не принимает — падаем на HTTP.
    /// </summary>
    public static class Tcp16Test
    {
        /// <summary>Меньше этого объёма обрыв не считаем блокировкой по объёму.</summary>
        public const int MinBlockKb = 12;

        /// <summary>
        /// Верхняя граница окна блокировки. Вердикт считается по нижней
        /// (12 КБ): всё, что выше порога, уже прошло точку вмешательства DPI,
        /// и «не дотянул до 36 КБ» — это про медленный канал, а не про обрыв.
        /// Оставлено как описание окна, на решение не влияет.
        /// </summary>
        public const int MaxBlockKb = 36;

        /// <summary>
        /// Нижняя граница таймаута чтения. На быстром канале RTT маленький,
        /// и «три RTT» дали бы, скажем, 60 мс — за такое время не успевает
        /// ничего даже при живом сервере. 1.5 с — это уже не «медленно»,
        /// а «не отвечает».
        /// </summary>
        public const int MinTimeoutMs = 1500;

        /// <summary>
        /// Множитель RTT. Три круга до сервера — это «медленно, но живо»:
        /// мобильная сеть и дальний сервер укладываются, а мёртвый поток
        /// (обрезка) не укладывается никогда.
        /// </summary>
        public const int RttFactor = 3;

        /// <summary>
        /// Потолок таймаута. Нужен не для точности, а чтобы одна мёртвая
        /// цель не держала весь прогон: RTT 6 с дал бы 18 с ожидания, а
        /// такой сервер для проверки уже бесполезен.
        /// </summary>
        public const int MaxTimeoutMs = 15000;

        /// <summary>Сколько всего проталкиваем.</summary>
        public const int TargetBytes = 40 * 1024;

        private const int ChunkSize = 4000;

        private static readonly Random Rng = new Random();

        /// <summary>Загружает список целей из tcp16.json (формат dpi-detector, MIT).</summary>
        public static List<Tcp16Target> LoadTargets(string path)
        {
            List<Tcp16Target> targets = new List<Tcp16Target>();

            string text = AtomicFile.ReadAllTextOrNull(path);
            if (text == null) return targets;

            // файл — массив объектов; свой Json умеет массивы, разбираем вручную
            object parsed = Json.ParseSafe(text);
            List<object> items = parsed as List<object>;
            if (items == null) return targets;

            foreach (object item in items)
            {
                Dictionary<string, object> m = item as Dictionary<string, object>;
                if (m == null) continue;

                Tcp16Target target = new Tcp16Target
                {
                    Id = Json.GetString(m, "id", ""),
                    Provider = Json.GetString(m, "provider", ""),
                    Ip = Json.GetString(m, "ip", ""),
                    Port = Json.GetInt(m, "port", 443)
                };

                if (target.Ip.Length == 0) continue;
                if (target.Provider.Length == 0) target.Provider = target.Ip;

                targets.Add(target);
            }

            return targets;
        }

        /// <summary>Встроенный список на случай, если файла нет.</summary>
        public static List<Tcp16Target> BuiltinTargets()
        {
            return new List<Tcp16Target>
            {
                new Tcp16Target { Id = "HE-01", Provider = "Hetzner", Ip = "91.98.156.82", Port = 443 },
                new Tcp16Target { Id = "CF-01", Provider = "Cloudflare", Ip = "172.67.70.222", Port = 443 },
                new Tcp16Target { Id = "CDN-02", Provider = "CDN77", Ip = "195.181.167.155", Port = 443 },
                new Tcp16Target { Id = "AK-01", Provider = "Akamai", Ip = "23.222.76.4", Port = 443 },
                new Tcp16Target { Id = "AWS-02", Provider = "AWS", Ip = "3.165.188.250", Port = 443 },
                new Tcp16Target { Id = "DO-01", Provider = "DigitalOcean", Ip = "104.131.0.1", Port = 443 }
            };
        }

        /// <summary>
        /// Таймаут чтения из измеренного RTT.
        ///
        /// Фиксированный таймаут — это два разных вранья сразу: на медленном
        /// канале он рвёт живое соединение и объявляет БЛОКИРОВКУ там, где
        /// просто медленно, а на быстром заставляет проверку ждать впустую.
        /// Поэтому считаем от RTT: max(rtt * 3, 1.5 с), с потолком.
        /// </summary>
        public static int TimeoutForRtt(int rttMs)
        {
            if (rttMs < 0) rttMs = 0;

            long ms = (long)rttMs * RttFactor;
            if (ms < MinTimeoutMs) ms = MinTimeoutMs;
            if (ms > MaxTimeoutMs) ms = MaxTimeoutMs;

            return (int)ms;
        }

        /// <summary>
        /// Решение по результату проверки. Чистая функция — без сокетов,
        /// чтобы её можно было проверить в selftest на подготовленных числах,
        /// а не «на удачной сети».
        /// </summary>
        public static Tcp16Verdict Judge(long bytesRead, int timeoutMs, int elapsedMs)
        {
            string reason;
            return Judge(bytesRead, timeoutMs, elapsedMs, out reason);
        }

        /// <summary>
        /// То же решение плюс человеческая причина в <paramref name="reason"/>.
        ///
        /// bytesRead  — сколько байт удалось протолкнуть до обрыва/остановки;
        /// timeoutMs  — таймаут, выставленный на этот прогон (он динамический);
        /// elapsedMs  — сколько длилась фаза передачи.
        ///
        /// Порог 12 КБ: блокировка по объёму — это обрыв в окне 16-20 КБ,
        /// поэтому «дошли до 12 КБ» (12 * 1024 = 12288 Б) значит, что поток
        /// прошёл мимо точки, где DPI обычно вмешивается.
        /// </summary>
        public static Tcp16Verdict Judge(long bytesRead, int timeoutMs, int elapsedMs, out string reason)
        {
            if (bytesRead >= (long)MinBlockKb * 1024)
            {
                reason = "ok";
                return Tcp16Verdict.Ok;
            }

            if (bytesRead <= 0)
            {
                // Ноль байт — это «сервер молчит», а НЕ «обрезано». Обрезка —
                // это поток, который начался и оборвался на середине; здесь
                // начинать было нечему. Смешивать их нельзя: по «обрезано»
                // человек идёт менять стратегию, а по «молчит» — проверять сеть.
                reason = elapsedMs >= timeoutMs
                    ? "не ответил за " + timeoutMs + " мс"
                    : "сервер закрыл соединение, не отдав данных";
                return Tcp16Verdict.Timeout;
            }

            // Часть данных пришла, но порог не набран. Если упёрлись в таймаут —
            // поток «завис» на середине (типично для DPI, который перестаёт
            // пропускать после N КБ). Если закрылось раньше — сервер захлопнул
            // сам. Вердикт один: поток не прошёл.
            reason = elapsedMs >= timeoutMs
                ? "зависло на " + bytesRead + " Б (таймаут " + timeoutMs + " мс)"
                : "обрыв на " + bytesRead + " Б (порог " + MinBlockKb + " КБ)";
            return Tcp16Verdict.Detected;
        }

        /// <summary>
        /// Проверяет одну цель. Возвращает результат (никогда не null).
        /// </summary>
        public static Tcp16Result Probe(Tcp16Target target, int timeoutMs)
        {
            Tcp16Result result = new Tcp16Result
            {
                Provider = target.Provider,
                Ip = target.Ip,
                Port = target.Port
            };

            Stopwatch sw = Stopwatch.StartNew();

            try
            {
                IPAddress address;
                if (!IPAddress.TryParse(target.Ip, out address))
                {
                    result.Detail = "неверный IP";
                    return result;
                }

                using (TcpClient client = new TcpClient(address.AddressFamily))
                {
                    // RTT меряем временем установки TCP: это ровно один круг
                    // до сервера. Соединение здесь всегда новое, поэтому
                    // «уже установленного» не бывает — иначе (если бы Probe
                    // работал по готовому сокету) тем же значением стало бы
                    // время до первого ответного байта.
                    Stopwatch connect = Stopwatch.StartNew();

                    IAsyncResult ar = client.BeginConnect(address, target.Port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(timeoutMs))
                    {
                        connect.Stop();
                        sw.Stop();
                        result.RttMs = (int)connect.ElapsedMilliseconds;
                        result.TimeoutMs = timeoutMs;
                        result.ElapsedMs = (int)sw.ElapsedMilliseconds;
                        result.Verdict = Tcp16Verdict.Timeout;
                        result.TimedOut = true;
                        result.Detail = "TCP таймаут (" + timeoutMs + " мс)";
                        return result;
                    }

                    try { client.EndConnect(ar); }
                    catch (SocketException ex)
                    {
                        // Отказ/сброс — это не «молчит» и не «обрезано»:
                        // данных не было вовсе, судить не о чем.
                        sw.Stop();
                        result.ElapsedMs = (int)sw.ElapsedMilliseconds;
                        result.Detail = "TCP: " + ex.SocketErrorCode;
                        return result;
                    }

                    connect.Stop();
                    result.RttMs = (int)connect.ElapsedMilliseconds;
                    if (result.RttMs < 0) result.RttMs = 0;

                    // Динамический таймаут вместо фиксированного.
                    result.TimeoutMs = TimeoutForRtt(result.RttMs);

                    client.NoDelay = true;
                    client.SendTimeout = result.TimeoutMs;
                    client.ReceiveTimeout = result.TimeoutMs;

                    using (NetworkStream stream = client.GetStream())
                    {
                        string breakReason = "";

                        // один запрос, затем доливаем тело по частям
                        string host = target.Ip;
                        string request =
                            "POST / HTTP/1.1\r\n" +
                            "Host: " + host + "\r\n" +
                            "User-Agent: Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
                            "(KHTML, like Gecko) Chrome/120.0 Safari/537.36\r\n" +
                            "Content-Type: application/octet-stream\r\n" +
                            "Content-Length: " + TargetBytes.ToString(CultureInfo.InvariantCulture) + "\r\n" +
                            "Connection: keep-alive\r\n\r\n";

                        byte[] header = Encoding.ASCII.GetBytes(request);

                        // Отдельный секундомер на фазу передачи: Judge сравнивает
                        // с таймаутом именно её, чтобы отличить «зависло на середине»
                        // от «сервер закрыл сам».
                        Stopwatch transfer = Stopwatch.StartNew();

                        try
                        {
                            stream.Write(header, 0, header.Length);
                            stream.Flush();
                            result.BytesSent = header.Length;
                        }
                        catch (Exception ex)
                        {
                            // не отдали даже заголовок: 0 байт и таймаут — это
                            // «молчит», а не «обрезано»
                            breakReason = DescribeWriteFailure(ex);
                        }

                        byte[] chunk = new byte[ChunkSize];

                        while (breakReason.Length == 0 && result.BytesSent < TargetBytes)
                        {
                            int take = Math.Min(chunk.Length, TargetBytes - result.BytesSent);

                            // случайные данные: сжимаемый нулевой поток DPI может пропустить
                            for (int i = 0; i < take; i++) chunk[i] = (byte)Rng.Next(256);

                            try
                            {
                                stream.Write(chunk, 0, take);
                                stream.Flush();
                                result.BytesSent += take;
                            }
                            catch (Exception ex)
                            {
                                // обрыв — вот это и есть то, что мы ищем
                                breakReason = DescribeWriteFailure(ex);
                                break;
                            }

                            // сервер мог ответить и закрыть — проверяем, жив ли сокет
                            if (client.Client.Poll(0, SelectMode.SelectRead))
                            {
                                if (client.Client.Available == 0)
                                {
                                    breakReason = "сервер закрыл соединение";
                                    break;
                                }

                                // есть данные — вычитываем, чтобы не блокироваться.
                                // Считаем прочитанное: 0 означает, что соединение
                                // закрыто, и дальше писать бессмысленно.
                                try
                                {
                                    byte[] sink = new byte[Math.Min(client.Client.Available, 8192)];
                                    int drained = stream.Read(sink, 0, sink.Length);

                                    if (drained <= 0)
                                    {
                                        breakReason = "сервер закрыл соединение";
                                        break;
                                    }
                                }
                                catch { }
                            }
                        }

                        transfer.Stop();
                        sw.Stop();
                        result.ElapsedMs = (int)sw.ElapsedMilliseconds;

                        // Вердикт — одной чистой функцией, чтобы логика решения
                        // не расползалась по веткам сокета и проверялась без сети.
                        string reason;
                        result.Verdict = Judge(result.BytesSent, result.TimeoutMs,
                                               (int)transfer.ElapsedMilliseconds, out reason);

                        result.Survived = result.Verdict == Tcp16Verdict.Ok;
                        result.LooksBlocked = result.Verdict == Tcp16Verdict.Detected;
                        result.TimedOut = result.Verdict == Tcp16Verdict.Timeout;

                        // reason объясняет вердикт, breakReason — что случилось
                        // с сокетом. Человеку нужны обе части.
                        result.Detail = breakReason.Length > 0 ? reason + " · " + breakReason : reason;

                        return result;
                    }
                }
            }
            catch (Exception ex)
            {
                sw.Stop();
                result.ElapsedMs = (int)sw.ElapsedMilliseconds;
                result.Detail = ex.GetType().Name + ": " + ex.Message;
                return result;
            }
        }

        /// <summary>
        /// Человеческая причина отказа записи. Ошибка сокета приходит вложенной
        /// в IOException, и без разбора наружу выходит «обрыв записи» — по нему
        /// не отличить таймаут от сброса, хотя лечатся они по-разному.
        /// </summary>
        private static string DescribeWriteFailure(Exception ex)
        {
            SocketException socket = ex as SocketException;
            if (socket == null) socket = ex.InnerException as SocketException;

            if (socket == null) return "обрыв записи";
            if (socket.SocketErrorCode == SocketError.TimedOut) return "таймаут записи";

            return "обрыв: " + socket.SocketErrorCode;
        }

        /// <summary>Проверяет несколько целей параллельно.</summary>
        public static List<Tcp16Result> ProbeAll(List<Tcp16Target> targets, int timeoutMs, int parallel)
        {
            List<Tcp16Result> results = new List<Tcp16Result>();
            if (targets == null || targets.Count == 0) return results;

            object gate = new object();
            int remaining = targets.Count;

            using (SemaphoreSlim limiter = new SemaphoreSlim(Math.Max(1, parallel)))
            {
                foreach (Tcp16Target target in targets)
                {
                    Tcp16Target captured = target;

                    System.Threading.ThreadPool.QueueUserWorkItem(delegate
                    {
                        limiter.Wait();
                        try
                        {
                            Tcp16Result r = Probe(captured, timeoutMs);
                            lock (gate) results.Add(r);
                        }
                        finally
                        {
                            limiter.Release();
                            System.Threading.Interlocked.Decrement(ref remaining);
                        }
                    });
                }

                // Дедлайн считаем по ХУДШЕМУ случаю на цель: подключение плюс
                // динамический таймаут с его потолком. Фиксированная формула
                // (timeout * 6) отбрасывала бы медленные цели по времени, а не
                // по вердикту — то есть возвращала бы ту же ошибку, от которой
                // мы уходим, только на другом уровне.
                int perTarget = Math.Max(timeoutMs, MinTimeoutMs) + MaxTimeoutMs + 1000;
                long batches = (targets.Count + Math.Max(1, parallel) - 1) / Math.Max(1, parallel);
                DateTime until = DateTime.UtcNow.AddMilliseconds(batches * perTarget + 3000);

                while (System.Threading.Volatile.Read(ref remaining) > 0 && DateTime.UtcNow < until)
                    System.Threading.Thread.Sleep(100);
            }

            results.Sort((a, b) => string.Compare(a.Provider, b.Provider, StringComparison.OrdinalIgnoreCase));
            return results;
        }

        /// <summary>
        /// Короткий вердикт по всем результатам.
        ///
        /// Молчащие цели считаются отдельно: «0 байт» — это не обрезка, и
        /// объявлять по нему блокировку по объёму значит отправлять человека
        /// менять стратегию там, где виновата сеть.
        /// </summary>
        public static string Verdict(List<Tcp16Result> results)
        {
            if (results.Count == 0) return "нет данных";

            int blocked = 0, survived = 0, silent = 0, unknown = 0;
            List<int> breakPoints = new List<int>();

            foreach (Tcp16Result r in results)
            {
                if (r.LooksBlocked) { blocked++; breakPoints.Add(r.BytesSent); }
                else if (r.Survived) survived++;
                else if (r.TimedOut) silent++;
                else unknown++;
            }

            if (blocked == 0)
            {
                if (survived > 0)
                {
                    string text = "обрыва по объёму не обнаружено (" + survived +
                                  " из " + results.Count + " прошли)";

                    // Не молчим про тех, кто не ответил: иначе «не обнаружено»
                    // читается как «проверено всё», хотя часть целей не дала
                    // ни байта.
                    if (silent > 0) text += ", " + silent + " не ответили";
                    if (unknown > 0) text += ", " + unknown + " не проверились";

                    return text;
                }

                return silent > 0
                    ? "не удалось проверить: " + silent +
                      " целей не ответили (молчание — это не обрезка по объёму)"
                    : "не удалось проверить (нет соединений)";
            }

            breakPoints.Sort();
            int median = breakPoints[breakPoints.Count / 2];

            return "ОБНАРУЖЕН обрыв по объёму: " + blocked + " из " + results.Count +
                   ", типично на " + (median / 1024) + " КБ. " +
                   "Лечится стратегиями с --dpi-desync-split-seqovl (ALT2, ALT7, general)";
        }
    }
}