using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using AutoZapret.Core;
using AutoZapret.Diag;
using Org.Json;

namespace AutoZapret.Android.Diag
{
    /// <summary>
    /// DNS-диагностика на телефоне: два действия, `diag.dns` и `diag.egress`.
    ///
    /// ПОЧЕМУ ЭТО НЕ «ЕЩЁ ОДНА ПРОВЕРКА»
    ///   `DnsCheck` и `EgressCheck` уже написаны для десктопа и собираются в
    ///   Android-проект как есть (csproj: `src\Diag\DnsCheck.cs`,
    ///   `src\Diag\EgressCheck.cs`). Здесь только обвязка: разобрать запрос,
    ///   уйти в сеть в СВОЁМ потоке, собрать JSON по контракту и обязательно
    ///   отправить терминальное сообщение. Логику «подмена или geo-DNS» не
    ///   дублируем — иначе на телефоне и на ПК она разойдётся, и виноватой
    ///   окажется «проверка».
    ///
    /// ЧЕМ ANDROID ОТЛИЧАЕТСЯ, И ПОЧЕМУ ЭТО НАДО СКАЗАТЬ В ОТВЕТЕ
    ///   На ПК «системный DNS» — это резолвер провайдера. На телефоне с
    ///   включённым обходом (VPN-режим) порт 53 внутри туннеля перехватывает
    ///   наш собственный `DnsServer`, а он сам ходит через DoH. Значит
    ///   «системный ответ совпал с DoH» там означает не «подмены нет», а
    ///   «наш же резолвер спросил у DoH». Проверка при этом не врёт, но её
    ///   вывод относится к нашему резолверу, а не к оператору. Поэтому в
    ///   каждом ответе есть поле `vpn` (состояние на момент замера) и `note`
    ///   с честным объяснением, что этот замер доказывает, а что нет.
    ///
    ///   Ровно то же касается `diag.egress`: «кем меня видит Akamai» через
    ///   UDP/53 в VPN-режиме спрашивает наш резолвер, и адрес выхода будет
    ///   выходом DoH. Провайдерский перехват так не виден — только при
    ///   выключенном обходе.
    /// </summary>
    internal static class DnsBridge
    {
        /// <summary>Домен по умолчанию: контракт обещает работу без параметров.</summary>
        private const string DefaultHost = "example.com";

        /// <summary>Таймаут системного DNS и DoH. DoH медленнее UDP, 5 с — запас.</summary>
        private const int DnsTimeoutMs = 5000;

        /// <summary>
        /// Таймаут UDP-запроса к резолверу. На десктопе стоит 1200 мс, но
        /// мобильная сеть отвечает заметно медленнее (LTE + первый пакет),
        /// и 1.2 с дали бы «нет ответа» на живом резолвере.
        /// </summary>
        private const int EgressTimeoutMs = 2500;

        /// <summary>Защита от двойного нажатия: две проверки разом не нужны.</summary>
        private static int _busy;

        /// <summary>
        /// Клиент для DoH-запроса «кем ты меня видишь» к КОНКРЕТНОМУ резолверу.
        ///
        /// Зачем свой, если есть `AutoZapret.Core.Doh`: тот перебирает серверы
        /// по порядку и возвращает первый ответивший. Для `diag.egress` нужно
        /// обратное — спросить каждый резолвер отдельно и сравнить его UDP- и
        /// DoH-адрес выхода. Формат DNS-пакета при этом НЕ дублируется:
        /// запрос и разбор берутся из `Doh.BuildQuery` / `Doh.ParseAnswer`.
        /// </summary>
        private static readonly HttpClient Http = CreateHttp();

        public static bool Handle(MainActivity owner, string action, JSONObject msg)
        {
            if (owner == null) return false;
            if (action != "diag.dns" && action != "diag.egress") return false;

            bool dns = action == "diag.dns";

            string host = DefaultHost;

            if (dns && msg != null)
            {
                string asked = msg.OptString("host", "");

                if (!string.IsNullOrEmpty(asked)) host = asked.Trim();
            }

            // Проба ходит в сеть (DNS, DoH, UDP): в UI-потоке это заметный
            // подлаг, а на плохой сети — «программа зависла».
            Thread thread = new Thread(delegate () { Run(owner, action, dns, host); });

            thread.IsBackground = true;
            thread.Name = "diag-dns";
            thread.Start();

            return true;
        }

        /// <summary>Тело фонового потока: любая ветка заканчивается терминальным ответом.</summary>
        private static void Run(MainActivity owner, string action, bool dns, string host)
        {
            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            {
                owner.EmitResult(action, Failure("проверка DNS уже идёт — дождитесь окончания", dns ? host : ""));

                return;
            }

            try
            {
                if (dns) RunDns(owner, host);
                else RunEgress(owner);
            }
            catch (Exception ex)
            {
                // Терминальное сообщение обязательно: без него кнопка навсегда
                // останется в «…», и это выглядит как зависание программы.
                owner.EmitLog("DNS: ошибка " + ex.GetType().Name + ": " + ex.Message);

                owner.EmitResult(action, Failure("проверка упала: " + ex.GetType().Name + ": " + ex.Message,
                                                 dns ? host : ""));
            }
            finally
            {
                Interlocked.Exchange(ref _busy, 0);
            }
        }

        // ------------------------------------------------------------- diag.dns

        /// <summary>
        /// Системный ответ против DoH по одному домену.
        ///
        /// Вердикт берём у `DnsCheck.Judge` и не пересчитываем: «разные адреса»
        /// там уже отделено от «подмены», потому что у крупных сайтов geo-DNS и
        /// anycast, и наивное сравнение даёт ложную тревогу на ровном месте.
        /// </summary>
        private static void RunDns(MainActivity owner, string host)
        {
            // Состояние обхода фиксируем ДО замера: если человек выключит VPN,
            // пока идёт проверка, ответ должен описывать то, что было в момент
            // запроса, а не то, что стало к концу.
            bool vpn = ZapretVpnService.IsRunning;

            owner.EmitLog("DNS: проверяю " + host + " — системный DNS против DoH" +
                          (vpn ? " (обход включён)" : " (обход выключен)"));

            List<string> hosts = new List<string>();
            hosts.Add(host);

            DnsCheckReport report = DnsCheck.Run(hosts, DnsTimeoutMs);

            DnsCheckRow row = report.Rows.Count > 0 ? report.Rows[0] : new DnsCheckRow();
            if (string.IsNullOrEmpty(row.Host)) row.Host = host;

            string verdict = VerdictOf(row, report);

            JSONObject payload = new JSONObject();

            payload.Put("ok", true);
            payload.Put("host", host);
            payload.Put("verdict", verdict);
            payload.Put("system", Addresses(row.System));
            payload.Put("doh", Addresses(row.Doh));
            payload.Put("reason", row.Detail.Length > 0 ? row.Detail : report.Summary());
            payload.Put("suspicious", row.Problem);
            payload.Put("vpn", vpn);
            payload.Put("note", DnsNote(vpn, report, row));
            payload.Put("dohServer", report.DohWorks ? report.DohServer : "");

            owner.EmitLog("DNS: " + host +
                          " системный: " + Text(row.System) +
                          " / DoH: " + Text(row.Doh) +
                          " → " + verdict +
                          (row.Detail.Length > 0 ? " (" + row.Detail + ")" : ""));

            // Ответ целиком — в журнал: через adb это единственный способ
            // увидеть поля контракта (`EmitResult` уходит в страницу).
            owner.EmitLog("DNS ответ: " + payload.ToString());

            owner.EmitResult("diag.dns", payload);
        }

        /// <summary>
        /// Вердикт в терминах контракта. Значения `DnsCheck` проходят как есть,
        /// кроме `no-doh` — по контракту это `doh-unavailable` («сравнивать
        /// нечем»). `no-system` и `no-answer` оставлены своими именами: это
        /// разные находки, и склеивать их в одну значит потерять причину.
        /// </summary>
        private static string VerdictOf(DnsCheckRow row, DnsCheckReport report)
        {
            // Заглушка в ответе — доказательство, которое не зависит от DoH.
            if (row.Verdict == "stub") return "stub";

            if (!report.DohWorks) return "doh-unavailable";

            switch (row.Verdict)
            {
                case "ok": return "ok";
                case "differs": return "differs";
                case "no-system": return "no-system";
                case "no-answer": return "no-answer";
                default: return "doh-unavailable";
            }
        }

        /// <summary>
        /// Что этот замер доказывает. В VPN-режиме — обычно почти ничего про
        /// оператора, и молчать об этом нельзя: человек увидит «совпало» и
        /// успокоится.
        ///
        /// НО: «обход включён» не значит «замер бесполезен». Проверено живьём —
        /// при включённом VPN системный DNS отдал 8.6.112.8 и 8.47.69.8 вместо
        /// адресов Cloudflare, то есть запрос ушёл мимо нашего резолвера.
        /// Поэтому сначала смотрим на ДОКАЗАТЕЛЬСТВО, и только если его нет —
        /// предупреждаем о VPN. Обратный порядок давал бы ложное «ничего не
        /// доказывает» там, где подмена найдена.
        /// </summary>
        private static string DnsNote(bool vpn, DnsCheckReport report, DnsCheckRow row)
        {
            if (row.Problem)
                return (vpn
                        ? "подмена видна ДАЖЕ при включённом обходе: значит запросы системного DNS шли " +
                          "мимо нашего резолвера. "
                        : "обход выключен, системный DNS спрашивается напрямую. ") +
                       "Для повторной проверки без обхода выключите VPN и запустите ещё раз";

            // DoH недоступен — это отдельная находка, и она важнее состояния
            // обхода: сравнивать не с чем в любом режиме.
            if (!report.DohWorks)
                return "DoH недоступен, сравнивать не с чем — и это само по себе находка: " +
                       "если DoH режет провайдер, браузер им тоже не воспользуется";

            if (vpn && row.Verdict == "differs")
                return "обход включён, а ответы РАЗНЫЕ: наш резолвер ходит через DoH и вернул бы его же адреса, " +
                       "значит эти запросы ушли мимо него. Настоящая это разница (geo-DNS) или подмена — " +
                       "по одному домену не отличить; проверьте ещё пару имён и повторите с выключенным обходом";

            if (vpn)
                return "обход включён: в VPN-режиме «системный» DNS — это наш собственный резолвер, " +
                       "он сам ходит через DoH, поэтому совпадение с DoH здесь ничего не доказывает. " +
                       "Для честного замера выключите обход и повторите";

            return "обход выключен: системный DNS спрашивается напрямую, сравнение с DoH честное. " +
                   "Разные адреса у крупных сайтов — это geo-DNS и anycast, а не подмена";
        }

        // ---------------------------------------------------------- diag.egress

        /// <summary>
        /// Адрес выхода резолверов: UDP против DoH.
        ///
        /// Признак перехвата — не «адрес странный», а «два разных бренда вышли
        /// из одной /24» либо «тот же сервер по UDP и по DoH видит себя
        /// по-разному». Первое считает `EgressCheck.Judge`, второе — сравнение
        /// по каждому резолверу здесь.
        /// </summary>
        private static void RunEgress(MainActivity owner)
        {
            bool vpn = ZapretVpnService.IsRunning;

            owner.EmitLog("DNS: спрашиваю адрес выхода резолверов (" + EgressCheck.WhoamiHost + ")" +
                          (vpn ? " — обход включён" : " — обход выключен"));

            EgressProbeResult result = EgressCheck.Run(EgressTimeoutMs);

            // DoH того же сервера спрашиваем ПАРАЛЛЕЛЬНО: шесть HTTPS-запросов
            // по очереди — это до тридцати секунд ожидания по кнопке, и человек
            // решит, что она мёртвая.
            Dictionary<string, Task<string>> dohTasks =
                new Dictionary<string, Task<string>>(StringComparer.OrdinalIgnoreCase);

            foreach (EgressRow row in result.Rows)
            {
                string server = row.Server;

                dohTasks[server] = Task.Run(delegate () { return DohEgress(server); });
            }

            try
            {
                Task[] all = new Task[dohTasks.Count];

                int index = 0;
                foreach (Task<string> task in dohTasks.Values) all[index++] = task;

                // Запас сверх таймаута клиента: не уложилась — её ответа просто
                // не будет в отчёте. Ждать бесконечно значит повесить кнопку.
                Task.WaitAll(all, 8000);
            }
            catch (Exception ex)
            {
                Log.Debug("DNS", "egress DoH: " + ex.Message);
            }

            string dohHost = "";

            try { if (result.DohServer.Length > 0) dohHost = new Uri(result.DohServer).Host; }
            catch { }

            JSONArray resolvers = new JSONArray();

            // Тот же сервер по UDP и по DoH увидел РАЗНЫЕ подсети — это
            // независимое подтверждение перехвата: HTTPS подменить нельзя, не
            // сломав сертификат. Считаем сами, а не берём только `DohConfirms`
            // из `EgressCheck`: тот сравнивает лишь один сервер (`Doh.LastServer`),
            // а нам нужны все.
            bool dohConfirms = result.DohConfirms;

            foreach (EgressRow row in result.Rows)
            {
                string dohEgress = "";

                Task<string> task;

                if (dohTasks.TryGetValue(row.Server, out task) && task.Status == TaskStatus.RanToCompletion)
                    dohEgress = task.Result;

                // Свой запрос не прошёл, но `EgressCheck` уже сравнил этот же
                // сервер по DoH — берём его ответ, чтобы не терять данные.
                if (dohEgress.Length == 0 && dohHost.Length > 0 &&
                    string.Equals(row.Server, dohHost, StringComparison.OrdinalIgnoreCase))
                {
                    dohEgress = result.DohEgress;
                }

                bool same = SameSubnet(row.Egress, dohEgress);

                // Сравнивать было не с чем — это НЕ «подсети разные». Поле
                // `sameSubnet: false` в таком случае читалось бы как находка,
                // хотя DoH просто промолчал; поэтому есть отдельный `comparable`.
                bool comparable = row.Egress.Length > 0 && dohEgress.Length > 0;

                if (comparable && !same) dohConfirms = true;

                JSONObject item = new JSONObject();

                item.Put("name", row.Brand);
                item.Put("server", row.Server);
                item.Put("udpEgress", row.Egress);
                item.Put("dohEgress", dohEgress);
                item.Put("sameSubnet", comparable && same);
                item.Put("comparable", comparable);
                item.Put("error", row.Error);

                resolvers.Put(item);

                owner.EmitLog("DNS egress: " + row.Brand + " (" + row.Server + ") UDP " +
                              (row.Egress.Length > 0 ? row.Egress : "нет ответа") +
                              " / DoH " + (dohEgress.Length > 0 ? dohEgress : "нет ответа") +
                              (!comparable ? " — сравнивать не с чем" :
                               same ? " — подсеть одна" : " — подсети РАЗНЫЕ"));
            }

            JSONObject payload = new JSONObject();

            payload.Put("ok", true);
            payload.Put("collision", result.Verdict.Intercepted);
            payload.Put("dohConfirms", dohConfirms);
            payload.Put("summary", result.Summary());
            payload.Put("resolvers", resolvers);
            payload.Put("answered", result.Answered);
            payload.Put("total", result.Rows.Count);
            payload.Put("vpn", vpn);
            payload.Put("note", EgressNote(vpn, result.Verdict.Intercepted, dohConfirms));

            owner.EmitLog("DNS egress: ответили " + result.Answered + " из " + result.Rows.Count +
                          ", перехват: " + (result.Verdict.Intercepted ? "да" : "не видно") +
                          ", DoH подтверждает: " + (dohConfirms ? "да" : "нет"));

            // Ответ целиком — в журнал. Через adb это единственный способ
            // увидеть поля контракта: `EmitResult` уходит в страницу, а не в
            // logcat, и без этой строки проверка из терминала видит только
            // пересказ.
            owner.EmitLog("DNS egress ответ: " + payload.ToString());

            owner.EmitResult("diag.egress", payload);
        }

        /// <summary>
        /// Почему в VPN-режиме этот замер обычно почти ничего не говорит об
        /// операторе — и когда он всё-таки говорит.
        ///
        /// Проверено живьём: при включённом VPN UDP-ответы пришли с
        /// 194.226.75.82 и 193.232.139.49 (сеть провайдера), а DoH тех же
        /// серверов — с настоящих 162.159.x и 172.217.x. То есть перехват
        /// виден ДАЖЕ с включённым обходом. Поэтому текст опирается на
        /// найденное доказательство, а не на флаг VPN: иначе человек прочитает
        /// «ничего не доказывает» рядом с «ПЕРЕХВАТ».
        /// </summary>
        private static string EgressNote(bool vpn, bool collision, bool dohConfirms)
        {
            if (collision || dohConfirms)
                return (vpn ? "обход включён, но перехват всё равно виден: " : "") +
                       "UDP-ответы приходят не от того, кого мы спрашивали, а DoH того же сервера " +
                       "показывает другой адрес выхода. HTTPS подменить нельзя, не сломав сертификат, " +
                       "поэтому это доказательство, а не догадка";

            if (vpn)
                return "обход включён: UDP/53 внутри туннеля может перехватывать наш собственный резолвер, " +
                       "и тогда «адрес выхода» по UDP — это выход DoH, а не оператора. " +
                       "«Не видно» здесь не значит «нет перехвата»: он периодический. " +
                       "Для честного замера выключите обход и повторите";

            return "обход выключен: UDP-запросы уходят оператору напрямую, сравнение с DoH честное. " +
                   "Перехват виден как совпадение адресов выхода у разных брендов или как " +
                   "расхождение UDP и DoH у одного и того же сервера";
        }

        /// <summary>
        /// DoH-адрес выхода одного резолвера. Пустая строка — не ответил.
        ///
        /// Соединяемся по IP, а не по имени: `1.1.1.1` и `8.8.8.8` знают свой
        /// адрес без DNS, и системный резолвер (возможно, подменённый) тут не
        /// нужен. Сертификат проверяется штатно, по IP-SAN — самоподписанный
        /// «правильный» сертификат так не пройдёт, а именно этим и выглядит
        /// подмена.
        /// </summary>
        private static string DohEgress(string server)
        {
            IPAddress address;

            if (!IPAddress.TryParse(server, out address)) return "";
            if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return "";

            try
            {
                byte[] query = global::AutoZapret.Core.Doh.BuildQuery(EgressCheck.WhoamiHost, 1);

                using (HttpRequestMessage request =
                       new HttpRequestMessage(HttpMethod.Post, "https://" + server + "/dns-query"))
                {
                    ByteArrayContent content = new ByteArrayContent(query);

                    content.Headers.ContentType = new MediaTypeHeaderValue("application/dns-message");
                    request.Content = content;

                    request.Headers.Accept.Clear();
                    request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/dns-message"));

                    using (HttpResponseMessage response = Http.SendAsync(request).GetAwaiter().GetResult())
                    {
                        if (!response.IsSuccessStatusCode) return "";

                        byte[] body = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                        List<IPAddress> found = global::AutoZapret.Core.Doh.ParseAnswer(body, 1);

                        return found.Count > 0 ? found[0].ToString() : "";
                    }
                }
            }
            catch (Exception ex)
            {
                // Не ответил — это не провал проверки: адрес выхода по UDP уже
                // есть, и вердикт считается по нему.
                Log.Debug("DNS", "egress DoH " + server + ": " + ex.Message);

                return "";
            }
        }

        /// <summary>Совпали ли /24 двух адресов выхода. Пустой адрес — не совпало.</summary>
        private static bool SameSubnet(string left, string right)
        {
            IPAddress a;
            IPAddress b;

            if (!IPAddress.TryParse(left, out a)) return false;
            if (!IPAddress.TryParse(right, out b)) return false;

            string one = EgressCheck.Subnet24(a);
            string two = EgressCheck.Subnet24(b);

            return one.Length > 0 && two.Length > 0 && string.Equals(one, two, StringComparison.Ordinal);
        }

        // ------------------------------------------------------------- мелочи

        private static HttpClient CreateHttp()
        {
            try
            {
                SocketsHttpHandler handler = new SocketsHttpHandler
                {
                    // Прокси не нужен: соединение к резолверу прямое, по IP.
                    UseProxy = false,
                    AllowAutoRedirect = false,
                    ConnectTimeout = TimeSpan.FromSeconds(4)
                };

                HttpClient client = new HttpClient(handler);

                client.Timeout = TimeSpan.FromSeconds(5);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("AutoZapret/1.0");

                return client;
            }
            catch
            {
                return new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            }
        }

        private static JSONArray Addresses(List<IPAddress> addresses)
        {
            JSONArray array = new JSONArray();

            if (addresses == null) return array;

            foreach (IPAddress ip in addresses) array.Put(ip.ToString());

            return array;
        }

        private static string Text(List<IPAddress> addresses)
        {
            string text = DnsCheck.Join(addresses);

            return text.Length > 0 ? text : "нет ответа";
        }

        /// <summary>Терминальный ответ при отказе — с теми же полями, что при успехе.</summary>
        private static JSONObject Failure(string error, string host = "")
        {
            JSONObject payload = new JSONObject();

            payload.Put("ok", false);
            payload.Put("host", host ?? "");
            payload.Put("reason", error ?? "неизвестная причина");
            payload.Put("verdict", "");
            payload.Put("suspicious", false);
            payload.Put("collision", false);
            payload.Put("dohConfirms", false);
            payload.Put("summary", "проверка не выполнена: " + (error ?? "неизвестная причина"));
            payload.Put("system", new JSONArray());
            payload.Put("doh", new JSONArray());
            payload.Put("resolvers", new JSONArray());
            payload.Put("vpn", ZapretVpnService.IsRunning);
            payload.Put("note", "проверка не выполнена — это не ответ «подмены нет»");

            return payload;
        }
    }
}
