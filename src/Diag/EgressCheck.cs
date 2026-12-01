using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using AutoZapret.Core;

namespace AutoZapret.Diag
{
    /// <summary>
    /// Положительный признак перехвата DNS.
    ///
    /// ЗАЧЕМ ЭТО ОТДЕЛЬНО ОТ DnsCheck
    ///   DnsCheck умеет доказывать подмену только «от обратного»: ответ — заглушка
    ///   (0.0.0.0, 198.18/15, приватный), или системный DNS молчит, а DoH отвечает.
    ///   Всё остальное он честно называет «адреса разные — может быть geo-DNS».
    ///   То есть у нас нет способа сказать «да, вот здесь сидит перехватчик»:
    ///   провайдер, который аккуратно проксирует запросы к 8.8.8.8 и возвращает
    ///   правдоподобные адреса, выглядит как обычная сеть.
    ///
    ///   Признак есть, и он простой. Каждый рекурсивный резолвер видит мир со
    ///   своего адреса выхода. Спросим у него «кем ты меня видишь» —
    ///   `whoami.akamai.net` (A-запись) отдаёт ровно адрес, с которого запрос
    ///   пришёл к Akamai. Дальше два факта, которые не объясняются geo-DNS:
    ///
    ///     * Cloudflare, Google и OpenDNS — разные компании с разными сетями.
    ///       Совпасть «случайно» их адреса выхода не могут. Если у двух брендов
    ///       egress в одной /24 — это ОДИН прозрачный перехватчик, который
    ///       притворяется всеми сразу;
    ///     * тот же сервер по UDP/53 и по DoH (HTTPS) обязан видеть себя
    ///       одинаково. Если UDP-ответ и DoH-ответ расходятся по подсетям,
    ///       значит UDP кто-то перехватил: HTTPS подменить нельзя, не сломав
    ///       сертификат.
    ///
    ///   Сравниваем /24, а не точный адрес: перехватчик часто отвечает разными
    ///   адресами из своего пула (проверено: 1.1.1.1 → .49, 8.8.8.8 → .51,
    ///   и оба в 193.232.132.0/24 — это сеть петербургского провайдера,
    ///   а не Cloudflare и не Google).
    ///
    /// ЧТО ЗДЕСЬ ЧИСТОЕ, А ЧТО СЕТЬ
    ///   Judge и JudgeAnswer — чистые функции: вход только данные, выход вердикт.
    ///   Именно их проверяет selftest на подготовленных адресах. Run — сеть,
    ///   его результат зависит от машины и потому в CI не проверяется.
    /// </summary>
    public enum EgressKind
    {
        /// <summary>Адреса выхода разные (или данных нет) — признаков перехвата не видно.</summary>
        NoIntercept,

        /// <summary>Ответил только один резолвер: сравнивать не с чем, это не доказательство.</summary>
        SingleIntercept,

        /// <summary>Два и более разных бренда выходят из одной подсети — один перехватчик.</summary>
        Collision
    }

    public sealed class EgressVerdict
    {
        public EgressKind Kind = EgressKind.NoIntercept;

        /// <summary>Подсеть, в которой нашлось совпадение (для Collision), иначе пусто.</summary>
        public string Subnet = "";

        /// <summary>Бренды, чьи адреса выхода попали в эту подсеть.</summary>
        public List<string> Brands = new List<string>();

        /// <summary>Пояснение, которое не меняет вердикт, но которое нельзя терять.</summary>
        public string Note = "";

        public bool Intercepted { get { return Kind == EgressKind.Collision; } }

        public string Text()
        {
            string text;

            switch (Kind)
            {
                case EgressKind.Collision:
                    text = "ПЕРЕХВАТ: " + Brands.Count + " разных резолвера выходят из одной подсети " +
                           Subnet + " (" + string.Join(", ", Brands.ToArray()) + "). " +
                           "Разные компании не могут делить один адрес выхода — это один перехватчик, " +
                           "и его ответам по запрещённым доменам верить нельзя";
                    break;

                case EgressKind.SingleIntercept:
                    text = "проверен один резолвер — сравнивать не с чем, " +
                           "сам по себе один адрес выхода ничего не доказывает";
                    break;

                default:
                    text = "перехвата не видно: адреса выхода резолверов в разных подсетях";
                    break;
            }

            if (Note.Length > 0) text += ". " + Note;

            return text;
        }
    }

    /// <summary>Один резолвер: что спросили и что он ответил про свой адрес выхода.</summary>
    public sealed class EgressRow
    {
        public string Brand = "";
        public string Server = "";
        public string Egress = "";
        public string Error = "";
    }

    public sealed class EgressProbeResult
    {
        public List<EgressRow> Rows = new List<EgressRow>();

        /// <summary>бренд → адрес выхода. Именно это ест Judge.</summary>
        public Dictionary<string, string> EgressByBrand =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public EgressVerdict Verdict = new EgressVerdict();

        /// <summary>Кто из DoH ответил (для отчёта) и что он показал.</summary>
        public string DohServer = "";
        public string DohEgress = "";

        /// <summary>
        /// Что тот же сервер увидел по UDP — для пары «UDP против DoH».
        ///
        /// Без этого числа вывод «перехват» держится на одном адресе DoH, и
        /// человек не может проверить утверждение сам.
        /// </summary>
        public string DohUdp = "";

        /// <summary>Тот же сервер по DoH увидел другой адрес выхода — UDP перехвачен.</summary>
        public bool DohConfirms;

        public int Answered
        {
            get
            {
                int n = 0;
                foreach (EgressRow row in Rows) if (row.Egress.Length > 0) n++;
                return n;
            }
        }

        public string Summary()
        {
            if (Rows.Count == 0) return "проверять нечем: нет резолверов";

            // DoH того же сервера — САМОЕ сильное доказательство, и оно
            // главнее совпадения подсетей.
            //
            // Один и тот же сервер (например 1.1.1.1) по UDP и по HTTPS обязан
            // видеть один адрес выхода: это его собственная точка выхода, а не
            // geo-DNS. Если адреса разные — UDP до него перехвачен, и никакие
            // другие объяснения не подходят.
            //
            // Раньше вердикт при этом оставался «перехвата не видно», и строка
            // договаривала «расхождение подтверждает перехват» — то есть
            // говорила две противоположные вещи подряд. Снаружи это читается
            // как «программа сама не знает».
            if (DohConfirms)
            {
                string udp = DohUdp.Length > 0 ? DohUdp : "другой";

                return "ПЕРЕХВАТ: один и тот же сервер видит себя по-разному — " +
                       "UDP даёт " + udp + ", DoH даёт " + DohEgress +
                       ". Это его собственная точка выхода, geo-DNS так не объясняет: " +
                       "UDP/53 перехвачен, ответам по нему верить нельзя";
            }

            string text = Verdict.Text();

            if (Verdict.Note.Length > 0) text += ". " + Verdict.Note;

            return text;
        }
    }

    public enum AnswerKind
    {
        /// <summary>Ответ похож на настоящий: перехват не найден, домен ответил.</summary>
        Trusted,

        /// <summary>Ответ нельзя считать правдой: перехват или молчание на запрещённом.</summary>
        Suspicious,

        /// <summary>Сравнивать не с чем: не ответил контрольный домен.</summary>
        Unknown
    }

    public sealed class AnswerTrust
    {
        public AnswerKind Kind = AnswerKind.Unknown;
        public string Reason = "";

        public bool Trusted { get { return Kind == AnswerKind.Trusted; } }
    }

    public static class EgressCheck
    {
        /// <summary>
        /// Классический «кем ты меня видишь». Отвечает Akamai, поэтому его
        /// нельзя подменить на стороне сайта: адрес — это то, что Akamai
        /// реально увидел в запросе.
        ///
        /// whoami.ds.akahelp.net (TXT) даёт больше полей (ip/ns/ecs), но у него
        /// формат «три TXT-строки», и разбирать его ради того же ответа — лишний
        /// код. Проверено: A-запись whoami.akamai.net работает через все наши
        /// резолверы, кроме тех, что вообще не отвечают.
        /// </summary>
        public const string WhoamiHost = "whoami.akamai.net";

        /// <summary>
        /// Резолверы для сравнения — по одному на бренд.
        ///
        /// Один сервер на бренд, а не все адреса: сравнение идёт по компаниям.
        /// 1.1.1.1 и 1.0.0.1 — это один Cloudflare, и совпадение между ними
        /// ничего не значит; а вот Cloudflare и Google в одной /24 — уже сигнал.
        /// </summary>
        public static List<KeyValuePair<string, string>> Resolvers()
        {
            List<KeyValuePair<string, string>> list = new List<KeyValuePair<string, string>>();

            list.Add(new KeyValuePair<string, string>("Cloudflare", "1.1.1.1"));
            list.Add(new KeyValuePair<string, string>("Google", "8.8.8.8"));
            list.Add(new KeyValuePair<string, string>("Quad9", "9.9.9.9"));
            list.Add(new KeyValuePair<string, string>("AdGuard", "94.140.14.14"));
            list.Add(new KeyValuePair<string, string>("Яндекс", "77.88.8.8"));
            list.Add(new KeyValuePair<string, string>("OpenDNS", "208.67.222.222"));

            return list;
        }

        /// <summary>
        /// Подсеть /24 для IPv4. Пустая строка — адрес не годится для сравнения.
        ///
        /// /24, а не точный адрес: перехватчик отдаёт разные адреса из своего
        /// пула (проверено: .48, .49, .50, .51 в одной /24), и сравнение
        /// «байт в байт» не поймало бы его никогда.
        /// </summary>
        public static string Subnet24(IPAddress ip)
        {
            if (ip == null || ip.AddressFamily != AddressFamily.InterNetwork) return "";

            byte[] b = ip.GetAddressBytes();

            return b[0] + "." + b[1] + "." + b[2] + ".0/24";
        }

        /// <summary>
        /// Есть ли перехват. Чистая функция: только по адресам выхода.
        ///
        /// public и без сети специально: это решение, ради которого всё
        /// написано, и его надо проверять на подготовленных данных, а не
        /// надеяться, что на машине разработчика окажется перехватывающий
        /// провайдер (хотя и оказался).
        /// </summary>
        public static EgressVerdict Judge(Dictionary<string, string> egressByResolver)
        {
            EgressVerdict verdict = new EgressVerdict();

            if (egressByResolver == null || egressByResolver.Count == 0) return verdict;

            // подсеть → бренды, которые в неё попали
            Dictionary<string, List<string>> bySubnet =
                new Dictionary<string, List<string>>(StringComparer.Ordinal);

            int total = 0;
            string onlyBrand = "";
            bool privateEgress = false;

            foreach (KeyValuePair<string, string> pair in egressByResolver)
            {
                IPAddress ip;

                if (string.IsNullOrEmpty(pair.Value) || !IPAddress.TryParse(pair.Value, out ip)) continue;

                string subnet = Subnet24(ip);
                if (subnet.Length == 0) continue;

                total++;
                onlyBrand = pair.Key;

                if (IsPrivate(ip)) privateEgress = true;

                List<string> brands;
                if (!bySubnet.TryGetValue(subnet, out brands))
                {
                    brands = new List<string>();
                    bySubnet[subnet] = brands;
                }

                if (!brands.Contains(pair.Key)) brands.Add(pair.Key);
            }

            if (total == 0) return verdict;

            // Самая населённая подсеть. При равенстве — по имени подсети,
            // чтобы ответ не зависел от порядка обхода словаря: иначе один и
            // тот же вход давал бы разные вердикты в разных прогонах.
            string best = "";
            int bestCount = 0;

            foreach (KeyValuePair<string, List<string>> pair in bySubnet)
            {
                if (pair.Value.Count > bestCount ||
                    (pair.Value.Count == bestCount && string.CompareOrdinal(pair.Key, best) < 0))
                {
                    best = pair.Key;
                    bestCount = pair.Value.Count;
                }
            }

            if (total == 1)
            {
                verdict.Kind = EgressKind.SingleIntercept;
                verdict.Subnet = best;
                verdict.Brands.Add(onlyBrand);
            }
            else if (bestCount >= 2)
            {
                verdict.Kind = EgressKind.Collision;
                verdict.Subnet = best;
                verdict.Brands.AddRange(bySubnet[best]);

                // Порядок не должен зависеть от обхода словаря: иначе одна и
                // та же сеть даёт разный текст в отчёте и в журнале.
                verdict.Brands.Sort(StringComparer.Ordinal);
            }

            if (privateEgress)
                verdict.Note = "один из адресов выхода приватный — публичный резолвер так ответить не может, " +
                               "это перехватчик";

            return verdict;
        }

        /// <summary>
        /// Можно ли верить ответу резолвера по конкретному домену.
        ///
        /// Два случая, когда ответ — не ответ:
        ///   * egress уже показал перехват: перехватчик отвечает на всё, и адрес
        ///     «запрещённого» домена у него такой же выдуманный, как и whoami;
        ///   * резолвер молчит на запрещённом домене, но ответил на разрешённом.
        ///     «Недоступность» так не выглядит: если канал жив и резолвер
        ///     отвечает, тишина именно на этом имени — это фильтр, а не сеть.
        /// </summary>
        public static AnswerTrust JudgeAnswer(EgressVerdict egress, bool controlAnswered, bool subjectAnswered)
        {
            if (!controlAnswered)
                return new AnswerTrust
                {
                    Kind = AnswerKind.Unknown,
                    Reason = "контрольный домен не разрешился — сравнивать не с чем"
                };

            if (egress != null && egress.Intercepted)
                return new AnswerTrust
                {
                    Kind = AnswerKind.Suspicious,
                    Reason = "адреса выхода разных резолверов совпали (" + egress.Subnet + ") — " +
                             "ответ по этому домену нельзя считать правдой"
                };

            if (!subjectAnswered)
                return new AnswerTrust
                {
                    Kind = AnswerKind.Suspicious,
                    Reason = "резолвер молчит на запрещённом домене, но отвечает на разрешённый — " +
                             "это признак фильтра, а не недоступности"
                };

            return new AnswerTrust { Kind = AnswerKind.Trusted, Reason = "" };
        }

        /// <summary>
        /// Спросить все резолверы и вынести вердикт. Сеть, поэтому в selftest
        /// не вызывается: на машине без интернета это дало бы ложный провал.
        ///
        /// Запросы идут параллельно: шесть резолверов по 1.2 с последовательно —
        /// это семь секунд ожидания по кнопке, и человек решит, что проверка
        /// зависла.
        /// </summary>
        public static EgressProbeResult Run(int timeoutMs = 1200)
        {
            EgressProbeResult result = new EgressProbeResult();
            List<Task<EgressRow>> tasks = new List<Task<EgressRow>>();

            foreach (KeyValuePair<string, string> resolver in Resolvers())
            {
                string brand = resolver.Key;
                string server = resolver.Value;

                // Каждый запрос возвращает свою строку: общего списка нет,
                // значит и гонки за него нет. Общий список пришлось бы
                // блокировать, а блокировка с сетевым вызовом внутри — это
                // ровно тот дефект, который потом ищут неделю.
                tasks.Add(Task.Run(() =>
                {
                    EgressRow row = new EgressRow { Brand = brand, Server = server };

                    try
                    {
                        row.Egress = QueryEgress(server, timeoutMs);
                        if (row.Egress.Length == 0) row.Error = "нет ответа";
                    }
                    catch (Exception ex)
                    {
                        row.Error = ex.GetType().Name;
                        Log.Debug("DNS", "egress " + server + ": " + ex.Message);
                    }

                    return row;
                }));
            }

            Task[] all = new Task[tasks.Count];
            for (int i = 0; i < tasks.Count; i++) all[i] = tasks[i];

            try
            {
                // Запас сверх ReceiveTimeout: если задача всё же не уложилась,
                // её результат просто не попадёт в отчёт. Врать за неё нельзя,
                // а ждать бесконечно — значит повесить кнопку.
                Task.WaitAll(all, timeoutMs + 5000);
            }
            catch (Exception ex)
            {
                Log.Debug("DNS", "egress: " + ex.Message);
            }

            foreach (Task<EgressRow> task in tasks)
            {
                if (task.Status == TaskStatus.RanToCompletion) result.Rows.Add(task.Result);
            }

            result.Rows.Sort(delegate (EgressRow a, EgressRow b)
            {
                return string.CompareOrdinal(a.Brand, b.Brand);
            });

            foreach (EgressRow row in result.Rows)
            {
                if (row.Egress.Length == 0) continue;
                result.EgressByBrand[row.Brand] = row.Egress;
            }

            result.Verdict = Judge(result.EgressByBrand);

            DohCrossCheck(result, timeoutMs);

            return result;
        }

        /// <summary>
        /// Спросить тот же сервер по HTTPS и сравнить. Это второе, независимое
        /// доказательство: HTTPS подменить нельзя, не сломав сертификат, поэтому
        /// расхождение UDP и DoH у ОДНОГО сервера означает перехват UDP/53.
        /// </summary>
        private static void DohCrossCheck(EgressProbeResult result, int timeoutMs)
        {
            try
            {
                // Сбрасываем кэш: иначе сравним UDP-ответ с тем, что лежит в
                // памяти с прошлого раза, и «сейчас» станет «когда-то».
                Doh.Reset();

                List<IPAddress> egress = Doh.Resolve(WhoamiHost, Math.Max(timeoutMs * 3, 4000));
                if (egress.Count == 0) return;

                result.DohServer = Doh.LastServer;
                result.DohEgress = egress[0].ToString();

                string host = "";

                try { host = new Uri(Doh.LastServer).Host; }
                catch { return; }

                foreach (EgressRow row in result.Rows)
                {
                    if (row.Server != host || row.Egress.Length == 0) continue;

                    IPAddress udp;
                    IPAddress doh;

                    if (!IPAddress.TryParse(row.Egress, out udp)) return;
                    if (!IPAddress.TryParse(result.DohEgress, out doh)) return;

                    string udpSubnet = Subnet24(udp);
                    string dohSubnet = Subnet24(doh);

                    if (udpSubnet.Length > 0 && dohSubnet.Length > 0 && udpSubnet != dohSubnet)
                    {
                        result.DohConfirms = true;
                        result.DohUdp = row.Egress;

                        Log.Warn("DNS", "egress: " + host + " по UDP " + udp + ", по DoH " + doh +
                                        " — UDP/53 перехвачен");
                    }

                    return;
                }
            }
            catch (Exception ex)
            {
                Log.Debug("DNS", "egress DoH: " + ex.Message);
            }
        }

        /// <summary>
        /// Один UDP-запрос «кем ты меня видишь» к конкретному резолверу.
        /// Пустая строка — не ответил.
        ///
        /// Формат запроса и разбор ответа — из Doh: это тот же DNS-пакет, и
        /// второй реализации формата в проекте быть не должно (расхождение
        /// двух разборов — это баг, который ищут неделю).
        /// </summary>
        public static string QueryEgress(string server, int timeoutMs)
        {
            IPAddress address;
            if (!IPAddress.TryParse(server, out address)) return "";

            byte[] query = Doh.BuildQuery(WhoamiHost, 1);

            using (UdpClient client = new UdpClient(address.AddressFamily))
            {
                client.Client.ReceiveTimeout = timeoutMs;
                client.Connect(address, 53);
                client.Send(query, query.Length);

                IPEndPoint from = new IPEndPoint(IPAddress.Any, 0);
                byte[] response = client.Receive(ref from);

                if (response == null || response.Length < 12) return "";

                // ID должен совпасть с нашим: чужой (или подброшенный) ответ
                // нельзя принимать за адрес выхода — иначе проверка соврёт в
                // самую опасную сторону, «перехвата нет».
                if (response[0] != query[0] || response[1] != query[1]) return "";

                List<IPAddress> addresses = Doh.ParseAnswer(response, 1);

                return addresses.Count > 0 ? addresses[0].ToString() : "";
            }
        }

        private static bool IsPrivate(IPAddress ip)
        {
            if (ip.AddressFamily != AddressFamily.InterNetwork) return false;

            byte[] b = ip.GetAddressBytes();

            if (b[0] == 10) return true;
            if (b[0] == 127) return true;
            if (b[0] == 192 && b[1] == 168) return true;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
            if (b[0] == 169 && b[1] == 254) return true;

            return false;
        }
    }
}
