using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using AutoZapret.Core;
using AutoZapret.Lists;

namespace AutoZapret.Diag
{
    /// <summary>
    /// Цель из `assets/diag/tcp16.json`, вместе с её ASN.
    ///
    /// Свой тип, а не Tcp16Target: у того нет поля ASN, а добавлять его —
    /// значит менять файл, который сверен с апстримом `dpi-detector`.
    /// Поэтому ASN читается здесь, из того же JSON, и никого не трогает.
    /// </summary>
    public sealed class WhiteSniTarget
    {
        /// <summary>Номер ASN только цифрами: в JSON он бывает с пометкой «☆».</summary>
        public string Asn = "";

        public string Id = "";
        public string Provider = "";
        public string Ip = "";
        public int Port = 443;
    }

    /// <summary>Цели одного ASN. Список, а не Dictionary: порядок нужен стабильный.</summary>
    public sealed class WhiteSniGroup
    {
        public string Asn = "";
        public List<WhiteSniTarget> Targets = new List<WhiteSniTarget>();
    }

    /// <summary>Результат «годится ли эта цель для перебора SNI».</summary>
    public sealed class WhiteSniProbe
    {
        public WhiteSniTarget Target;

        /// <summary>Время установки TCP — один круг до сервера, мс.</summary>
        public int RttMs;

        /// <summary>true = TCP установился, судить о цели можно.</summary>
        public bool Connected;

        /// <summary>true = поток оборвался до порога, то есть обрезка воспроизвелась.</summary>
        public bool Blocked;

        public string Detail = "";
    }

    /// <summary>Итог по одному ASN: нашлось ли имя, которое DPI пропускает.</summary>
    public sealed class WhiteSniResult
    {
        public string Asn = "";
        public string Provider = "";
        public string Ip = "";
        public string Sni = "";
        public int RttMs;

        /// <summary>true = найден «белый» SNI для этого ASN.</summary>
        public bool Found;

        /// <summary>true = перебор прерван человеком (это не провал).</summary>
        public bool Cancelled;

        public string Detail = "";
    }

    /// <summary>
    /// Подбор «белых» SNI по ASN: какое имя DPI пропускает для конкретной
    /// автономной системы.
    ///
    /// Зачем это нужно. DPI решает по имени из ClientHello, а не по адресу
    /// сервера. Для AS15169 (Google) или AS13335 (Cloudflare) часто находится
    /// домен, который проходит без обхода вообще. Если его знать, его можно
    /// подставить в `--dpi-desync-fake-tls` или `hostfakesplit host=...` —
    /// и DPI увидит безобидное имя там, где ждал запрещённое.
    ///
    /// Как ищем:
    ///   1. берём цели из tcp16.json и группируем по ASN;
    ///   2. внутри ASN выбираем цель с МИНИМАЛЬНЫМ RTT, на которой
    ///      воспроизводится обрыв по объёму (обрезка 16-20 КБ) — это значит,
    ///      что DPI на этом маршруте действительно работает и его можно
    ///      спрашивать;
    ///   3. перебираем кандидатов батчами по 5 и берём первое имя, после
    ///      которого сервер ответил хоть чем-то.
    ///
    /// Почему «ответил хоть чем-то» — это признак «пропустил». Нам не нужен
    /// успешный TLS: цель — чужой адрес (например, anycast Cloudflare),
    /// и на SNI `gosuslugi.ru` она честно ответит alert или сертификатом не
    /// для этого имени. Важно другое: ответ пришёл. Если DPI блокирует имя,
    /// ответа не будет вовсе — соединение рвётся RST или молчит до таймаута.
    /// Поэтому сертификат здесь не проверяется: проверяется ПРОХОДИМОСТЬ,
    /// а не подлинность.
    ///
    /// Результат — данные, не код: `assets/diag/white-sni.txt`, строка
    /// `<asn> <sni>`. Новый найденный SNI — это запись в файле, а не ветка
    /// `if (asn == "13335")`.
    /// </summary>
    public static class WhiteSni
    {
        /// <summary>
        /// Размер батча. Пять — компромисс: одно имя на медленном канале
        /// проверяется до таймаута, и батч из пяти уже даёт заметный шаг,
        /// но ещё не превращает «остановить» в «ждать полминуты».
        /// </summary>
        public const int MaxBatch = 5;

        /// <summary>
        /// Порог обрыва, КБ. Тот же, что у Tcp16Test: DPI вмешивается в окне
        /// 16-20 КБ, поэтому «дошли до 12 КБ» значит, что поток прошёл мимо
        /// точки вмешательства.
        /// </summary>
        public const int MinBlockKb = 12;

        /// <summary>Сколько проталкиваем, чтобы увидеть обрыв.</summary>
        public const int TargetBytes = 40 * 1024;

        private const int ChunkSize = 4000;

        /// <summary>Сколько целей одного ASN проверяем одновременно.</summary>
        private const int TargetParallel = 4;

        private static readonly Random Rng = new Random();

        /// <summary>
        /// Стартовый набор кандидатов — российские домены.
        ///
        /// Почему именно российские: DPI внутри России их не блокирует по
        /// определению — это свои сервисы, и их блокировка сломала бы всё
        /// вокруг. Значит имя из этого набора проходит мимо фильтра, и его
        /// можно подставить в фейк: DPI увидит «безобидное» имя и пропустит
        /// рукопожатие. Набор — только семена для перебора, а не гарантия:
        /// что имя реально проходит для конкретного ASN, показывает замер,
        /// а не этот список.
        /// </summary>
        public static readonly string[] StarterList =
        {
            "gosuslugi.ru",
            "vk.com",
            "yandex.ru",
            "mail.ru",
            "sberbank.ru",
            "wildberries.ru",
            "ozon.ru",
            "avito.ru",
            "kinopoisk.ru",
            "ria.ru",
            "tass.ru",
            "mos.ru",
            "nalog.gov.ru",
            "rt.ru",
            "mts.ru",
            "beeline.ru",
            "megafon.ru",
            "tele2.ru"
        };

        /// <summary>
        /// Файл с белыми SNI. Он же — стартовый список кандидатов: имена
        /// в нём живут рядом с результатами, потому что это одна база знаний,
        /// а не два файла, которые разъезжаются.
        /// </summary>
        public static string ListPath
        {
            get { return Path.Combine(Paths.BaseDir, "assets", "diag", "white-sni.txt"); }
        }

        // ------------------------------------------------------------------ цели

        /// <summary>
        /// Загружает цели из tcp16.json. Свой разбор, потому что нужен ASN,
        /// которого нет в Tcp16Target.
        /// </summary>
        public static List<WhiteSniTarget> LoadTargets(string path)
        {
            List<WhiteSniTarget> targets = new List<WhiteSniTarget>();

            string text = AtomicFile.ReadAllTextOrNull(path);
            if (text == null) return targets;

            object parsed = Json.ParseSafe(text);
            List<object> items = parsed as List<object>;
            if (items == null) return targets;

            foreach (object item in items)
            {
                Dictionary<string, object> map = item as Dictionary<string, object>;
                if (map == null) continue;

                WhiteSniTarget target = new WhiteSniTarget
                {
                    Asn = NormalizeAsn(Json.GetString(map, "asn", "")),
                    Id = Json.GetString(map, "id", ""),
                    Provider = Json.GetString(map, "provider", ""),
                    Ip = Json.GetString(map, "ip", ""),
                    Port = Json.GetInt(map, "port", 443)
                };

                // Без ASN цель бесполезна: перебирать «вообще для всех» — это
                // 43 группы на 18 имён, то есть тот же перебор без ответа.
                if (target.Asn.Length == 0) continue;
                if (target.Ip.Length == 0) continue;
                if (target.Provider.Length == 0) target.Provider = target.Ip;

                targets.Add(target);
            }

            return targets;
        }

        /// <summary>
        /// «24940☆» и «AS15169» -> «24940» и «15169».
        ///
        /// Пометка «☆» в апстриме означает «крупная anycast-сеть», но для
        /// группировки это мусор: без нормализации один и тот же ASN попал бы
        /// в две группы, и перебор пошёл бы дважды.
        /// </summary>
        public static string NormalizeAsn(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";

            StringBuilder sb = new StringBuilder(raw.Length);
            foreach (char c in raw)
            {
                if (c >= '0' && c <= '9') sb.Append(c);
            }

            return sb.ToString();
        }

        /// <summary>Группирует цели по ASN и сортирует группы по номеру.</summary>
        public static List<WhiteSniGroup> GroupByAsn(List<WhiteSniTarget> targets)
        {
            List<WhiteSniGroup> groups = new List<WhiteSniGroup>();
            if (targets == null) return groups;

            Dictionary<string, WhiteSniGroup> map =
                new Dictionary<string, WhiteSniGroup>(StringComparer.Ordinal);

            foreach (WhiteSniTarget target in targets)
            {
                if (target == null) continue;

                string asn = NormalizeAsn(target.Asn);
                if (asn.Length == 0) continue;

                WhiteSniGroup group;
                if (!map.TryGetValue(asn, out group))
                {
                    group = new WhiteSniGroup { Asn = asn };
                    map[asn] = group;
                    groups.Add(group);
                }

                group.Targets.Add(target);
            }

            groups.Sort(CompareGroups);
            return groups;
        }

        private static int CompareGroups(WhiteSniGroup a, WhiteSniGroup b)
        {
            return CompareAsn(a.Asn, b.Asn);
        }

        /// <summary>
        /// Сортировка по НОМЕРУ, а не по строке: иначе 13335 встал бы перед
        /// 8987, и отчёт выглядел бы случайным.
        /// </summary>
        private static int CompareAsn(string a, string b)
        {
            long x, y;
            bool okX = long.TryParse(a, NumberStyles.Integer, CultureInfo.InvariantCulture, out x);
            bool okY = long.TryParse(b, NumberStyles.Integer, CultureInfo.InvariantCulture, out y);

            if (okX && okY)
            {
                if (x == y) return 0;
                return x < y ? -1 : 1;
            }

            if (okX != okY) return okX ? -1 : 1;
            return string.Compare(a, b, StringComparison.Ordinal);
        }

        // -------------------------------------------------------------- батчи

        /// <summary>
        /// Берёт до `size` имён из начала списка, но не больше MaxBatch.
        ///
        /// Верхняя граница жёсткая и встроена в саму функцию, а не в вызывающий
        /// код: «проверяем батчами по 5» — это про то, сколько окон таймаута
        /// человек согласен ждать, и обойти её снаружи не должно быть можно.
        /// Дубли и пустые строки отбрасываются: иначе одно и то же имя
        /// проверялось бы дважды, а отчёт показывал бы два «ответа».
        /// </summary>
        public static List<string> PickBatch(IEnumerable<string> left, int size)
        {
            List<string> batch = new List<string>();
            if (left == null || size <= 0) return batch;

            if (size > MaxBatch) size = MaxBatch;

            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string raw in left)
            {
                if (batch.Count >= size) break;

                string sni = NormalizeName(raw);
                if (sni.Length == 0) continue;
                if (seen.Contains(sni)) continue;

                seen.Add(sni);
                batch.Add(sni);
            }

            return batch;
        }

        /// <summary>Имя без пробелов, регистра и хвостовой точки: так его видит DPI.</summary>
        public static string NormalizeName(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";

            string v = value.Trim().ToLowerInvariant();
            while (v.EndsWith(".", StringComparison.Ordinal)) v = v.Substring(0, v.Length - 1);
            return v;
        }

        /// <summary>
        /// Обычный домен: без масок и исключений.
        ///
        /// `HostlistManager.IsValidDomain` принимает `*.domain` и `!domain` —
        /// для списков это правильно, а в SNI такое уходит в ClientHello
        /// литералом, и DPI видит звёздочку. Поэтому проверка строже.
        /// </summary>
        public static bool IsPlainDomain(string value)
        {
            string v = NormalizeName(value);
            if (v.Length == 0 || v.Length > 253) return false;
            if (v.IndexOf('*') >= 0 || v.IndexOf('!') >= 0) return false;
            if (v.IndexOf(' ') >= 0) return false;

            return HostlistManager.IsValidDomain(v);
        }

        // ------------------------------------------------------------- файл

        /// <summary>
        /// Кандидаты из файла: всё, что годится как SNI.
        ///
        /// В файле два вида строк — имя и результат `<asn> <sni>`. Оба дают
        /// кандидатов: имя, найденное для одного ASN, годится и для другого —
        /// набор заблокированных целей у каждого провайдера свой, поэтому
        /// заранее сказать «это уже проверено» нельзя.
        /// </summary>
        public static List<string> LoadCandidates(string path)
        {
            string text = AtomicFile.ReadAllTextOrNull(path);
            if (text == null) return new List<string>();
            return ParseCandidates(text);
        }

        /// <summary>То же из текста — чтобы проверять разбор без файла.</summary>
        public static List<string> ParseCandidates(string text)
        {
            List<string> result = new List<string>();
            if (string.IsNullOrEmpty(text)) return result;

            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string rawLine in SplitLines(text))
            {
                string line = rawLine.Trim();
                if (line.Length == 0) continue;
                if (line.StartsWith("#", StringComparison.Ordinal)) continue;

                string candidate = CandidateFromLine(line);
                if (candidate.Length == 0) continue;
                if (seen.Contains(candidate)) continue;

                seen.Add(candidate);
                result.Add(candidate);
            }

            return result;
        }

        /// <summary>
        /// Результаты из файла: `<asn> -> <sni>`.
        ///
        /// Строки, которые не разобрались, молча пропускаются: файл правит
        /// человек, и одна кривая строка не должна отменять остальные.
        /// </summary>
        public static Dictionary<string, string> ParseResults(string text)
        {
            Dictionary<string, string> map =
                new Dictionary<string, string>(StringComparer.Ordinal);

            if (string.IsNullOrEmpty(text)) return map;

            foreach (string rawLine in SplitLines(text))
            {
                string line = rawLine.Trim();
                if (line.Length == 0) continue;
                if (line.StartsWith("#", StringComparison.Ordinal)) continue;

                string[] parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2) continue;

                // Первое поле — номер ASN: «13335» или «AS13335». Всё остальное
                // (например, имя домена) — не результат, иначе файл,
                // загруженный обратно, выдумал бы запись для ASN «gosuslugi».
                string asnField = parts[0].Trim();
                string asn = NormalizeAsn(asnField);
                if (asn.Length == 0) continue;

                string bare = asnField.StartsWith("AS", StringComparison.OrdinalIgnoreCase)
                    ? asnField.Substring(2)
                    : asnField;

                if (bare.Length != asn.Length) continue;

                string sni = NormalizeName(parts[1]);
                if (!IsPlainDomain(sni)) continue;

                map[asn] = sni;
            }

            return map;
        }

        private static string CandidateFromLine(string line)
        {
            // Сначала пробуем «результат»: `<asn> <sni>`.
            string[] parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                string sni = NormalizeName(parts[1]);
                if (IsPlainDomain(sni) && NormalizeAsn(parts[0]).Length > 0) return sni;
            }

            string single = NormalizeName(line);
            return IsPlainDomain(single) ? single : "";
        }

        private static List<string> SplitLines(string text)
        {
            List<string> lines = new List<string>();
            if (string.IsNullOrEmpty(text)) return lines;

            foreach (string line in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
                lines.Add(line);

            return lines;
        }

        /// <summary>
        /// Строки результата: заголовок и по строке `<asn> <sni>` на найденное.
        ///
        /// Только найденное: «для AS13335 не нашлось» — это не запись, а
        /// отсутствие записи. Иначе файл, загруженный обратно, утверждал бы,
        /// что имя есть, и его подставили бы в фейк без проверки.
        /// </summary>
        public static string ToText(List<WhiteSniResult> results)
        {
            StringBuilder sb = new StringBuilder();

            sb.Append("# Белые SNI по ASN: <asn> <sni>.\n");
            sb.Append("# Строка без ASN — кандидат для перебора. Файл правится руками.\n");

            List<WhiteSniResult> found = new List<WhiteSniResult>();
            if (results != null)
            {
                foreach (WhiteSniResult r in results)
                {
                    if (r == null || !r.Found) continue;
                    if (r.Sni.Length == 0) continue;
                    found.Add(r);
                }
            }

            found.Sort(delegate(WhiteSniResult a, WhiteSniResult b)
            {
                return CompareAsn(a.Asn, b.Asn);
            });

            foreach (WhiteSniResult r in found)
                sb.Append(r.Asn).Append(' ').Append(r.Sni).Append('\n');

            return sb.ToString();
        }

        /// <summary>Записывает результаты. Кодировка без BOM: это данные, а не UI.</summary>
        public static bool SaveResults(List<WhiteSniResult> results, string path)
        {
            if (string.IsNullOrEmpty(path)) return false;

            try
            {
                AtomicFile.WriteAllText(path, ToText(results), new UTF8Encoding(false));
                return true;
            }
            catch (Exception ex)
            {
                Log.Warn("DIAG", "не удалось записать белые SNI: " + ex.Message);
                return false;
            }
        }

        // -------------------------------------------------------------- замеры

        /// <summary>
        /// Проверяет одну цель: жив ли TCP и воспроизводится ли обрыв по объёму.
        ///
        /// Повторяет суть Tcp16Test.Probe, но не вызывает его: Tcp16Test.cs не
        /// входит в Linux-проект, а WhiteSni.cs входит — прямая зависимость
        /// сломала бы сборку на Linux. Здесь нужна только одна величина
        /// (сколько байт ушло до обрыва), поэтому код короче и не тянет
        /// за собой вердикты и отчётность.
        /// </summary>
        public static WhiteSniProbe ProbeTarget(WhiteSniTarget target, int timeoutMs)
        {
            WhiteSniProbe probe = new WhiteSniProbe { Target = target };
            if (target == null) { probe.Detail = "нет цели"; return probe; }

            IPAddress address;
            if (!IPAddress.TryParse(target.Ip, out address))
            {
                probe.Detail = "неверный IP";
                return probe;
            }

            try
            {
                using (TcpClient client = new TcpClient(address.AddressFamily))
                {
                    Stopwatch connect = Stopwatch.StartNew();
                    IAsyncResult ar = client.BeginConnect(address, target.Port, null, null);

                    if (!ar.AsyncWaitHandle.WaitOne(timeoutMs))
                    {
                        connect.Stop();
                        probe.RttMs = (int)connect.ElapsedMilliseconds;
                        probe.Detail = "TCP таймаут";
                        return probe;
                    }

                    try { client.EndConnect(ar); }
                    catch (SocketException ex)
                    {
                        probe.Detail = "TCP: " + ex.SocketErrorCode;
                        return probe;
                    }

                    connect.Stop();
                    probe.RttMs = (int)connect.ElapsedMilliseconds;
                    if (probe.RttMs < 0) probe.RttMs = 0;
                    probe.Connected = true;

                    client.NoDelay = true;
                    client.SendTimeout = timeoutMs;
                    client.ReceiveTimeout = timeoutMs;

                    using (NetworkStream stream = client.GetStream())
                    {
                        string request =
                            "POST / HTTP/1.1\r\n" +
                            "Host: " + target.Ip + "\r\n" +
                            "User-Agent: Mozilla/5.0 (Windows NT 10.0; Win64; x64)\r\n" +
                            "Content-Type: application/octet-stream\r\n" +
                            "Content-Length: " + TargetBytes.ToString(CultureInfo.InvariantCulture) + "\r\n" +
                            "Connection: keep-alive\r\n\r\n";

                        int sent = 0;
                        bool timedOut = false;

                        try
                        {
                            byte[] header = Encoding.ASCII.GetBytes(request);
                            stream.Write(header, 0, header.Length);
                            stream.Flush();
                            sent = header.Length;
                        }
                        catch (Exception ex)
                        {
                            timedOut = IsTimeout(ex);
                        }

                        byte[] chunk = new byte[ChunkSize];

                        while (!timedOut && sent < TargetBytes)
                        {
                            int take = Math.Min(chunk.Length, TargetBytes - sent);
                            for (int i = 0; i < take; i++) chunk[i] = (byte)Rng.Next(256);

                            try
                            {
                                stream.Write(chunk, 0, take);
                                stream.Flush();
                                sent += take;
                            }
                            catch (Exception ex)
                            {
                                timedOut = IsTimeout(ex);
                                break;
                            }

                            // Сервер мог ответить и закрыть — тогда писать дальше
                            // бессмысленно, но это не обрыв по объёму.
                            if (client.Client.Poll(0, SelectMode.SelectRead))
                            {
                                if (client.Client.Available == 0) break;

                                try
                                {
                                    byte[] sink = new byte[Math.Min(client.Client.Available, 8192)];
                                    if (stream.Read(sink, 0, sink.Length) <= 0) break;
                                }
                                catch { }
                            }
                        }

                        // Таймаут записи — это «медленно», а не «обрезано»:
                        // объявить его обрывом значит отправить человека искать
                        // DPI там, где виноват канал.
                        probe.Blocked = !timedOut && sent < MinBlockKb * 1024;
                        probe.Detail = probe.Blocked
                            ? "обрыв на " + sent + " Б"
                            : (timedOut ? "таймаут записи" : "пережило " + sent + " Б");
                    }
                }
            }
            catch (Exception ex)
            {
                probe.Detail = ex.GetType().Name + ": " + ex.Message;
            }

            return probe;
        }

        private static bool IsTimeout(Exception ex)
        {
            SocketException socket = ex as SocketException;
            if (socket == null) socket = ex.InnerException as SocketException;
            if (socket == null) return false;

            return socket.SocketErrorCode == SocketError.TimedOut;
        }

        /// <summary>Проверяет цели одного ASN параллельно (по TargetParallel).</summary>
        public static List<WhiteSniProbe> ProbeTargets(List<WhiteSniTarget> targets,
                                                       int timeoutMs, int parallel)
        {
            List<WhiteSniProbe> probes = new List<WhiteSniProbe>();
            if (targets == null || targets.Count == 0) return probes;

            int width = Math.Max(1, parallel);
            object gate = new object();
            int remaining = targets.Count;

            using (SemaphoreSlim limiter = new SemaphoreSlim(width))
            {
                foreach (WhiteSniTarget target in targets)
                {
                    WhiteSniTarget captured = target;

                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        limiter.Wait();
                        try
                        {
                            WhiteSniProbe probe = ProbeTarget(captured, timeoutMs);
                            lock (gate) probes.Add(probe);
                        }
                        finally
                        {
                            limiter.Release();
                            Interlocked.Decrement(ref remaining);
                        }
                    });
                }

                // Дедлайн по худшему случаю: подключение плюс запись под
                // таймаутом. Без него одна мёртвая цель держала бы весь ASN.
                long batches = (targets.Count + width - 1) / width;
                DateTime until = DateTime.UtcNow.AddMilliseconds(batches * (timeoutMs + 2000L) + 3000);

                while (Volatile.Read(ref remaining) > 0 && DateTime.UtcNow < until)
                    Thread.Sleep(50);
            }

            return probes;
        }

        /// <summary>
        /// Выбирает цель для перебора: минимальный RTT среди тех, где обрыв
        /// воспроизвёлся.
        ///
        /// Минимальный RTT — не прихоть: таймаут проверки SNI считается от
        /// него, и далёкая цель превращает перебор 18 имён в полчаса. Если
        /// обрыва нет ни на одной цели, берём просто самую быструю из
        /// отозвавшихся: имя, которое DPI пропускает, всё равно полезно знать,
        /// даже когда обрезка не воспроизвелась.
        ///
        /// Чистая функция: без сокетов, чтобы проверялось в selftest на
        /// подготовленных числах, а не «на удачной сети».
        /// </summary>
        public static WhiteSniProbe PickTarget(List<WhiteSniProbe> probes)
        {
            if (probes == null) return null;

            WhiteSniProbe best = null;

            foreach (WhiteSniProbe probe in probes)
            {
                if (probe == null || !probe.Connected) continue;

                if (probe.Blocked)
                {
                    if (best == null || !best.Blocked || probe.RttMs < best.RttMs) best = probe;
                    continue;
                }

                if (best == null) best = probe;
                else if (!best.Blocked && probe.RttMs < best.RttMs) best = probe;
            }

            return best;
        }

        /// <summary>
        /// Собирает TLS ClientHello с нужным SNI.
        ///
        /// Своими руками, а не через SslStream: SslStream проверяет сертификат
        /// и имя, а нам нужен сам факт ответа. Свой ClientHello ещё и честнее —
        /// DPI разбирает ровно то, что мы отправили, без прослойки .NET,
        /// которая может что-то переставить.
        ///
        /// Версия — TLS 1.2 в заголовке записи, поддерживаемые версии
        /// объявлены расширением (1.3 и 1.2). Этого достаточно, чтобы живой
        /// сервер ответил ServerHello или alert — и то и другое означает, что
        /// DPI имя пропустил.
        /// </summary>
        public static byte[] BuildClientHello(string sni)
        {
            string host = NormalizeName(sni);
            byte[] name = Encoding.ASCII.GetBytes(host);

            List<byte> extensions = new List<byte>();

            // server_name
            int listLen = name.Length + 3;
            int sniLen = listLen + 2;
            extensions.Add(0x00); extensions.Add(0x00);
            extensions.Add((byte)(sniLen >> 8)); extensions.Add((byte)(sniLen & 0xFF));
            extensions.Add((byte)(listLen >> 8)); extensions.Add((byte)(listLen & 0xFF));
            extensions.Add(0x00);
            extensions.Add((byte)(name.Length >> 8)); extensions.Add((byte)(name.Length & 0xFF));
            extensions.AddRange(name);

            // supported_groups: x25519, secp256r1
            extensions.AddRange(new byte[] { 0x00, 0x0A, 0x00, 0x06, 0x00, 0x04, 0x00, 0x1D, 0x00, 0x17 });
            // ec_point_formats: uncompressed
            extensions.AddRange(new byte[] { 0x00, 0x0B, 0x00, 0x02, 0x01, 0x00 });
            // signature_algorithms: rsa_pkcs1_sha256, ecdsa_secp256r1_sha256, rsa_pss_rsae_sha256
            extensions.AddRange(new byte[] { 0x00, 0x0D, 0x00, 0x08, 0x00, 0x06, 0x04, 0x01, 0x04, 0x03, 0x08, 0x04 });
            // supported_versions: TLS 1.3, TLS 1.2
            extensions.AddRange(new byte[] { 0x00, 0x2B, 0x00, 0x05, 0x04, 0x03, 0x04, 0x03, 0x03 });

            List<byte> body = new List<byte>();
            body.AddRange(new byte[] { 0x03, 0x03 });   // legacy_version = TLS 1.2

            byte[] random = new byte[32];
            Rng.NextBytes(random);
            body.AddRange(random);

            body.Add(0x00);                              // session id: пусто
            body.AddRange(new byte[] { 0x00, 0x04, 0x13, 0x01, 0x13, 0x02 }); // шифры
            body.AddRange(new byte[] { 0x01, 0x00 });    // сжатие: null

            body.Add((byte)(extensions.Count >> 8));
            body.Add((byte)(extensions.Count & 0xFF));
            body.AddRange(extensions);

            byte[] handshake = new byte[4 + body.Count];
            handshake[0] = 0x01;                          // ClientHello
            handshake[1] = (byte)((body.Count >> 16) & 0xFF);
            handshake[2] = (byte)((body.Count >> 8) & 0xFF);
            handshake[3] = (byte)(body.Count & 0xFF);
            body.CopyTo(handshake, 4);

            byte[] hello = new byte[5 + handshake.Length];
            hello[0] = 0x16;                              // handshake
            hello[1] = 0x03; hello[2] = 0x01;             // TLS 1.0 в записи
            hello[3] = (byte)((handshake.Length >> 8) & 0xFF);
            hello[4] = (byte)(handshake.Length & 0xFF);
            handshake.CopyTo(hello, 5);

            return hello;
        }

        /// <summary>
        /// Пробует одно имя: отправили ClientHello с этим SNI — пришёл ли ответ.
        ///
        /// Ответ — это ServerHello, alert или что угодно ещё: важно, что DPI
        /// не съел пакет. Сертификат не проверяем (и это осознанно): цель —
        /// чужой адрес, и правильного сертификата для нашего имени там нет.
        /// </summary>
        public static bool ProbeSni(WhiteSniTarget target, string sni, int timeoutMs, out string detail)
        {
            detail = "";
            if (target == null) { detail = "нет цели"; return false; }

            string host = NormalizeName(sni);
            if (!IsPlainDomain(host))
            {
                detail = "неверное имя";
                return false;
            }

            IPAddress address;
            if (!IPAddress.TryParse(target.Ip, out address))
            {
                detail = "неверный IP";
                return false;
            }

            try
            {
                using (TcpClient client = new TcpClient(address.AddressFamily))
                {
                    IAsyncResult ar = client.BeginConnect(address, target.Port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(timeoutMs))
                    {
                        detail = "TCP не ответил";
                        return false;
                    }

                    try { client.EndConnect(ar); }
                    catch (SocketException ex)
                    {
                        detail = "TCP: " + ex.SocketErrorCode;
                        return false;
                    }

                    client.NoDelay = true;
                    client.ReceiveTimeout = timeoutMs;
                    client.SendTimeout = timeoutMs;

                    using (NetworkStream stream = client.GetStream())
                    {
                        byte[] request = target.Port == 80
                            ? Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: " + host +
                                                      "\r\nUser-Agent: Mozilla/5.0\r\nConnection: close\r\n\r\n")
                            : BuildClientHello(host);

                        try
                        {
                            stream.Write(request, 0, request.Length);
                            stream.Flush();
                        }
                        catch (Exception ex)
                        {
                            detail = "не отправилось: " + (IsTimeout(ex) ? "таймаут" : "обрыв");
                            return false;
                        }

                        byte[] buffer = new byte[256];

                        try
                        {
                            int read = stream.Read(buffer, 0, buffer.Length);
                            if (read > 0) return true;

                            detail = "сервер закрыл соединение без ответа";
                            return false;
                        }
                        catch (Exception ex)
                        {
                            detail = IsTimeout(ex) ? "ответа нет (таймаут)" : "сброс";
                            return false;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                detail = ex.GetType().Name;
                return false;
            }
        }

        /// <summary>
        /// Перебор одного батча. Батч идёт параллельно, а ответ берётся по
        /// порядку списка — так «первый OK» значит первое имя из батча, а не
        /// то, чей поток успел раньше: иначе результат зависел бы от загрузки
        /// машины и не повторялся.
        /// </summary>
        public static string ProbeBatch(WhiteSniTarget target, List<string> batch,
                                        int timeoutMs, CancellationToken token)
        {
            if (target == null || batch == null || batch.Count == 0) return null;

            bool[] ok = new bool[batch.Count];
            int remaining = batch.Count;

            using (ManualResetEventSlim done = new ManualResetEventSlim(false))
            {
                for (int i = 0; i < batch.Count; i++)
                {
                    int index = i;

                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        try
                        {
                            if (token.IsCancellationRequested) return;

                            string detail;
                            ok[index] = ProbeSni(target, batch[index], timeoutMs, out detail);
                        }
                        finally
                        {
                            if (Interlocked.Decrement(ref remaining) == 0) done.Set();
                        }
                    });
                }

                // Ждём с запасом: сокет может ответить на миллисекунду позже
                // своего таймаута, и «не дождались» выглядело бы как «имя
                // не прошло» — то есть как результат, которого нет.
                done.Wait(timeoutMs + 3000);
            }

            for (int i = 0; i < batch.Count; i++)
                if (ok[i]) return batch[i];

            return null;
        }

        // -------------------------------------------------------------- прогон

        /// <summary>
        /// Подбирает белые SNI по всем ASN из списка целей.
        ///
        /// Порядок для каждого ASN: выбрать цель (минимальный RTT с обрывом),
        /// затем перебирать кандидатов батчами по 5, пока не найдётся первое
        /// имя, на которое сервер ответил.
        ///
        /// Отмена — не провал: уже найденное остаётся в результатах, а
        /// `Cancelled` говорит, что перебор не закончен. Иначе человек,
        /// нажавший «Остановить», получил бы «не удалось» и решил, что метод
        /// не работает.
        /// </summary>
        public static List<WhiteSniResult> Run(List<WhiteSniTarget> targets,
                                               List<string> candidates,
                                               int timeoutMs,
                                               CancellationToken token,
                                               Action<string> progress)
        {
            List<WhiteSniResult> results = new List<WhiteSniResult>();
            List<WhiteSniGroup> groups = GroupByAsn(targets);

            // Кандидаты без дублей: батч дедуплицирует сам, но оставленный
            // в очереди дубль вернулся бы в следующем батче и перебор
            // крутился бы на нём до отмены.
            List<string> left = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (candidates != null)
            {
                foreach (string raw in candidates)
                {
                    string sni = NormalizeName(raw);
                    if (!IsPlainDomain(sni)) continue;
                    if (seen.Contains(sni)) continue;
                    seen.Add(sni);
                    left.Add(sni);
                }
            }

            foreach (WhiteSniGroup group in groups)
            {
                if (token.IsCancellationRequested) break;

                WhiteSniResult result = new WhiteSniResult { Asn = group.Asn };

                List<WhiteSniProbe> probes = ProbeTargets(group.Targets, timeoutMs, TargetParallel);
                WhiteSniProbe pick = PickTarget(probes);

                if (pick == null)
                {
                    result.Detail = "ни одна цель не ответила";
                    results.Add(result);
                    Report(progress, group.Asn + ": цели не ответили");
                    continue;
                }

                result.Provider = pick.Target.Provider;
                result.Ip = pick.Target.Ip;
                result.RttMs = pick.RttMs;

                if (!pick.Blocked)
                    result.Detail = "обрыв по объёму не воспроизвёлся";

                List<string> queue = new List<string>(left);

                while (queue.Count > 0 && !token.IsCancellationRequested)
                {
                    List<string> batch = PickBatch(queue, MaxBatch);
                    if (batch.Count == 0) break;

                    Report(progress, group.Asn + " (" + pick.Target.Provider + "): " +
                                     batch.Count + " имён, " + batch[0] + "…");

                    string found = ProbeBatch(pick.Target, batch, timeoutMs, token);

                    foreach (string used in batch) queue.Remove(used);

                    if (found != null)
                    {
                        result.Sni = found;
                        result.Found = true;
                        break;
                    }
                }

                if (token.IsCancellationRequested && !result.Found) result.Cancelled = true;

                results.Add(result);
                Report(progress, group.Asn + ": " + (result.Found ? result.Sni : "не найдено"));
            }

            return results;
        }

        private static void Report(Action<string> progress, string line)
        {
            if (progress == null) return;
            try { progress(line); }
            catch { }
        }

        /// <summary>
        /// Итог одной строкой: сколько ASN получили имя, сколько остались без.
        ///
        /// Пустой результат и «все цели молчали» — разные вещи, и в отчёте
        /// это разные слова: первое значит «перебор не запускался».
        /// </summary>
        public static string Summary(List<WhiteSniResult> results)
        {
            if (results == null || results.Count == 0) return "нет данных";

            int found = 0, cancelled = 0;
            foreach (WhiteSniResult r in results)
            {
                if (r.Found) found++;
                else if (r.Cancelled) cancelled++;
            }

            string text = "белых SNI найдено для " + found + " из " + results.Count + " ASN";
            if (cancelled > 0) text += ", перебор остановлен для " + cancelled;
            return text;
        }
    }
}
