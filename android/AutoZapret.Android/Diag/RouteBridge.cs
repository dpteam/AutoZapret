using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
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
    ///
    /// ПОЧЕМУ ЗАМЕРОВ ДВА, А НЕ ОДИН.
    ///   Прямой замер идёт сокетом нашего процесса. Android исключает наше
    ///   приложение из собственного туннеля (`AddDisallowedApplication` в
    ///   `ZapretVpnService`), иначе SOCKS5-соединение к себе же ушло бы в
    ///   туннель по кругу. Значит при включённом обходе прямой замер меряет
    ///   ФИЗИЧЕСКИЙ путь — тот же, что и при выключенном. Сравнить «с обходом»
    ///   и «без» по нему нельзя: различия там будут шумом сети, а не эффектом
    ///   обхода.
    ///
    ///   Поэтому, если обход работает, добавляется второй замер — через его
    ///   SOCKS5, то есть ровно тем путём, которым ходят приложения. Разница
    ///   между `kind` и `tunnelKind` и есть ответ на вопрос «помогает ли
    ///   включённый обход этому имени»: `SniFilter` + `tunnelKind=Works`
    ///   значит «помогает, оставь включённым», а `NoTcp` + `NoTcp` — «не
    ///   поможет, нужен туннель».
    /// </summary>
    internal static class RouteBridge
    {
        private const int DefaultPort = 443;

        /// <summary>
        /// Таймаут одного соединения. Прямой замер делает до трёх (TCP, TLS со
        /// своим именем, TLS с чужим), поэтому худший случай — 24 секунды.
        /// Меньше 8 секунд нельзя: на мобильной сети молчащий адрес иначе
        /// объявится «таймаутом» там, где он просто медленный.
        /// </summary>
        private const int DefaultTimeoutMs = 8000;

        private const int MinTimeoutMs = 1000;
        private const int MaxTimeoutMs = 20000;

        /// <summary>
        /// Таймаут замеров через обход. Короче прямого: локальный SOCKS5
        /// отвечает мгновенно, а если движок не поднялся, ждать 8 секунд на
        /// каждое из трёх соединений бессмысленно — это 24 секунды ожидания
        /// ответа, который уже известен.
        /// </summary>
        private const int TunnelTimeoutMs = 6000;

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
            //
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

                // Откуда снят замер — без этого два прогона (с обходом и без)
                // не сравнить: непонятно, отличаются они сетью или тем, что
                // один из них шёл через движок.
                payload.Put("vpn", vpn);
                payload.Put("resolvedVia", via);

                // Какая физическая сеть была в момент замера. Без этого две
                // строки таблицы «один хост, один адрес, разные вердикты»
                // выглядят как нестабильность пробы, хотя причина обычно в
                // том, что телефон ушёл с Wi-Fi на мобильную (или наоборот) —
                // у операторов блокировки по адресу разные.
                payload.Put("network", DescribeNetwork(owner));

                // Прямой замер — это физический путь, а не тот, которым ходят
                // приложения (см. комментарий к классу). Поэтому при живом
                // обходе добавляется второй замер через его SOCKS5.
                TunnelResult tunnel = Tunnel(owner, host, port);

                if (tunnel != null)
                {
                    payload.Put("tunnelPort", tunnel.Port);
                    payload.Put("tunnelKind", tunnel.Kind.ToString());
                    payload.Put("tunnelRussian", RouteProbe.Russian(tunnel.Kind));
                    payload.Put("tunnelTcpOk", tunnel.TcpOk);
                    payload.Put("tunnelRightOk", tunnel.RightTlsOk);
                    payload.Put("tunnelWrongOk", tunnel.WrongTlsOk);
                    payload.Put("tunnelError", tunnel.Error ?? "");
                }

                owner.EmitResult("diag.route", payload);

                owner.EmitLog("route: " + host + " = " + kind +
                              " | tcp " + YesNo(result.TcpOk) +
                              ", своё имя " + YesNo(result.RightTlsOk) +
                              ", чужое " + (result.RightTlsOk ? "не проверялось" : YesNo(result.WrongTlsOk)) +
                              " | " + result.RttMs + " мс | " + address +
                              " | обход " + (vpn ? "вкл" : "выкл") +
                              " | сеть " + DescribeNetwork(owner) +
                              " | " + RouteProbe.Russian(result.Kind));

                if (tunnel != null)
                {
                    owner.EmitLog("route: " + host + " через обход (" + tunnel.Port + ") = " +
                                  tunnel.Kind + " | tcp " + YesNo(tunnel.TcpOk) +
                                  ", своё имя " + YesNo(tunnel.RightTlsOk) +
                                  ", чужое " + (tunnel.RightTlsOk ? "не проверялось" : YesNo(tunnel.WrongTlsOk)) +
                                  " | " + RouteProbe.Russian(tunnel.Kind) +
                                  (tunnel.Kind == result.Kind
                                      ? " | вердикт тот же, что напрямую"
                                      : " | ВЕРДИКТ ДРУГОЙ, чем напрямую (" + kind + ")"));
                }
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

        // ------------------------------------------------- замер через обход

        /// <summary>Итог замера через SOCKS5 обхода.</summary>
        private sealed class TunnelResult
        {
            public int Port;
            public RouteKind Kind = RouteKind.Unknown;
            public bool TcpOk;
            public bool RightTlsOk;
            public bool WrongTlsOk;
            public string Error;
        }

        /// <summary>
        /// Второй замер — тем путём, которым ходят приложения: через SOCKS5
        /// работающего обхода. null — обхода нет, сравнивать не с чем.
        ///
        /// Порядок тот же, что у прямого замера: TCP (здесь — CONNECT через
        /// SOCKS5), затем TLS со своим именем, и только при провале — с чужим.
        /// </summary>
        private static TunnelResult Tunnel(MainActivity owner, string host, int port)
        {
            Socks5Proxy proxy = ZapretVpnService.Running;

            if (proxy == null) return null;

            int proxyPort = proxy.ActualPort;

            if (proxyPort <= 0) return null;

            TunnelResult result = new TunnelResult { Port = proxyPort };

            owner.EmitLog("route: " + host + " — второй замер через обход 127.0.0.1:" + proxyPort);

            try
            {
                string tcpReason;

                TcpClient client = ConnectThroughProxy(host, port, proxyPort, TunnelTimeoutMs, out tcpReason);

                if (client == null)
                {
                    // SOCKS5 не пустил — это про обход, а не про имя. Вердикт
                    // NoTcp здесь честен ровно в том смысле, что «через обход
                    // до адреса не дошли».
                    result.Kind = RouteKind.NoTcp;
                    result.Error = tcpReason;

                    return result;
                }

                result.TcpOk = true;

                TlsOutcome right;

                using (client)
                    right = Handshake(client, host, TunnelTimeoutMs);

                result.RightTlsOk = right == TlsOutcome.Ok;

                TlsOutcome wrong = TlsOutcome.Ok;

                if (!result.RightTlsOk)
                {
                    TcpClient second = ConnectThroughProxy(host, port, proxyPort, TunnelTimeoutMs, out tcpReason);

                    if (second == null)
                    {
                        wrong = TlsOutcome.Failed;
                    }
                    else
                    {
                        using (second)
                            wrong = Handshake(second, RouteProbe.WrongSni, TunnelTimeoutMs);
                    }

                    result.WrongTlsOk = wrong == TlsOutcome.Ok;
                }

                result.Kind = RouteProbe.Decide(result.TcpOk, right, wrong);

                return result;
            }
            catch (Exception ex)
            {
                result.Kind = RouteKind.NoTcp;
                result.Error = ex.GetType().Name + ": " + ex.Message;

                return result;
            }
        }

        /// <summary>
        /// Соединение до цели через локальный SOCKS5 обхода.
        ///
        /// Имя передаётся именем (ATYP=3), а не адресом: прокси сам разбирает
        /// его своим DoH, и это единственный способ увидеть, что именно
        /// получают приложения. Подставить сюда адрес из прямого замера —
        /// значит проверить не то, чем ходят приложения.
        /// </summary>
        private static TcpClient ConnectThroughProxy(string host, int port, int proxyPort,
                                                     int timeoutMs, out string reason)
        {
            reason = "";

            TcpClient client = null;

            try
            {
                client = new TcpClient();
                client.NoDelay = true;

                IAsyncResult ar = client.BeginConnect(IPAddress.Loopback, proxyPort, null, null);

                if (!ar.AsyncWaitHandle.WaitOne(timeoutMs))
                {
                    reason = "локальный SOCKS5 не принял соединение (таймаут)";
                    Close(client);
                    return null;
                }

                client.EndConnect(ar);

                client.ReceiveTimeout = timeoutMs;
                client.SendTimeout = timeoutMs;

                NetworkStream stream = client.GetStream();

                // Приветствие без аутентификации: наш прокси секрета не требует.
                stream.Write(new byte[] { 5, 1, 0 }, 0, 3);

                byte[] hello = ReadExact(stream, 2);

                if (hello == null || hello[1] != 0)
                {
                    reason = "SOCKS5 отказал в приветствии";
                    Close(client);
                    return null;
                }

                byte[] name = Encoding.ASCII.GetBytes(host);

                if (name.Length == 0 || name.Length > 255)
                {
                    reason = "имя не помещается в SOCKS5-запрос";
                    Close(client);
                    return null;
                }

                byte[] request = new byte[7 + name.Length];

                request[0] = 5;             // VER
                request[1] = 1;             // CONNECT
                request[2] = 0;             // RSV
                request[3] = 3;             // ATYP = доменное имя
                request[4] = (byte)name.Length;

                Buffer.BlockCopy(name, 0, request, 5, name.Length);

                request[5 + name.Length] = (byte)(port >> 8);
                request[6 + name.Length] = (byte)(port & 0xFF);

                stream.Write(request, 0, request.Length);

                byte[] reply = ReadExact(stream, 4);

                if (reply == null)
                {
                    reason = "SOCKS5 закрыл соединение на запросе";
                    Close(client);
                    return null;
                }

                // Дочитать адрес привязки: его длина зависит от типа, и без
                // этого следующие байты TLS-рукопожатия были бы съедены как
                // остаток ответа.
                int tail;

                switch (reply[3])
                {
                    case 1: tail = 4 + 2; break;
                    case 4: tail = 16 + 2; break;
                    case 3:
                        {
                            byte[] length = ReadExact(stream, 1);

                            if (length == null)
                            {
                                reason = "SOCKS5 оборвал ответ";
                                Close(client);
                                return null;
                            }

                            tail = length[0] + 2;
                            break;
                        }
                    default:
                        reason = "SOCKS5 ответил неизвестным типом адреса";
                        Close(client);
                        return null;
                }

                if (ReadExact(stream, tail) == null)
                {
                    reason = "SOCKS5 оборвал ответ";
                    Close(client);
                    return null;
                }

                if (reply[1] != 0)
                {
                    reason = "SOCKS5 не пустил: код " + reply[1];
                    Close(client);
                    return null;
                }

                return client;
            }
            catch (Exception ex)
            {
                reason = "SOCKS5: " + ex.GetType().Name;
                Close(client);

                return null;
            }
        }

        /// <summary>
        /// Рукопожатие с заданным SNI через уже установленное соединение.
        ///
        /// Сертификат здесь не проверяется — и это не дыра, а условие пробы:
        /// вопрос «пускают ли имя», а не «тот ли это сервер». Чужое имя
        /// (`example.org`) идёт на адрес, где правильного сертификата для него
        /// не будет никогда, и проверка цепочки объявила бы рабочий маршрут
        /// сломанным ровно в том случае, ради которого проба и делается.
        /// Подмену сертификата ловит другая ось — `BlockKind.TlsMitm`.
        ///
        /// Признак отказа берётся из `RouteProbe.Classify` — того же, что у
        /// прямого замера: своя копия разбора разошлась бы с ним на первой
        /// правке, и вердикты двух замеров перестали бы быть сравнимыми.
        /// </summary>
        private static TlsOutcome Handshake(TcpClient client, string sni, int timeoutMs)
        {
            try
            {
                client.ReceiveTimeout = timeoutMs;
                client.SendTimeout = timeoutMs;

                SslClientAuthenticationOptions options = new SslClientAuthenticationOptions
                {
                    TargetHost = sni,
                    EnabledSslProtocols = SslProtocols.None,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    RemoteCertificateValidationCallback = delegate { return true; }
                };

                using (SslStream ssl = new SslStream(client.GetStream(), false))
                {
                    ssl.AuthenticateAsClient(options);
                }

                return TlsOutcome.Ok;
            }
            catch (Exception ex)
            {
                return RouteProbe.Classify(ex);
            }
        }

        private static byte[] ReadExact(NetworkStream stream, int count)
        {
            byte[] buffer = new byte[count];
            int read = 0;

            try
            {
                while (read < count)
                {
                    int n = stream.Read(buffer, read, count - read);
                    if (n <= 0) return null;

                    read += n;
                }

                return buffer;
            }
            catch
            {
                return null;
            }
        }

        private static void Close(TcpClient client)
        {
            try { if (client != null) client.Close(); } catch { }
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

        /// <summary>
        /// Физические сети словами — для ответа и журнала.
        ///
        /// Зачем в ответе: вердикт «адрес не пускает» зависит от того, ЧЕРЕЗ
        /// КОГО идёт пакет. У оператора блокировка по адресу своя, у домашнего
        /// Wi-Fi своя, и два прогона одного хоста с разными вердиктами
        /// объясняются сменой сети, а не нестабильностью пробы. Без этого поля
        /// такие два прогона выглядят как «проверка врёт».
        ///
        /// Ошибку не считаем фатальной: сведения о сети — украшение ответа, а
        /// не его смысл. Не прочитались — пишем «неизвестна» и продолжаем.
        /// </summary>
        private static string DescribeNetwork(MainActivity owner)
        {
            try
            {
                List<string> networks = NetworkBinding.Describe(owner);

                if (networks == null || networks.Count == 0) return "неизвестна";

                return string.Join(", ", networks.ToArray());
            }
            catch
            {
                return "неизвестна";
            }
        }

        private static string YesNo(bool value)
        {
            return value ? "да" : "нет";
        }
    }
}
