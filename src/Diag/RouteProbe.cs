using System;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace AutoZapret.Diag
{
    /// <summary>
    /// Тип маршрута к имени — ось, ортогональная <see cref="BlockKind"/>.
    ///
    /// <see cref="BlockKind"/> отвечает на вопрос «что именно сделал DPI с нашим
    /// TLS» (RST, alert, тишина, подмена). Здесь другой вопрос: «доходит ли до
    /// этого имени пакет вообще и проходит ли ИМЕННО ЭТО имя».
    ///
    /// Зачем разделять. Один и тот же симптом «не открывается» означает пять
    /// разных вещей, и лечатся они по-разному:
    ///
    ///   * адрес не пускает (NoTcp) — ни hosts, ни обход не помогут, нужен туннель;
    ///   * адрес пускает, но имя в SNI режут (SniFilter) — нужен обход;
    ///   * TLS режут целиком, без разбора имени (TlsBlocked) — тоже обход, но
    ///     искать другой адрес бессмысленно;
    ///   * адрес не обслуживает TLS (DeadEndpoint) — другой адрес или порт;
    ///   * всё проходит (Works) — запись рабочая, трогать нечего.
    ///
    /// Раньше <see cref="TlsBlocked"/> и <see cref="DeadEndpoint"/> были одним
    /// вердиктом, и совет «адрес мёртв, искать другой» уводил человека от
    /// решения: youtube не мёртв, его режут.
    /// </summary>
    public enum RouteKind
    {
        /// <summary>Не проверяли (пустой или неразобранный адрес) — это не вердикт.</summary>
        Unknown = 0,

        /// <summary>Маршрут рабочий: TLS с настоящим именем поднялся.</summary>
        Works,

        /// <summary>
        /// Блок по имени: TCP есть, TLS с настоящим SNI рвётся, а с чужим
        /// (example.org) на тот же адрес — проходит. Значит DPI смотрит в
        /// ClientHello, а не на адрес.
        /// </summary>
        SniFilter,

        /// <summary>
        /// TLS режут целиком: TCP есть, но рукопожатие не поднимается ни на
        /// своё имя, ни на чужое, и адрес при этом молчит или сбрасывает
        /// соединение. Разбора по имени нет — фильтр рубит весь TLS до него.
        /// </summary>
        TlsBlocked,

        /// <summary>
        /// Адрес не обслуживает TLS: он ответил не-TLS данными или закрыл
        /// соединение, не сказав ни байта. Это не блокировка, а «здесь нет
        /// TLS» — другой адрес или другой порт.
        /// </summary>
        DeadEndpoint,

        /// <summary>
        /// TCP не устанавливается — блок по адресу. Desync не поможет: пакет
        /// не доходит до точки, где DPI принимает решение по имени.
        /// </summary>
        NoTcp
    }

    /// <summary>
    /// Чем закончилась одна попытка TLS-рукопожатия. Нужно, чтобы отличить
    /// «режут» от «здесь нет TLS»: у обоих провал, а причины разные.
    ///
    /// Значения — это наблюдаемые признаки, а не догадки. Проверены на
    /// локальных слушателях (там поведение известно точно) и на живых адресах;
    /// см. комментарий к <see cref="RouteProbe.Classify"/>.
    /// </summary>
    public enum TlsOutcome
    {
        /// <summary>Рукопожатие состоялось.</summary>
        Ok = 0,

        /// <summary>
        /// Тишина до таймаута: пакеты ушли и не вернулись. Подпись DPI,
        /// который просто выбрасывает ClientHello.
        /// </summary>
        Silence,

        /// <summary>
        /// Сброс (RST) или обрыв соединения после ClientHello.
        /// </summary>
        Reset,

        /// <summary>
        /// Собеседник закрыл соединение, не сказав ни байта (FIN, 0 байт).
        /// </summary>
        Closed,

        /// <summary>
        /// Собеседник ответил, но это не TLS (чужой протокол, мусор).
        /// </summary>
        NotTls,

        /// <summary>Прочий отказ (alert, ошибка протокола) — трактуем как блок.</summary>
        Failed
    }

    public sealed class RouteResult
    {
        public string Host = "";
        public string Ip = "";
        public int Port = 443;

        public RouteKind Kind = RouteKind.Unknown;

        /// <summary>Технические подробности замера: сколько занял TCP, чем кончилось каждое имя.</summary>
        public string Reason = "";

        public bool TcpOk;
        public bool RightTlsOk;
        public bool WrongTlsOk;

        /// <summary>Чем именно кончилась попытка с настоящим именем (важно для вердикта).</summary>
        public TlsOutcome RightOutcome = TlsOutcome.Ok;

        /// <summary>Чем именно кончилась попытка с чужим именем.</summary>
        public TlsOutcome WrongOutcome = TlsOutcome.Ok;

        /// <summary>Время установки TCP, мс. Это и есть «один круг» до сервера.</summary>
        public int RttMs;
    }

    /// <summary>
    /// Проверка «маршрут до имени»: два-три соединения, один вывод.
    ///
    /// Почему именно так, а не через curl или HTTP. Нам нужен не ответ сайта,
    /// а различие «адрес не пускает» / «имя не пускает». Его видно только на
    /// уровне TLS-рукопожатия: если подставить в SNI другое имя и рукопожатие
    /// пройдёт, то адрес доступен, а режут ровно это имя. Ни один HTTP-клиент
    /// такого сравнения не делает — он всегда идёт с настоящим именем.
    /// </summary>
    public static class RouteProbe
    {
        /// <summary>
        /// Имя-пустышка для второго рукопожатия. `example.org` выбран потому,
        /// что он есть в любом списке «безобидных» имён: если DPI фильтрует по
        /// чёрному списку, это имя он пропускает. Подставлять сюда имя того же
        /// сайта бессмысленно — проверка ничего не покажет.
        /// </summary>
        public const string WrongSni = "example.org";

        // ------------------------------------------------------------------ разбор

        /// <summary>
        /// Упрощённая классификация: только три флага, без подробностей о том,
        /// ЧЕМ кончилась попытка. Оставлена для вызовов, у которых подробностей
        /// нет, и для проверок «TCP важнее TLS».
        ///
        /// Провал обоих имён здесь трактуется как <see cref="RouteKind.TlsBlocked"/>,
        /// а не как <see cref="RouteKind.DeadEndpoint"/>. Это осознанный выбор
        /// по умолчанию: молчание и сброс — это и подпись DPI, и подпись
        /// мёртвого сервера, различить их без подробностей нельзя, а ошибка в
        /// сторону «блокировка» дешевле. Совет «адрес мёртв, искать другой»
        /// уводит человека от решения, совет «включи обход» — в худшем случае
        /// бесполезен. Подробный разбор делает <see cref="Decide(bool, TlsOutcome, TlsOutcome)"/>.
        /// </summary>
        public static RouteKind Decide(bool tcpOk, bool rightTlsOk, bool wrongTlsOk)
        {
            if (!tcpOk) return RouteKind.NoTcp;
            if (rightTlsOk) return RouteKind.Works;
            if (wrongTlsOk) return RouteKind.SniFilter;
            return RouteKind.TlsBlocked;
        }

        /// <summary>
        /// Настоящая классификация: с признаками того, чем кончилась каждая
        /// попытка. public для selftest — на живой сети сегодня может ничего не
        /// резаться, и проверка «прошла» бы, ничего не проверив.
        ///
        /// Порядок разбора и почему он такой:
        ///
        ///   1. TCP не встал — говорить о TLS нечего. Вердикт про адрес важнее
        ///      всего остального и лечится иначе (туннель, а не обход).
        ///   2. Настоящее имя прошло — маршрут рабочий, и неважно, что там
        ///      ответило на чужое имя.
        ///   3. Чужое имя прошло, настоящее нет — блок по имени.
        ///   4. Ни одно не прошло, но адрес ЯВНО не-TLS: ответил мусором
        ///      (<see cref="TlsOutcome.NotTls"/>) или закрыл соединение молча
        ///      (<see cref="TlsOutcome.Closed"/>) — это не блокировка, здесь
        ///      просто нет TLS. Только эти два признака дают DeadEndpoint.
        ///   5. Всё остальное (тишина, сброс, alert) — блок.
        ///
        /// Почему сброс — блок, а не «адрес мёртв». RST после ClientHello —
        /// штатный приём DPI (он же BlockKind.TcpReset в DeepProbe). Отличить
        /// его от RST мёртвого сервера по сети нельзя, а живой замер показал,
        /// что «мёртвые» адреса из прошлого прогона отвечают именно тишиной,
        /// то есть блокировкой. Поэтому сброс уходит в блокировку.
        /// </summary>
        public static RouteKind Decide(bool tcpOk, TlsOutcome right, TlsOutcome wrong)
        {
            if (!tcpOk) return RouteKind.NoTcp;
            if (right == TlsOutcome.Ok) return RouteKind.Works;
            if (wrong == TlsOutcome.Ok) return RouteKind.SniFilter;

            // Адрес явно не обслуживает TLS: либо сказал что-то не-TLS, либо
            // закрыл соединение, не сказав ни байта. Это единственные два
            // признака, которые DPI не изображает: блокирующая коробка молчит
            // или сбрасывает, но не отвечает вежливым FIN и не присылает
            // осмысленный чужой протокол.
            if (right == TlsOutcome.NotTls || wrong == TlsOutcome.NotTls) return RouteKind.DeadEndpoint;
            if (right == TlsOutcome.Closed || wrong == TlsOutcome.Closed) return RouteKind.DeadEndpoint;

            return RouteKind.TlsBlocked;
        }

        /// <summary>Что это значит — человеческими словами, для экрана и отчёта.</summary>
        public static string Russian(RouteKind kind)
        {
            switch (kind)
            {
                case RouteKind.Works: return "работает";
                case RouteKind.SniFilter: return "соединение по IP есть, но TLS с этим именем рвётся, а с чужим — проходит";
                case RouteKind.TlsBlocked: return "TCP есть, но TLS не поднимается ни на своё, ни на чужое имя";
                case RouteKind.DeadEndpoint: return "адрес закрывает соединение";
                case RouteKind.NoTcp: return "TCP не устанавливается (блок по адресу)";
                default: return "не проверено";
            }
        }

        /// <summary>
        /// Что делать. Пустая строка у <see cref="RouteKind.Works"/> — это не
        /// забытый текст, а осознанно: совет «всё хорошо» только занимает место
        /// на экране.
        ///
        /// Советы обязаны не пересекаться, иначе вердикты неразличимы по смыслу:
        ///   * у <see cref="RouteKind.SniFilter"/> и <see cref="RouteKind.TlsBlocked"/>
        ///     нет слова «hosts» даже в виде «не поможет» — иначе человек читает
        ///     совет как «поправь hosts» и идёт делать бесполезное;
        ///   * у <see cref="RouteKind.DeadEndpoint"/> нет ни «обхода», ни «zapret»:
        ///     тут нечего обходить, адрес не обслуживает TLS.
        /// </summary>
        public static string Suggest(RouteKind kind)
        {
            switch (kind)
            {
                case RouteKind.NoTcp:
                    return "нужен туннель или прокси: ни hosts, ни обход не помогут, адрес не пускает";
                case RouteKind.SniFilter:
                    return "блок по имени: нужен DPI-обход (zapret); адрес тут ни при чём — подмена адреса не поможет";
                case RouteKind.TlsBlocked:
                    return "TLS режут целиком, без разбора имени: нужен DPI-обход (zapret); другой адрес того же сервера не поможет";
                case RouteKind.DeadEndpoint:
                    return "адрес не обслуживает TLS: нужен другой адрес или другой порт";
                default:
                    return "";
            }
        }

        // ------------------------------------------------------------------ замер

        /// <summary>
        /// Замер: TCP -> TLS с настоящим именем -> (только если не прошло) TLS
        /// с чужим именем. Третье соединение не делается, когда второе прошло:
        /// это лишний круг по сети ради ответа, который уже не изменит вердикт.
        /// </summary>
        public static RouteResult Probe(string host, string ip, int port = 443, int timeoutMs = 8000)
        {
            RouteResult result = new RouteResult
            {
                Host = host ?? "",
                Ip = ip ?? "",
                Port = port
            };

            IPAddress address;
            if (!IPAddress.TryParse(result.Ip, out address))
            {
                // Адрес не разобран — это не «маршрут мёртв», а ошибка вызова.
                // Называть это DeadEndpoint значило бы врать о сети.
                result.Kind = RouteKind.Unknown;
                result.Reason = "адрес не разобран: " + result.Ip;
                return result;
            }

            Stopwatch sw = Stopwatch.StartNew();
            TcpClient client;
            string tcpReason;
            bool tcpOk = Connect(address, port, timeoutMs, out client, out tcpReason);

            result.RttMs = (int)sw.ElapsedMilliseconds;

            if (!tcpOk)
            {
                result.Kind = Decide(false, TlsOutcome.Failed, TlsOutcome.Failed);
                result.Reason = "TCP: " + tcpReason;
                return result;
            }

            result.TcpOk = true;

            string rightReason;
            using (client)
                result.RightOutcome = Handshake(client, result.Host, timeoutMs, out rightReason);

            result.RightTlsOk = result.RightOutcome == TlsOutcome.Ok;

            string wrongReason = "не проверялось: своё имя прошло";
            result.WrongOutcome = TlsOutcome.Ok;

            if (!result.RightTlsOk)
            {
                // Отдельное соединение: после неудачного рукопожатия поток
                // непригоден, а нам нужен честный второй заход.
                TcpClient second;
                string secondTcp;
                if (Connect(address, port, timeoutMs, out second, out secondTcp))
                {
                    using (second)
                        result.WrongOutcome = Handshake(second, WrongSni, timeoutMs, out wrongReason);
                }
                else
                {
                    // Адрес перестал пускать даже TCP между двумя заходами —
                    // рукопожатия не будет, и это тоже ответ.
                    result.WrongOutcome = TlsOutcome.Failed;
                    wrongReason = "TCP: " + secondTcp;
                }

                result.WrongTlsOk = result.WrongOutcome == TlsOutcome.Ok;
            }

            result.Kind = Decide(result.TcpOk, result.RightOutcome, result.WrongOutcome);
            result.Reason = "TCP " + result.RttMs + " мс; TLS " + Display(result.Host) + ": " +
                            rightReason + "; TLS " + WrongSni + ": " + wrongReason;

            return result;
        }

        private static bool Connect(IPAddress address, int port, int timeoutMs, out TcpClient client, out string reason)
        {
            client = null;
            reason = "";

            TcpClient candidate = new TcpClient(address.AddressFamily);

            try
            {
                // BeginConnect + WaitOne, а не Connect с таймаутом: у TcpClient
                // нет таймаута на подключение, и без ожидания проба висит
                // столько, сколько скажет ядро (до двух минут на мёртвом адресе).
                IAsyncResult ar = candidate.BeginConnect(address, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(timeoutMs))
                {
                    reason = "таймаут";
                    try { candidate.Close(); } catch { }
                    return false;
                }

                candidate.EndConnect(ar);
                client = candidate;
                return true;
            }
            catch (Exception ex)
            {
                reason = Text(ex);
                try { candidate.Close(); } catch { }
                return false;
            }
        }

        /// <summary>
        /// Рукопожатие с заданным SNI. Возвращает не только «прошло/нет», но и
        /// признак того, как именно не прошло: от него зависит, блок это или
        /// «здесь нет TLS».
        ///
        /// Сертификат здесь НЕ проверяется намеренно, и это не дыра:
        ///
        ///   * вопрос пробы — «пускают ли имя», а не «тот ли это сервер».
        ///     Настоящее имя, подменённое DPI, тоже даст успешное рукопожатие,
        ///     и это правильно: блока по имени нет, а подмену сертификата
        ///     ловит другая ось — <see cref="BlockKind.TlsMitm"/> в DeepProbe;
        ///   * чужое имя (`example.org`) идёт на тот же anycast-адрес, где
        ///     правильного сертификата для него не будет НИКОГДА. Проверка
        ///     цепочки объявила бы рабочий маршрут «мёртвым» ровно в том случае,
        ///     ради которого проба и делается.
        ///
        /// Отзыв тоже не проверяем: CRL ходит в сеть, а сеть — то, что мы здесь
        /// и измеряем; недоступный CRL дал бы отказ на исправном сертификате.
        /// </summary>
        private static TlsOutcome Handshake(TcpClient client, string sni, int timeoutMs, out string reason)
        {
            reason = "";

            try
            {
                // Таймауты на сокете: SslStream читает через NetworkStream и
                // уважает их. Без этого молчащий сервер держит рукопожатие до
                // системного предела, и одна проба занимает минуты.
                client.ReceiveTimeout = timeoutMs;
                client.SendTimeout = timeoutMs;

                SslClientAuthenticationOptions options = new SslClientAuthenticationOptions
                {
                    TargetHost = sni,
                    // None = выбрать лучший протокол, который умеет система.
                    // Жёсткий TLS 1.3 на старой Windows дал бы «блок» там, где
                    // виновата сама система, а не провайдер.
                    EnabledSslProtocols = SslProtocols.None,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    RemoteCertificateValidationCallback = delegate { return true; }
                };

                using (SslStream ssl = new SslStream(client.GetStream(), false))
                {
                    ssl.AuthenticateAsClient(options);
                }

                reason = "прошёл";
                return TlsOutcome.Ok;
            }
            catch (Exception ex)
            {
                TlsOutcome outcome = Classify(ex);
                reason = OutcomeText(outcome);
                return outcome;
            }
        }

        // ------------------------------------------------------------ признаки

        /// <summary>
        /// Чем кончилась попытка — по исключению. Чистая функция, public для
        /// selftest: подписи ниже проверены на локальных слушателях, где
        /// поведение известно точно, и на живых адресах.
        ///
        /// Что наблюдалось (Windows, .NET 9, живой прогон 30.11.2026):
        ///
        ///   слушатель принял и закрыл (FIN)   -> IOException «unexpected EOF
        ///                                        or 0 bytes» = Closed
        ///   слушатель принял и молчит         -> IOException -> SocketException
        ///                                        10060 TimedOut = Silence
        ///   слушатель принял и сбросил (RST)  -> SocketException 10054 = Reset
        ///   порт 80 (HTTP вместо TLS)         -> AuthenticationException
        ///                                        «corrupted frame» = NotTls
        ///   youtube / discord (DPI)           -> 10060 TimedOut = Silence
        ///   адрес с RST на любой ClientHello -> 10054 = Reset
        ///
        /// Порядок важен: SocketException смотрится первым, потому что таймаут
        /// приходит как IOException с вложенным SocketException(10060), и по
        /// тексту «Unable to read data» его не отличить от обрыва.
        /// </summary>
        public static TlsOutcome Classify(Exception ex)
        {
            if (ex == null) return TlsOutcome.Ok;

            SocketException socket = FindSocket(ex);
            if (socket != null)
            {
                switch (socket.SocketErrorCode)
                {
                    case SocketError.TimedOut:
                        return TlsOutcome.Silence;
                    case SocketError.ConnectionReset:
                    case SocketError.ConnectionAborted:
                    case SocketError.ConnectionRefused:
                        return TlsOutcome.Reset;
                }
            }

            string text = CollectText(ex);

            if (text.Contains("timed out") || text.Contains("истекло") ||
                text.Contains("таймаут") || text.Contains("timeout"))
                return TlsOutcome.Silence;

            // «Received an unexpected EOF or 0 bytes from the transport stream»
            // — собеседник закрыл соединение, не сказав ни байта.
            if (text.Contains("unexpected eof") || text.Contains("0 bytes") ||
                text.Contains("0 байт") || text.Contains("преждевременн"))
                return TlsOutcome.Closed;

            // «Cannot determine the frame size or a corrupted frame was received»
            // — ответили данными, но это не TLS.
            if (text.Contains("corrupted frame") || text.Contains("frame size") ||
                text.Contains("record overflow") || text.Contains("wrong version number") ||
                text.Contains("неверный номер версии"))
                return TlsOutcome.NotTls;

            if (text.Contains("forcibly") || text.Contains("принудительно") ||
                text.Contains("reset by peer") || text.Contains("сброс"))
                return TlsOutcome.Reset;

            return TlsOutcome.Failed;
        }

        /// <summary>Признак словами — в Reason и в журнал.</summary>
        private static string OutcomeText(TlsOutcome outcome)
        {
            switch (outcome)
            {
                case TlsOutcome.Ok: return "прошёл";
                case TlsOutcome.Silence: return "тишина до таймаута";
                case TlsOutcome.Reset: return "сброс (RST)";
                case TlsOutcome.Closed: return "закрыто без ответа (0 байт)";
                case TlsOutcome.NotTls: return "ответил не-TLS";
                default: return "отказ рукопожатия";
            }
        }

        /// <summary>
        /// Короткая причина отказа для TCP. Имя класса исключения человеку не
        /// говорит ничего, а код ошибки сокета — говорит: таймаут, RST и «сеть
        /// недоступна» лечатся по-разному.
        /// </summary>
        private static string Text(Exception ex)
        {
            SocketException socket = FindSocket(ex);
            if (socket != null)
            {
                switch (socket.SocketErrorCode)
                {
                    case SocketError.TimedOut: return "таймаут";
                    case SocketError.ConnectionRefused: return "отказ в соединении";
                    case SocketError.ConnectionReset: return "сброс (RST)";
                    case SocketError.HostUnreachable:
                    case SocketError.NetworkUnreachable: return "сеть недоступна";
                    default: return socket.SocketErrorCode.ToString();
                }
            }

            if (ex is TimeoutException) return "таймаут";

            string text = ex.Message ?? "";
            int nl = text.IndexOfAny(new[] { '\r', '\n' });
            if (nl >= 0) text = text.Substring(0, nl);
            return text.Length > 80 ? text.Substring(0, 77) + "…" : text;
        }

        private static SocketException FindSocket(Exception ex)
        {
            Exception current = ex;
            for (int i = 0; i < 8 && current != null; i++)
            {
                SocketException socket = current as SocketException;
                if (socket != null) return socket;
                current = current.InnerException;
            }
            return null;
        }

        /// <summary>Все тексты цепочки в нижнем регистре: подписи приходят с разных уровней.</summary>
        private static string CollectText(Exception ex)
        {
            StringBuilder sb = new StringBuilder();
            Exception current = ex;
            for (int i = 0; i < 8 && current != null; i++)
            {
                sb.Append((current.Message ?? "").ToLowerInvariant()).Append(" | ");
                current = current.InnerException;
            }
            return sb.ToString();
        }

        /// <summary>Пустое имя в отчёте выглядело бы как «TLS : прошёл».</summary>
        private static string Display(string host)
        {
            return string.IsNullOrEmpty(host) ? "(без имени)" : host;
        }
    }
}
