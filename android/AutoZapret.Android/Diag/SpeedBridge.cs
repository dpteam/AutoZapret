using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using AutoZapret.Android.Engine;
using AutoZapret.Proxy;
using Org.Json;

namespace AutoZapret.Android.Diag
{
    /// <summary>
    /// Замер скорости скачивания — обработчик `net.speed`.
    ///
    /// ЗАЧЕМ ЭТО ОТДЕЛЬНОЕ ДЕЙСТВИЕ
    ///   Обход стоит скорости, и это не догадка: занижение окна TCP
    ///   (`WindowClamp`) режет потолок примерно до 80 КБ/с на соединение,
    ///   разрез ClientHello добавляет лишние пакеты на рукопожатии, а
    ///   `--dpi-desync-repeats` в движке шлёт подставной пакет несколько раз.
    ///   Человек при этом видит только «видео грузится медленнее» и не может
    ///   понять, виноват провайдер, YouTube или наша техника. Замер даёт число,
    ///   а не ощущение: включил обход — померил, выключил — померил, сравнил.
    ///
    /// ЧЕМ ЭТОТ ЗАМЕР ОТЛИЧАЕТСЯ ОТ ДЕСКТОПНОГО `net.speed`
    ///   На десктопе `net.speed` — это индикатор трафика: он отдаёт `down`/`up`
    ///   по счётчикам сетевых интерфейсов раз в секунду. Скачивания там нет
    ///   вовсе, и повторять нечего. Здесь наоборот: один раз скачиваем известный
    ///   объём и считаем Мбит/с. Счётчики интерфейса на Android для этого не
    ///   годятся — они показывают весь трафик телефона, включая чужой.
    ///
    /// ПОЧЕМУ СКАЧИВАЕМ ЧЕРЕЗ НАШ SOCKS5, А НЕ «ПРОСТО В ИНТЕРНЕТ»
    ///   Приложение исключено из VPN (`AddDisallowedApplication(PackageName)`,
    ///   иначе петля), поэтому его собственные сокеты идут мимо туннеля. То есть
    ///   прямой `TcpClient` из нашего процесса обход НЕ испытывает — и «замер с
    ///   обходом» показывал бы ту же скорость, что без него.
    ///
    ///   Трафик телефона идёт так: приложение → tun → hev → SOCKS5
    ///   127.0.0.1:порт → (движок) → интернет. Значит цена обхода — это ровно
    ///   то, что видно на этом SOCKS5. Поэтому при работающем обходе качаем
    ///   через `127.0.0.1:ActualPort` того самого прокси, к которому подключён
    ///   hev: тот же разрез, тот же `ForwardPort` в движок, то же занижение
    ///   окна. Ничего не подменяем и не упрощаем.
    ///
    /// ПОЧЕМУ ЭТИ ХОСТЫ
    ///   Нужен файл, который точно отдаст мегабайты (на `example.com` лежит
    ///   1 КБ, и замер по нему — это замер задержки, а не скорости):
    ///
    ///   1. `mirror.yandex.ru/debian/...Packages.xz` — 9,6 МБ, отдаётся и с
    ///      обходом, и без. Российское зеркало намеренно первым: маршрут к нему
    ///      DPI не трогает, поэтому разница между двумя замерами — это цена
    ///      САМОГО обхода, а не разница маршрутов до заграницы. Иначе сравнение
    ///      врало бы в обе стороны: «с обходом медленнее» могло бы значить
    ///      «заграница медленнее», а не «техника дорогая».
    ///   2. `speed.cloudflare.com/__down?bytes=N` — отдаёт ровно N байт, без
    ///      редиректов. Запасной путь для сетей, где зеркало Яндекса недоступно
    ///      (и заодно честный международный маршрут, если он нужен).
    ///   3. тот же Яндекс, другой файл — если первый переименуют в новом релизе
    ///      Debian. Дешёвая страховка: путь к `dists/stable` меняется, а
    ///      каталог `pool` живёт долго.
    ///
    /// ПРАВИЛО, ради которого файл написан именно так: любое завершение обязано
    /// отправить терминальное сообщение (`ok:true` или `ok:false`). Молчание
    /// неотличимо от поломки, а кнопка в интерфейсе осталась бы в «…» навсегда.
    /// </summary>
    internal static class SpeedBridge
    {
        /// <summary>Сколько качаем, если интерфейс не попросил иначе.</summary>
        private const int DefaultMb = 2;

        /// <summary>Меньше мегабайта мерить бессмысленно: погрешность больше разницы.</summary>
        private const int MinMb = 1;

        /// <summary>
        /// Потолок. 50 МБ на мобильном трафике — это уже «скачал себе счёт»,
        /// а не диагностика, и на медленной сети всё равно упрётся в лимит
        /// времени.
        /// </summary>
        private const int MaxMb = 50;

        /// <summary>
        /// Лимит одного замера. Без него на медленной сети (или на мёртвом
        /// маршруте) кнопка «зависает» на минуты, и человек закрывает
        /// приложение, не дождавшись ответа.
        /// </summary>
        private const int TimeLimitMs = 15000;

        /// <summary>
        /// Общий бюджет на все попытки, включая запасные хосты и запасной путь
        /// «напрямую». Один замер не должен длиться дольше — иначе получается
        /// «нажал и ушёл пить чай».
        /// </summary>
        private const int OverallBudgetMs = 25000;

        /// <summary>Меньше этого остатка новую попытку не начинаем: не успеет.</summary>
        private const int MinAttemptMs = 3000;

        /// <summary>Таймаут установки TCP и рукопожатия TLS.</summary>
        private const int ConnectTimeoutMs = 8000;

        /// <summary>
        /// Меньше этого объёма — не «скорость», а обрыв: на 16–20 КБ DPI рвёт
        /// поток, и Мбит/с из двух килобайт считать нельзя.
        /// </summary>
        private const int MinOkBytes = 32 * 1024;

        private const int ReadChunk = 16384;

        /// <summary>
        /// Порт обхода по умолчанию — тот же, что в настройках, в hev и в правилах.
        /// Нужен как третий способ убедиться, что обход живой (см. `BypassPort`).
        /// </summary>
        private const int DefaultPort = 1080;

        /// <summary>Заголовки ответа длиннее этого — уже не ответ, а мусор.</summary>
        private const int MaxHeaderBytes = 64 * 1024;

        /// <summary>
        /// 1 = замер уже идёт. Два одновременных замера конкурируют за канал и
        /// оба врут в меньшую сторону, поэтому второй запрос отклоняем — но
        /// отклоняем ОТВЕТОМ, а не тишиной.
        /// </summary>
        private static int _running;

        // ------------------------------------------------------------------ вход

        /// <summary>
        /// Взяли действие — обязаны отправить результат. Не взяли — вернуть false.
        /// </summary>
        public static bool Handle(MainActivity owner, string action, JSONObject msg)
        {
            if (!string.Equals(action, "net.speed", StringComparison.Ordinal)) return false;

            int mb = msg != null ? msg.OptInt("mb", DefaultMb) : DefaultMb;

            // Ноль и отрицательное — это не «скачай ничего», а отсутствующее
            // значение: интерфейс прислал пустое поле.
            if (mb < MinMb) mb = DefaultMb;
            if (mb > MaxMb) mb = MaxMb;

            if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            {
                owner.EmitLog("SPEED: запрос отклонён — замер уже идёт");

                JSONObject busy = new JSONObject();
                busy.Put("ok", false);
                busy.Put("error", "замер уже идёт");
                busy.Put("note", "замер уже идёт — дождитесь окончания");
                busy.Put("mbps", 0.0);
                busy.Put("bytes", 0);
                busy.Put("ms", 0);
                busy.Put("host", "");
                busy.Put("viaVpn", false);

                owner.EmitResult(action, busy);
                return true;
            }

            // Приведение к ThreadStart обязательно: без него анонимный делегат
            // неоднозначен между ThreadStart и ParameterizedThreadStart (CS0121).
            Thread thread = new Thread((ThreadStart)delegate { Run(owner, action, mb); })
            {
                IsBackground = true,
                Name = "net-speed"
            };

            try
            {
                thread.Start();
            }
            catch (Exception ex)
            {
                // Поток не поднялся — это тоже терминальный исход, а не тишина.
                Interlocked.Exchange(ref _running, 0);
                owner.EmitLog("SPEED: поток не запустился — " + ex.GetType().Name);

                Fail(owner, action, "не удалось запустить замер: " + ex.Message,
                     "", 0, false, 0);
            }

            return true;
        }

        // ------------------------------------------------------------------ прогон

        private static void Run(MainActivity owner, string action, int mb)
        {
            Stopwatch total = Stopwatch.StartNew();

            try
            {
                int targetBytes = mb * 1024 * 1024;

                // Живой прокси обхода — тот же, к которому подключён hev.
                // Именно его порт, а не «какой-нибудь»: иначе мерили бы другой
                // конвейер (например, без движка и без занижения окна).
                int proxyPort = BypassPort(owner);
                bool viaVpn = proxyPort > 0;

                owner.EmitLog("SPEED: " + mb + " МБ, лимит " + (TimeLimitMs / 1000) + " с · " +
                              (viaVpn
                                  ? "через обход SOCKS5 127.0.0.1:" + proxyPort
                                  : "напрямую — обход выключен"));

                List<string> failures = new List<string>();
                Result closest;

                Result result = TryAll(owner, targetBytes, proxyPort, total, failures, out closest);
                string extra = "";

                // Обход есть, но данных через него не пришло. Это САМО по себе
                // находка, но ответить «замер не удался» — значит оставить
                // человека без числа. Поэтому пробуем напрямую и честно пишем,
                // что мерили не через обход: «обход не работает, напрямую 45
                // Мбит/с» полезнее пустого экрана.
                if (result == null && viaVpn)
                {
                    owner.EmitLog("SPEED: через обход данных нет — пробую напрямую");

                    extra = "через обход не вышло (" + Join(failures) + ") — мерил напрямую";

                    failures = new List<string>();

                    result = TryAll(owner, targetBytes, 0, total, failures, out closest);

                    if (result != null) viaVpn = false;
                }

                total.Stop();

                if (result == null)
                {
                    // Ни одна цель не отдала объём. Причина важнее нуля в
                    // поле «скорость»: обрыв на 16 КБ и «нет сети» лечатся
                    // совершенно по-разному.
                    string reason = failures.Count > 0
                        ? "скачать не удалось: " + Join(failures)
                        : "скачать не удалось: ни один хост не ответил";

                    if (closest != null && closest.Bytes > 0)
                    {
                        reason += " · больше всего пришло с " + closest.Host +
                                  ": " + MbText(closest.Bytes);
                    }

                    owner.EmitLog("SPEED: " + reason);
                    Fail(owner, action, reason,
                         closest != null ? closest.Host : "",
                         closest != null ? closest.Bytes : 0,
                         viaVpn, total.ElapsedMilliseconds);
                    return;
                }

                Report(owner, action, result, viaVpn, mb, extra);
            }
            catch (Exception ex)
            {
                // Исключение внутри потока не должно уносить ответ с собой:
                // снаружи это выглядело бы как «нажал и ничего».
                total.Stop();

                try { owner.EmitLog("SPEED: ОШИБКА — " + ex.GetType().Name + ": " + ex.Message); }
                catch { }

                Fail(owner, action, ex.GetType().Name + ": " + ex.Message,
                     "", 0, false, total.ElapsedMilliseconds);
            }
            finally
            {
                Interlocked.Exchange(ref _running, 0);
            }
        }

        /// <summary>
        /// Перебрать хосты по очереди. Возвращает первый удачный замер или null;
        /// в `closest` — попытка, которой удалось больше всех (для причины отказа).
        /// </summary>
        private static Result TryAll(MainActivity owner, int targetBytes, int proxyPort,
                                     Stopwatch total, List<string> failures, out Result closest)
        {
            closest = null;

            foreach (Target target in Targets(targetBytes))
            {
                int left = OverallBudgetMs - (int)total.ElapsedMilliseconds;

                if (left < MinAttemptMs)
                {
                    failures.Add("время на замеры вышло");
                    return null;
                }

                Result r = Download(target, targetBytes, proxyPort, Math.Min(TimeLimitMs, left));

                if (r.Ok)
                {
                    owner.EmitLog("SPEED: " + r.Host + " — " + MbText(r.Bytes) + " за " +
                                  r.Ms + " мс, первый байт " + r.TtfbMs + " мс, " +
                                  MbpsText(r.Mbps) + " Мбит/с");
                    return r;
                }

                owner.EmitLog("SPEED: " + r.Host + " — не вышло: " + r.Error);

                failures.Add(r.Host + ": " + r.Error);

                if (closest == null || r.Bytes > closest.Bytes) closest = r;
            }

            return null;
        }

        /// <summary>
        /// Порт живого обхода или 0, если обход не работает.
        ///
        /// ПОЧЕМУ НЕ `ZapretVpnService.IsRunning`. Это статическое поле живёт в
        /// памяти процесса и обнуляется, когда сервис перезапускается (смена
        /// сети, перезапуск из интерфейса, обновление настроек). В этот момент
        /// обход УЖЕ поднят и трафик телефона уже идёт через него, а поле ещё
        /// пустое — и замер честно, но неверно назвал бы себя «напрямую».
        /// Проверено: в одном прогоне STATE показывал 27 соединений через обход,
        /// а замер в ту же секунду писал «обход выключен».
        ///
        /// ПОЧЕМУ МАЛО ПРОВЕРИТЬ ОДИН ПОРТ. Порт SOCKS5 открыт и в режиме
        /// «только прокси», когда VPN не поднят вовсе. Тогда телефон идёт мимо
        /// обхода, а порт слушает — и замер назвал бы это «через обход».
        /// Проверено: при выключенном VPN замер писал «через обход
        /// 127.0.0.1:18080», хотя через него не шёл ни один пакет.
        ///
        /// Поэтому нужны ОБА условия: VPN-сеть в системе есть (значит трафик
        /// приложений реально уходит в tun → hev → наш SOCKS5) И порт слушает.
        /// Первое берём у `ConnectivityManager`, а не из своей памяти: это
        /// системная правда, она не зависит от того, что мы успели записать.
        /// </summary>
        private static int BypassPort(MainActivity owner)
        {
            Socks5Proxy bypass = ZapretVpnService.Running;

            bool socksUp = bypass != null && bypass.IsRunning && bypass.ActualPort > 0;

            if (!VpnActive(owner))
            {
                // VPN нет — обхода нет, даже если прокси в режиме «только
                // прокси» слушает порт. Мерить через него было бы неправдой:
                // трафик телефона туда не идёт.
                return 0;
            }

            if (socksUp) return bypass.ActualPort;

            int port = 0;

            try
            {
                port = owner.GetSharedPreferences("autozapret", global::Android.Content.FileCreationMode.Private)
                            .GetInt("port", 0);
            }
            catch
            {
                return 0;
            }

            if (port > 0 && port <= 65535 && Listens(port)) return port;

            if (port != DefaultPort && Listens(DefaultPort)) return DefaultPort;

            return 0;
        }

        /// <summary>
        /// Поднят ли VPN в системе. Спрашиваем `ConnectivityManager`, а не своё
        /// поле: сеть с транспортом VPN существует ровно тогда, когда туннель
        /// установлен, и это не зависит от состояния нашего процесса.
        /// </summary>
        private static bool VpnActive(MainActivity owner)
        {
            try
            {
                global::Android.Net.ConnectivityManager manager =
                    owner.GetSystemService(global::Android.Content.Context.ConnectivityService)
                         as global::Android.Net.ConnectivityManager;

                if (manager != null)
                {
#pragma warning disable CA1422
                    foreach (global::Android.Net.Network network in manager.GetAllNetworks())
                    {
                        global::Android.Net.NetworkCapabilities caps =
                            manager.GetNetworkCapabilities(network);

                        if (caps == null) continue;

                        if (caps.HasTransport(global::Android.Net.TransportType.Vpn)) return true;
                    }
#pragma warning restore CA1422
                }
            }
            catch
            {
                // Нет доступа к сведениям о сетях — остаётся своё поле.
            }

            return ZapretVpnService.IsRunning;
        }

        /// <summary>Слушает ли кто-то 127.0.0.1:port. Короткий таймаут: это локальный порт.</summary>
        private static bool Listens(int port)
        {
            TcpClient probe = null;

            try
            {
                probe = new TcpClient();

                IAsyncResult ar = probe.BeginConnect("127.0.0.1", port, null, null);

                if (!ar.AsyncWaitHandle.WaitOne(400)) return false;

                probe.EndConnect(ar);
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                try { if (probe != null) probe.Close(); } catch { }
            }
        }

        // ---------------------------------------------------------------- цели

        /// <summary>Куда качать. Отдельный класс, чтобы список читался как данные.</summary>
        private sealed class Target
        {
            public string Host = "";
            public int Port = 443;
            public string Path = "/";

            /// <summary>Почему этот хост — чтобы это было видно в журнале и в отчёте.</summary>
            public string Why = "";
        }

        private static List<Target> Targets(int targetBytes)
        {
            List<Target> list = new List<Target>();

            // Российское зеркало первым: оно отдаёт объём и с обходом, и без,
            // поэтому разница между двумя замерами — цена самого обхода.
            list.Add(new Target
            {
                Host = "mirror.yandex.ru",
                Path = "/debian/dists/stable/main/binary-amd64/Packages.xz",
                Why = "зеркало Яндекса: маршрут не блокируется, видна цена самого обхода"
            });

            // Cloudflare отдаёт ровно столько, сколько попросили, и не редиректит.
            list.Add(new Target
            {
                Host = "speed.cloudflare.com",
                Path = "/__down?bytes=" + targetBytes.ToString(CultureInfo.InvariantCulture),
                Why = "Cloudflare speed test: международный маршрут"
            });

            // Тот же Яндекс, другой файл: путь внутри dists меняется от релиза
            // к релизу, а pool живёт долго.
            list.Add(new Target
            {
                Host = "mirror.yandex.ru",
                Path = "/debian/dists/stable/main/binary-amd64/Packages.gz",
                Why = "зеркало Яндекса, второй файл"
            });

            return list;
        }

        // -------------------------------------------------------------- замер

        /// <summary>Итог одной попытки.</summary>
        private sealed class Result
        {
            public bool Ok;
            public string Error = "";
            public string Host = "";
            public string Why = "";

            /// <summary>Сколько байт ТЕЛА пришло (заголовки не считаем).</summary>
            public long Bytes;

            /// <summary>Всё время замера: запрос → последний байт.</summary>
            public long Ms;

            /// <summary>Только передача тела, без ожидания первого байта.</summary>
            public long BodyMs;

            /// <summary>Сколько ждали первый байт тела (соединение + TLS + ответ).</summary>
            public long TtfbMs;

            public double Mbps;

            /// <summary>Остановились по лимиту времени.</summary>
            public bool StoppedByLimit;

            /// <summary>Чтение прервалось: таймаут или сброс.</summary>
            public bool Interrupted;

            /// <summary>Сервер закрыл поток, не отдав запрошенное.</summary>
            public bool ClosedEarly;
        }

        private static Result Download(Target target, int targetBytes, int proxyPort, int limitMs)
        {
            Result result = new Result();
            result.Host = target.Host;
            result.Why = target.Why;

            TcpClient client = null;
            Stream stream = null;

            try
            {
                string error;
                client = Open(target, proxyPort, out error);

                if (client == null)
                {
                    result.Error = error;
                    return result;
                }

                // Таймауты на сокет, а не только на чтение: рукопожатие TLS
                // читает через тот же поток, и без них оно висит до таймаута ОС.
                client.ReceiveTimeout = ConnectTimeoutMs;
                client.SendTimeout = ConnectTimeoutMs;

                stream = client.GetStream();

                // TLS, а не открытый HTTP: DPI принимает решение по рукопожатию,
                // и по открытому тексту мы мерили бы маршрут, которого у
                // человека нет. Проверку сертификата не отключаем — иначе
                // «замер прошёл» ничего не говорит о том, куда мы попали.
                SslStream ssl = new SslStream(stream, false);
                ssl.AuthenticateAsClient(target.Host);
                stream = ssl;

                string request =
                    "GET " + target.Path + " HTTP/1.1\r\n" +
                    "Host: " + target.Host + "\r\n" +
                    "User-Agent: AutoZapret-speed/1.0 (Android)\r\n" +
                    "Accept: */*\r\n" +
                    "Accept-Encoding: identity\r\n" +
                    "Connection: close\r\n\r\n";

                byte[] head = Encoding.ASCII.GetBytes(request);

                Stopwatch sw = Stopwatch.StartNew();

                stream.Write(head, 0, head.Length);
                stream.Flush();

                // ---- заголовки: читаем, пока не найдём пустую строку
                MemoryStream headBuf = new MemoryStream();
                byte[] buffer = new byte[ReadChunk];
                byte[] body = new byte[0];
                int bodyAt = -1;

                while (bodyAt < 0)
                {
                    int left = limitMs - (int)sw.ElapsedMilliseconds;

                    if (left <= 0)
                    {
                        result.Error = "ответ не начался за " + (limitMs / 1000) + " с";
                        return result;
                    }

                    bool interrupted;
                    int n = ReadSome(stream, buffer, buffer.Length, left, out interrupted);

                    if (n <= 0)
                    {
                        result.Error = interrupted
                            ? "ответ не пришёл (таймаут или сброс)"
                            : "соединение закрыто до ответа";
                        return result;
                    }

                    headBuf.Write(buffer, 0, n);

                    if (headBuf.Length > MaxHeaderBytes)
                    {
                        result.Error = "заголовки длиннее " + (MaxHeaderBytes / 1024) + " КБ";
                        return result;
                    }

                    byte[] all = headBuf.ToArray();
                    int split = HeaderEnd(all);

                    if (split < 0) continue;

                    // Код ответа проверяем до счёта байт: 301 или 403 — это не
                    // «медленно», а «не туда», и Мбит/с по странице ошибки
                    // вводили бы в заблуждение.
                    int status = StatusOf(all);

                    if (status != 200)
                    {
                        result.Error = "HTTP " + status;
                        return result;
                    }

                    bodyAt = split + 4;
                    result.TtfbMs = sw.ElapsedMilliseconds;

                    // Тело могло прийти в том же куске, что и заголовки: его
                    // обязательно считаем, иначе первые килобайты пропадут.
                    body = new byte[all.Length - bodyAt];
                    Buffer.BlockCopy(all, bodyAt, body, 0, body.Length);
                }

                // ---- тело
                long got = body.Length;
                long bodyFrom = sw.ElapsedMilliseconds;

                while (got < targetBytes)
                {
                    int left = limitMs - (int)sw.ElapsedMilliseconds;

                    if (left <= 0)
                    {
                        result.StoppedByLimit = true;
                        break;
                    }

                    int want = (int)Math.Min(buffer.Length, targetBytes - got);

                    bool interrupted;
                    int n = ReadSome(stream, buffer, want, left, out interrupted);

                    if (n <= 0)
                    {
                        // Различать обязательно: «поток замолчал» и «сервер
                        // закрыл» — это разные находки, и лечатся они по-разному.
                        if (interrupted) result.Interrupted = true;
                        else result.ClosedEarly = true;

                        break;
                    }

                    got += n;
                }

                long ms = sw.ElapsedMilliseconds;
                long bodyMs = ms - bodyFrom;

                if (bodyMs < 1) bodyMs = 1;

                result.Bytes = got;
                result.Ms = ms;
                result.BodyMs = bodyMs;

                if (got <= 0)
                {
                    result.Error = "тело ответа пустое";
                    return result;
                }

                // Мбит/с считаем по окну ПЕРЕДАЧИ, а не по всему замеру:
                // ожидание первого байта — это задержка, а не скорость, и на
                // быстром канале она исказила бы число вдвое. Само ожидание
                // отдаём отдельным полем `ttfbMs`, чтобы это было видно.
                result.Mbps = got * 8.0 / (bodyMs / 1000.0) / 1000000.0;

                if (got < MinOkBytes)
                {
                    result.Error = "пришло всего " + MbText(got) +
                                   (result.ClosedEarly
                                       ? " — поток закрылся, это обрыв, а не скорость"
                                       : " — это обрыв, а не скорость");
                    return result;
                }

                result.Ok = true;
                return result;
            }
            catch (Exception ex)
            {
                result.Error = ex.GetType().Name + ": " + ex.Message;
                return result;
            }
            finally
            {
                try { if (stream != null) stream.Dispose(); } catch { }
                try { if (client != null) client.Close(); } catch { }
            }
        }

        /// <summary>
        /// Соединение с целью: через обход (SOCKS5 на 127.0.0.1) или напрямую.
        ///
        /// Через обход — по имени, а не по адресу: резолвит прокси, своим DoH.
        /// На телефоне системный DNS отдаёт подлоги, и прямой резолв увёл бы
        /// замер в чёрную дыру.
        /// </summary>
        private static TcpClient Open(Target target, int proxyPort, out string error)
        {
            if (proxyPort > 0)
            {
                return Socks5Client.Connect("127.0.0.1", proxyPort,
                                            target.Host, target.Port,
                                            ConnectTimeoutMs, out error);
            }

            error = null;
            TcpClient client = null;

            try
            {
                client = new TcpClient();
                client.NoDelay = true;

                IAsyncResult ar = client.BeginConnect(target.Host, target.Port, null, null);

                if (!ar.AsyncWaitHandle.WaitOne(ConnectTimeoutMs))
                {
                    client.Close();
                    error = target.Host + ":" + target.Port + " — таймаут TCP";
                    return null;
                }

                client.EndConnect(ar);

                return client;
            }
            catch (Exception ex)
            {
                if (client != null) { try { client.Close(); } catch { } }

                // Код ошибки — не украшение: NetworkUnreachable и
                // ConnectionRefused лечатся по-разному, а снаружи оба выглядят
                // как «не подключиться».
                SocketException se = ex as SocketException;

                error = target.Host + ":" + target.Port + " — " +
                        (se != null ? se.SocketErrorCode.ToString() : ex.Message);

                return null;
            }
        }

        /// <summary>
        /// Одно чтение с таймаутом. `interrupted` = «за отведённое время ничего
        /// не пришло или поток оборвался», то есть не конец данных по EOF.
        /// </summary>
        private static int ReadSome(Stream stream, byte[] buffer, int count, int timeoutMs,
                                    out bool interrupted)
        {
            interrupted = false;

            try
            {
                // Таймаут ставим только там, где поток его поддерживает:
                // MemoryStream на такое бросает InvalidOperationException, и
                // общий catch превратил бы живой поток в «закрыт».
                if (stream.CanTimeout) stream.ReadTimeout = Math.Max(1, timeoutMs);

                return stream.Read(buffer, 0, count);
            }
            catch (IOException)
            {
                interrupted = true;
                return 0;
            }
            catch (ObjectDisposedException)
            {
                return 0;
            }
        }

        /// <summary>Позиция CRLFCRLF — конец заголовков. -1, если ещё не пришёл.</summary>
        private static int HeaderEnd(byte[] data)
        {
            for (int i = 0; i + 3 < data.Length; i++)
            {
                if (data[i] == 13 && data[i + 1] == 10 && data[i + 2] == 13 && data[i + 3] == 10)
                    return i;
            }

            return -1;
        }

        /// <summary>Код ответа из первой строки. 0 — строку не разобрать.</summary>
        private static int StatusOf(byte[] data)
        {
            int end = Math.Min(data.Length, 32);
            string line = Encoding.ASCII.GetString(data, 0, end);

            int space = line.IndexOf(' ');
            if (space < 0) return 0;

            int code = 0;
            int digits = 0;

            for (int i = space + 1; i < line.Length && digits < 3; i++)
            {
                if (line[i] < '0' || line[i] > '9') break;

                code = code * 10 + (line[i] - '0');
                digits++;
            }

            return digits == 3 ? code : 0;
        }

        // --------------------------------------------------------------- ответ

        private static void Report(MainActivity owner, string action, Result r,
                                   bool viaVpn, int mb, string extra)
        {
            JSONObject payload = new JSONObject();

            payload.Put("ok", true);
            payload.Put("mbps", Safe(r.Mbps));
            payload.Put("bytes", r.Bytes);
            payload.Put("ms", r.Ms);
            payload.Put("host", r.Host);
            payload.Put("viaVpn", viaVpn);
            payload.Put("ttfbMs", r.TtfbMs);
            payload.Put("mb", mb);
            payload.Put("note", Note(r, viaVpn, mb, extra));

            owner.EmitLog("SPEED: " + MbpsText(r.Mbps) + " Мбит/с " +
                          (viaVpn ? "через обход" : "напрямую") +
                          " (" + r.Host + ", " + MbText(r.Bytes) + ")");

            owner.EmitResult(action, payload);
        }

        private static string Note(Result r, bool viaVpn, int mb, string extra)
        {
            string note = viaVpn
                ? "через обход (SOCKS5 127.0.0.1 — то же, через что идёт трафик телефона)"
                : "напрямую, без обхода";

            if (extra.Length > 0) note += " · " + extra;
            if (r.Why.Length > 0) note += " · " + r.Why;

            if (r.StoppedByLimit)
            {
                note += " · остановлено по лимиту " + (TimeLimitMs / 1000) + " с: " +
                        MbText(r.Bytes) + " из " + mb + " МБ";
            }
            else if (r.Interrupted)
            {
                note += " · поток замолчал на " + MbText(r.Bytes);
            }
            else if (r.ClosedEarly)
            {
                note += " · сервер закрыл поток на " + MbText(r.Bytes);
            }

            // Первый байт — это задержка, а не скорость. Если он занял заметную
            // часть замера, человек должен это видеть, иначе решит, что канал
            // медленный, и пойдёт менять технику.
            if (r.TtfbMs > 0 && r.Ms > 0 && r.TtfbMs * 4 > r.Ms)
            {
                note += " · первый байт " + r.TtfbMs + " мс из " + r.Ms +
                        ": заметная часть времени ушла на соединение, а не на передачу";
            }

            return note;
        }

        /// <summary>
        /// Терминальное сообщение об отказе. Не бросает: вызывается из catch,
        /// и второе исключение здесь уронило бы поток без ответа.
        /// </summary>
        private static void Fail(MainActivity owner, string action, string reason,
                                 string host, long bytes, bool viaVpn, long elapsedMs)
        {
            try
            {
                JSONObject payload = new JSONObject();

                payload.Put("ok", false);
                payload.Put("error", reason);
                payload.Put("note", reason);
                payload.Put("mbps", 0.0);
                payload.Put("bytes", bytes);
                payload.Put("ms", (int)elapsedMs);
                payload.Put("host", host ?? "");
                payload.Put("viaVpn", viaVpn);

                owner.EmitResult(action, payload);
            }
            catch
            {
            }
        }

        // ------------------------------------------------------------ мелочи

        /// <summary>JSON не терпит NaN и бесконечность: такой Put бросает.</summary>
        private static double Safe(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return 0.0;

            return Math.Round(value, 1);
        }

        private static string MbpsText(double value)
        {
            return Safe(value).ToString("0.0", CultureInfo.InvariantCulture);
        }

        private static string MbText(long bytes)
        {
            return (bytes / 1024.0 / 1024.0).ToString("0.00", CultureInfo.InvariantCulture) + " МБ";
        }

        private static string Join(List<string> items)
        {
            if (items == null || items.Count == 0) return "причина неизвестна";

            return string.Join("; ", items.ToArray());
        }
    }
}
