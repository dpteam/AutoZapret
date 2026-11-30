using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using AutoZapret.Android.Engine;
using AutoZapret.Diag;
using Org.Json;

namespace AutoZapret.Android.Diag
{
    /// <summary>
    /// `diag.route` — тип маршрута к имени: Works / SniFilter / TlsBlocked /
    /// DeadEndpoint / NoTcp.
    ///
    /// Ось другая, чем у `diag.deep`. <see cref="BlockKind"/> отвечает «что
    /// именно сделал DPI с нашим TLS» (RST, alert, тишина, подмена), а здесь
    /// вопрос человека: «что мне делать». Пять вердиктов ведут в три разные
    /// стороны — поправить hosts, включить обход, поставить туннель — и
    /// свалить их в одно «не открывается» значит отправить человека чинить
    /// не то.
    ///
    /// Решение (какой вердикт из каких признаков) живёт НЕ здесь, а в
    /// переносимом `src/Diag/RouteProbe.cs`: он же проверяется selftest-ом на
    /// десктопе. Здесь только то, чего у десктопа нет: фоновый поток, разбор
    /// запроса, разрешение имени по правилам Android и терминальное сообщение
    /// на экран.
    /// </summary>
    internal static class RouteBridge
    {
        private const int DefaultPort = 443;

        /// <summary>
        /// Таймаут одного соединения. Проба делает до трёх (TCP, TLS со своим
        /// именем, TLS с чужим), поэтому худший случай — 24 секунды. Меньше
        /// 8 секунд нельзя: на мобильной сети молчащий адрес иначе объявится
        /// «таймаутом» там, где он просто медленный.
        /// </summary>
        private const int DefaultTimeoutMs = 8000;

        private const int MinTimeoutMs = 1000;
        private const int MaxTimeoutMs = 20000;

        /// <summary>
        /// Одна проверка за раз. Две параллельные пробы — это 6 соединений
        /// вместо 3, и они мешают друг другу: на одной сети вторая идёт, пока
        /// первая ещё держит SYN. Человек при этом видит два разных ответа на
        /// один вопрос.
        /// </summary>
        private static int _busy;

        public static bool Handle(MainActivity owner, string action, JSONObject msg)
        {
            if (owner == null) return true;

            JSONObject request = msg ?? new JSONObject();

            string host = Trim(request.OptString("host", ""));
            string ip = Trim(request.OptString("ip", ""));

            int port = request.OptInt("port", DefaultPort);
            if (port <= 0 || port > 65535) port = DefaultPort;

            int timeoutMs = request.OptInt("timeoutMs", DefaultTimeoutMs);
            if (timeoutMs < MinTimeoutMs) timeoutMs = MinTimeoutMs;
            if (timeoutMs > MaxTimeoutMs) timeoutMs = MaxTimeoutMs;

            // Без имени проверять нечего: «маршрут до адреса» — это другая
            // проба, а TLS-рукопожатие без SNI сервер отвергнет, и вердикт
            // получился бы «TlsBlocked» на ровном месте. Ошибка вызова должна
            // быть названа ошибкой вызова, а не вердиктом о сети.
            if (host.Length == 0)
            {
                Fail(owner, host, ip, "нужно имя хоста");
                return true;
            }

            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            {
                Fail(owner, host, ip, "проверка уже идёт — дождитесь ответа");
                return true;
            }

            // В фоновом потоке, а не в ThreadPool: проба занимает поток на
            // секунды и ждёт таймауты, а пул нужен прокси и сервису. Имя
            // потока видно в отчёте об ошибке — по нему сразу понятно, кто
            // держал соединение.
            // Явный ThreadStart: у `new Thread(delegate { … })` два подходящих
            // конструктора (ThreadStart и ParameterizedThreadStart), и
            // компилятор отвечает CS0121 «неоднозначный вызов».
            Thread worker = new Thread(new ThreadStart(
                delegate { Run(owner, host, ip, port, timeoutMs); }));

            worker.IsBackground = true;
            worker.Name = "diag-route";

            // Замок снимается в Run, а не здесь. Если поток не запустился
            // (Start бросил), замок остался бы взятым навсегда, и все
            // следующие вызовы отвечали бы «проверка уже идёт» до перезапуска
            // приложения — снаружи это «кнопка перестала работать».
            try
            {
                worker.Start();
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref _busy, 0);
                Fail(owner, host, ip, "не удалось начать проверку: " + ex.GetType().Name + ": " + ex.Message);
            }

            return true;
        }

        /// <summary>
        /// Вся работа пробы. Выход ОБЯЗАН отправить терминальное сообщение:
        /// если обработчик промолчит, кнопка на экране останется в «…»
        /// навсегда, и это выглядит как зависание приложения, а не как отказ.
        /// </summary>
        private static void Run(MainActivity owner, string host, string ip, int port, int timeoutMs)
        {
            try
            {
                bool vpn = ZapretVpnService.IsRunning;

                owner.EmitLog("route: " + host + " — TCP, затем TLS со своим именем и с чужим (" +
                              RouteProbe.WrongSni + "), до " + (timeoutMs / 1000) + " с на соединение");

                string address;
                string via;
                string error;

                if (!Resolve(owner, host, ip, out address, out via, out error))
                {
                    Fail(owner, host, ip, error);
                    return;
                }

                owner.EmitLog("route: " + host + " → " + address + " (резолв: " + via + ")");

                RouteResult result = RouteProbe.Probe(host, address, port, timeoutMs);

                // Unknown — не вердикт о сети, а неразобранный адрес. Отдавать
                // его как «ok» значит показать человеку пустой kind и оставить
                // его гадать, что произошло.
                if (result.Kind == RouteKind.Unknown)
                {
                    Fail(owner, host, address, result.Reason.Length > 0
                        ? result.Reason
                        : "адрес не разобран: " + address);
                    return;
                }

                string kind = result.Kind.ToString();

                JSONObject payload = new JSONObject();
                payload.Put("ok", true);
                payload.Put("host", host);
                payload.Put("ip", address);
                payload.Put("port", port);
                payload.Put("kind", kind);
                payload.Put("russian", RouteProbe.Russian(result.Kind));
                payload.Put("suggest", RouteProbe.Suggest(result.Kind));
                payload.Put("tcpOk", result.TcpOk);
                payload.Put("rightOk", result.RightTlsOk);
                payload.Put("wrongOk", result.WrongTlsOk);

                // Чужое имя проверяется ТОЛЬКО когда своё не прошло (третье
                // соединение ради ответа, который уже не изменит вердикт, —
                // лишний круг по сети). Без этого признака `wrongOk=false` у
                // рабочего маршрута читается как «чужое имя режут», то есть
                // ровно наоборот.
                payload.Put("wrongChecked", !result.RightTlsOk);

                payload.Put("rtt", result.RttMs);
                payload.Put("reason", result.Reason);

                // Откуда снят замер — без этого два прогона (с VPN и без) не
                // сравнить: непонятно, отличаются они сетью или тем, что один
                // из них шёл через туннель.
                payload.Put("vpn", vpn);
                payload.Put("resolvedVia", via);

                owner.EmitResult("diag.route", payload);

                owner.EmitLog("route: " + host + " = " + kind +
                              " | tcp " + YesNo(result.TcpOk) +
                              ", своё имя " + YesNo(result.RightTlsOk) +
                              ", чужое " + (result.RightTlsOk ? "не проверялось" : YesNo(result.WrongTlsOk)) +
                              " | " + result.RttMs + " мс | " + address +
                              " | " + RouteProbe.Russian(result.Kind));
            }
            catch (Exception ex)
            {
                // Проба может упасть не сетевой ошибкой (например, на телефоне
                // нет TLS-стека нужной версии). Молчание в этом случае
                // неотличимо от зависания, поэтому называем и класс, и текст.
                Fail(owner, host, ip, ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _busy, 0);
            }
        }

        // ------------------------------------------------------- разрешение имени

        /// <summary>
        /// Разобрать имя. Правила здесь те же, что у прокси и у DNS-ответчика,
        /// и это не дублирование ради единообразия:
        ///
        ///   * сначала свой DoH (`Engine/Doh.cs`) — системный DNS этой сети
        ///     отдаёт подлог (youtube → 198.18.0.4), и проба честно измерила
        ///     бы чёрную дыру вместо сервера;
        ///   * системный `Dns.GetHostAddresses` — только когда VPN ВЫКЛЮЧЕН.
        ///     При включённом туннеле этот вызов идёт через наш же резолвер
        ///     (`Engine/DnsServer.cs`), то есть проба спрашивает себя же: если
        ///     туннель сломан, имя «не разрешится» и вердикт скажет «NoTcp» там,
        ///     где виноват наш резолвер. Спрашивать себя бессмысленно — лучше
        ///     честно ответить «имя не разрешилось» и назвать причину;
        ///   * IPv4 первым: на мобильных сетях IPv6 часто объявлен, но не
        ///     работает, и проба ушла бы в таймаут по несуществующему маршруту.
        /// </summary>
        private static bool Resolve(MainActivity owner, string host, string ip, out string address,
                                    out string via, out string error)
        {
            address = "";
            via = "";
            error = "";

            // Адрес передан явно — резолвить нечего. Так проверяют конкретный
            // адрес из hosts, не трогая DNS вообще.
            IPAddress direct;

            if (!string.IsNullOrEmpty(ip) && IPAddress.TryParse(ip, out direct))
            {
                address = direct.ToString();
                via = "адрес из запроса";
                return true;
            }

            if (IPAddress.TryParse(host, out direct))
            {
                address = direct.ToString();
                via = "адрес в запросе вместо имени";
                return true;
            }

            List<IPAddress> doh = Doh.Resolve(host);

            if (doh != null && doh.Count > 0)
            {
                address = PreferV4(doh);
                via = Doh.LastServer.Length > 0 ? "DoH " + Doh.LastServer : "DoH";

                return true;
            }

            if (ZapretVpnService.IsRunning)
            {
                error = "имя не разрешилось: DoH не ответил, а системный DNS при включённом VPN " +
                        "не спрашиваем — он идёт через наш же резолвер и вернёт не то, что нужно";

                owner.EmitLog("route: " + host + " — " + error);
                return false;
            }

            // DoH не ответил (сеть злая, 443 закрыт). Системный DNS лучше, чем
            // ничего, но подлог в нём надо назвать подлогом, а не измерять.
            try
            {
                IPAddress[] system = Dns.GetHostAddresses(host);

                if (system == null || system.Length == 0)
                {
                    error = "имя не разрешилось: ни DoH, ни системный DNS";
                    return false;
                }

                if (Doh.HasPoison(system))
                {
                    error = "системный DNS отдал подложный адрес (198.18/15), DoH не ответил — " +
                            "проверять нечего, это не свойство имени";
                    return false;
                }

                List<IPAddress> list = new List<IPAddress>(system);

                address = PreferV4(list);
                via = "системный DNS (DoH не ответил)";

                return true;
            }
            catch (Exception ex)
            {
                error = "имя не разрешилось: DoH молчит, системный DNS ответил ошибкой " +
                        ex.GetType().Name;
                return false;
            }
        }

        /// <summary>
        /// IPv4 первым, иначе первый из списка. Причина в комментарии к
        /// <see cref="Resolve"/>: объявленный, но нерабочий IPv6 даёт таймаут,
        /// который легко принять за блокировку.
        /// </summary>
        private static string PreferV4(List<IPAddress> addresses)
        {
            foreach (IPAddress candidate in addresses)
                if (candidate.AddressFamily == AddressFamily.InterNetwork)
                    return candidate.ToString();

            return addresses[0].ToString();
        }

        // ------------------------------------------------------------- сообщения

        /// <summary>
        /// Отказ: ошибка вызова, разрешения имени или исключение. Терминальное
        /// сообщение всё равно уходит — с `ok:false` и причиной словами.
        /// </summary>
        private static void Fail(MainActivity owner, string host, string ip, string error)
        {
            if (owner == null) return;

            JSONObject payload = new JSONObject();
            payload.Put("ok", false);
            payload.Put("host", host ?? "");
            payload.Put("ip", ip ?? "");
            payload.Put("error", error ?? "не удалось проверить");

            owner.EmitResult("diag.route", payload);
            owner.EmitLog("route: " + (string.IsNullOrEmpty(host) ? "(без имени)" : host) +
                          " — не проверено: " + (error ?? "не удалось проверить"));
        }

        private static string Trim(string value)
        {
            return value == null ? "" : value.Trim();
        }

        private static string YesNo(bool value)
        {
            return value ? "да" : "нет";
        }
    }
}
