using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using AutoZapret.Core;

namespace AutoZapret.Diag
{
    /// <summary>
    /// Тип блокировки. Взято из dpi-detector (MIT): бинарное «открылось/нет»
    /// слишком грубо — от причины зависит, какая стратегия поможет.
    /// </summary>
    public enum BlockKind
    {
        Ok,             // открылось
        Redirect,       // легитимный редирект
        Timeout,        // тишина: ни RST, ни ответа
        TcpReset,       // TCP RST в ответ на ClientHello -> fake/fakedsplit
        TlsAlert,       // поддельный TLS-алерт -> fake-tls
        TlsSpoof,       // мусор вместо TLS -> FAKE TLS AUTO
        TlsEof,         // обрыв на handshake при 0 байт (обычно RST)
        Truncated,      // заголовки пришли, тело оборвалось (типично 16-20 КБ)
        DnsFail,        // DNS не отвечает
        IspPage,        // домен резолвится в заглушку провайдера -> DoH/hosts
        LocalIp,        // домен резолвится в приватный IP
        OsError,        // прочая ошибка сокета

        // Ниже — стадии одного и того же «нет ответа». Раньше все они сваливались
        // в Timeout, и человек не мог понять, что чинить: адрес, SNI или сервер.
        SynDrop,        // TCP не установился (таймаут на connect) -> блок по IP
        TlsDrop,        // TCP есть, TLS не поднялся (таймаут рукопожатия) -> блок по SNI
        ReadTimeout,    // рукопожатие прошло, чтение висит -> сервер, а не DPI
        SendTimeout,    // рукопожатие прошло, зависла запись
        Refused,        // порт закрыт (ConnectionRefused) — это НЕ RST от firewall
        TlsMitm,        // сертификат подменён (имя не совпало или цепочка чужая)
        NoTls13,        // TLS 1.3 не проходит, а TLS 1.2 проходит

        Unknown
    }

    public static class BlockKindText
    {
        public static string Short(BlockKind kind)
        {
            switch (kind)
            {
                case BlockKind.Ok: return "OK";
                case BlockKind.Redirect: return "REDIR";
                case BlockKind.Timeout: return "TIMEOUT";
                case BlockKind.TcpReset: return "TLS RST";
                case BlockKind.TlsAlert: return "TLS ALERT";
                case BlockKind.TlsSpoof: return "TLS SPOOF";
                case BlockKind.TlsEof: return "TLS EOF";
                case BlockKind.Truncated: return "TRUNC";
                case BlockKind.DnsFail: return "DNS FAIL";
                case BlockKind.IspPage: return "ISP PAGE";
                case BlockKind.LocalIp: return "LOCAL IP";
                case BlockKind.OsError: return "OS ERR";
                case BlockKind.SynDrop: return "SYN DROP";
                case BlockKind.TlsDrop: return "TLS DROP";
                case BlockKind.ReadTimeout: return "READ TMO";
                case BlockKind.SendTimeout: return "SEND TMO";
                case BlockKind.Refused: return "REFUSED";
                case BlockKind.TlsMitm: return "TLS MITM";
                case BlockKind.NoTls13: return "NO TLS1.3";
                default: return "ERR";
            }
        }

        public static string Russian(BlockKind kind)
        {
            switch (kind)
            {
                case BlockKind.Ok: return "открывается";
                case BlockKind.Redirect: return "редирект";
                case BlockKind.Timeout: return "нет ответа (тихий DPI)";
                case BlockKind.TcpReset: return "RST на TLS-рукопожатии";
                case BlockKind.TlsAlert: return "поддельный TLS-алерт";
                case BlockKind.TlsSpoof: return "подмена TLS-ответа";
                case BlockKind.TlsEof: return "обрыв на рукопожатии";
                case BlockKind.Truncated: return "ответ обрезан (страница не догрузилась)";
                case BlockKind.DnsFail: return "DNS не отвечает";
                case BlockKind.IspPage: return "заглушка провайдера";
                case BlockKind.LocalIp: return "домен ведёт на локальный IP";
                case BlockKind.OsError: return "ошибка сети";
                case BlockKind.SynDrop: return "TCP не устанавливается (блок по IP)";
                case BlockKind.TlsDrop: return "TCP есть, TLS не поднимается (блок по SNI)";
                case BlockKind.ReadTimeout: return "сервер молчит после рукопожатия (это не DPI)";
                case BlockKind.SendTimeout: return "зависает отправка данных";
                case BlockKind.Refused: return "порт закрыт (отказ в соединении)";
                case BlockKind.TlsMitm: return "подменённый сертификат (перехват TLS)";
                case BlockKind.NoTls13: return "режут TLS 1.3, а TLS 1.2 проходит";
                default: return "неизвестно";
            }
        }

        public static bool IsOk(BlockKind kind)
        {
            return kind == BlockKind.Ok || kind == BlockKind.Redirect;
        }

        /// <summary>Какие семейства стратегий пробовать при таком типе блокировки.</summary>
        public static string[] Suggest(BlockKind kind)
        {
            switch (kind)
            {
                case BlockKind.TcpReset:
                case BlockKind.TlsEof:
                // Обрезка на 16–20 КБ лечится тем же семейством: DPI реагирует
                // на начало потока, и разрез/фейк на старте его обманывает.
                case BlockKind.Truncated:
                    return new[] { "SIMPLE FAKE", "general (ALT)", "general (ALT10)" };
                case BlockKind.TlsSpoof:
                    return new[] { "FAKE TLS AUTO", "FAKE TLS AUTO ALT", "FAKE TLS AUTO ALT3" };
                case BlockKind.TlsAlert:
                    return new[] { "general (ALT9)", "general (ALT13)", "general (ALT12)" };
                case BlockKind.Timeout:
                    return new[] { "general (ALT5)", "general (EXP)", "general (ALT7)" };
                case BlockKind.TlsDrop:
                    // TCP встал, а рукопожатие молчит — это блок по имени в SNI,
                    // и лечится он тем же семейством, что и RST на ClientHello.
                    return new[] { "SIMPLE FAKE", "general (ALT5)", "general (ALT10)" };
                case BlockKind.SynDrop:
                    // Ни один desync не поможет тому, чего не пускают до TCP:
                    // здесь честнее сказать «не zapret», чем гонять 141 стратегию.
                    return new[] { "не zapret: соединение не устанавливается — нужен VPN или прокси" };
                case BlockKind.Refused:
                    return new[] { "не zapret: порт закрыт — проверьте адрес и порт" };
                case BlockKind.TlsMitm:
                    return new[] { "не zapret: сертификат подменяют до нас — проверьте антивирус, роутер и hosts" };
                case BlockKind.NoTls13:
                    return new[] { "general (ALT9)", "general (ALT13)", "не zapret: можно отключить TLS 1.3 в браузере" };
                case BlockKind.ReadTimeout:
                case BlockKind.SendTimeout:
                    // Рукопожатие прошло — значит DPI уже пропустил нас. Виноват сервер.
                    return new[] { "не стратегия: сервер не отвечает — повторите позже или выберите другую цель" };
                case BlockKind.DnsFail:
                case BlockKind.IspPage:
                case BlockKind.LocalIp:
                    return new[] { "не zapret: включите DoH или добавьте домен в hosts" };
                default:
                    return new string[0];
            }
        }
    }

    /// <summary>
    /// Глубокая проверка одного домена: не «открылся ли», а «почему не открылся».
    ///
    /// Идея и эвристики — из dpi-detector (MIT), переписано на .NET:
    ///   * сначала DNS: если резолвится в приватный IP или в заглушку провайдера —
    ///     это не блокировка DPI, и zapret тут не поможет;
    ///   * потом сырой TCP+TLS: различаем RST / alert / мусор / тишину;
    ///   * EOF при 0 прочитанных байтах считаем RST: Windows маскирует RST под EOF,
    ///     и наивная проверка «нет данных = таймаут» врёт.
    /// </summary>
    public sealed class DeepProbe
    {
        private const int WsaConnectionReset = 10054;
        private const int WsaConnectionRefused = 10061;
        private const int WsaTimedOut = 10060;
        private const int WsaNetUnreach = 10051;
        private const int WsaHostUnreach = 10065;
        private const int WsaConnAborted = 10053;

        /// <summary>
        /// Сколько ждём первые байты после рукопожатия. Коротко намеренно: нам нужен
        /// факт «сервер отвечает или нет», а не весь ответ, иначе диагностика одного
        /// домена растягивается на минуты.
        /// </summary>
        private const int PostHandshakeTimeoutMs = 3000;

        /// <summary>
        /// Потолок для второго захода (TLS 1.2). Рукопожатие, которое не уложилось
        /// в четыре секунды, и так нерабочее, а два полных таймаута подряд превращают
        /// диагностику одного домена в ожидание на минуты.
        /// </summary>
        private const int VersionProbeTimeoutSec = 4;

        private readonly HashSet<string> _stubIps = new HashSet<string>(StringComparer.Ordinal);
        private readonly object _gate = new object();

        public BlockKind Classify(string host, int timeoutSec, out string detail)
        {
            detail = "";

            // 0) Быстрый и достоверный ответ: если curl открывает сайт — он не заблокирован.
            //    Это защита от ложных срабатываний: системный DNS и сырой TLS-хендшейк
            //    иногда врут там, где браузер открывает страницу.
            //
            //    Но «200» ещё не «открывается»: DPI рвёт тело на 16–20 КБ, curl
            //    при этом выходит с кодом 18. Такую цель нельзя называть OK —
            //    иначе глубокий разбор повторяет ту же ложь, что и проба.
            CurlVerdict verdict = CurlCheck(host, timeoutSec);

            if (verdict == CurlVerdict.Truncated)
            {
                detail = "заголовки пришли, тело оборвалось";
                return BlockKind.Truncated;
            }

            if (verdict == CurlVerdict.Ok)
            {
                detail = "открывается";
                return BlockKind.Ok;
            }

            // 1) DNS
            IPAddress[] addresses;
            BlockKind dnsKind = Resolve(host, out addresses, out detail);
            if (dnsKind != BlockKind.Ok) return dnsKind;

            // 2) TCP + TLS на каждый адрес, пока не получим внятный ответ.
            //    Ограничиваем двумя адресами: у youtube их восемь, и перебор всех
            //    превращает проверку одного домена в минуту ожидания.
            BlockKind last = BlockKind.Unknown;
            int tried = 0;
            foreach (IPAddress address in addresses)
            {
                if (address.AddressFamily != AddressFamily.InterNetwork) continue;   // IPv4: IPv6 в РФ часто «мёртвый»
                if (tried++ >= 2) break;

                // Второй прогон «а не режут ли только 1.3» делаем лишь на первом адресе:
                // у youtube их восемь, и проверка двух версий на каждом — это минуты.
                string addressDetail;
                BlockKind kind = ProbeAddress(address, host, timeoutSec, tried == 1, out addressDetail);
                if (BlockKindText.IsOk(kind)) { detail = addressDetail; return kind; }

                // Тот же вердикт на втором адресе — оставляем ПЕРВУЮ причину: она
                // подробнее (там пробовали обе версии TLS), а вторая её только затирала.
                if (last != kind) detail = addressDetail;

                // Это вердикт о ПУТИ или об имени, а не об одном адресе: RST, alert,
                // подмена, тишина после рукопожатия будут и на соседнем IP. Второй
                // заход тут ничего не уточнит, зато добавит секунды ожидания.
                //
                // SynDrop и OsError — наоборот, про конкретный адрес: у youtube их
                // восемь, и соседний может открыться, поэтому их пробуем дальше.
                if (kind == BlockKind.TlsMitm || kind == BlockKind.TlsAlert ||
                    kind == BlockKind.TlsSpoof || kind == BlockKind.TcpReset ||
                    kind == BlockKind.Refused || kind == BlockKind.NoTls13 ||
                    kind == BlockKind.TlsDrop || kind == BlockKind.ReadTimeout ||
                    kind == BlockKind.SendTimeout)
                    return kind;

                last = kind;
            }

            return last;
        }

        // ------------------------------------------------------------------- dns

        /// <summary>Что сказал curl: открылось, оборвалось на середине или не открылось вовсе.</summary>
        private enum CurlVerdict
        {
            Failed,
            Ok,
            Truncated
        }

        /// <summary>
        /// Проверка через curl: он резолвит сам, умеет -4 и не страдает от особенностей
        /// .NET-стека. Используется как «источник правды» о доступности.
        ///
        /// Код возврата обязателен: http_code 200 при оборванном теле — это не
        /// «открывается». Правило общее с пробой (<see cref="ConnectivityProbe.IsTruncated"/>),
        /// чтобы диагностика и перебор не расходились в оценке одного и того же.
        /// </summary>
        private static CurlVerdict CurlCheck(string host, int timeoutSec)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = "curl.exe",
                    Arguments = "-4 -s -o NUL --max-time " + timeoutSec +
                                " -w \"%{http_code}|%{size_download}\" https://" + host + "/",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using (Process p = Process.Start(psi))
                {
                    string stdout = p.StandardOutput.ReadToEnd();
                    p.StandardError.ReadToEnd();
                    if (!p.WaitForExit(timeoutSec * 1000 + 2000))
                    {
                        try { p.Kill(); } catch { }
                        return CurlVerdict.Failed;
                    }

                    string[] parts = stdout.Trim().Split('|');

                    int status = 0;
                    long size = 0;

                    if (parts.Length > 0) int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out status);
                    if (parts.Length > 1) long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out size);

                    int exit;
                    try { exit = p.ExitCode; } catch { exit = -1; }

                    if (ConnectivityProbe.IsTruncated(exit, status, size)) return CurlVerdict.Truncated;
                    if (ConnectivityProbe.IsSuccess(exit, status, size)) return CurlVerdict.Ok;

                    return CurlVerdict.Failed;
                }
            }
            catch
            {
                return CurlVerdict.Failed;
            }
        }

        private BlockKind Resolve(string host, out IPAddress[] addresses, out string detail)        {
            detail = "";
            addresses = new IPAddress[0];

            try
            {
                addresses = Dns.GetHostAddresses(host);
            }
            catch (SocketException ex)
            {
                detail = "DNS: " + ex.SocketErrorCode;
                return BlockKind.DnsFail;
            }
            catch (Exception ex)
            {
                detail = "DNS: " + ex.Message;
                return BlockKind.DnsFail;
            }

            if (addresses.Length == 0)
            {
                detail = "DNS вернул пусто";
                return BlockKind.DnsFail;
            }

            foreach (IPAddress address in addresses)
            {
                if (IsPrivate(address))
                {
                    detail = "резолвится в " + address + " (приватный)";
                    return BlockKind.LocalIp;
                }

                lock (_gate)
                {
                    if (_stubIps.Contains(address.ToString()))
                    {
                        detail = "резолвится в заглушку провайдера " + address;
                        return BlockKind.IspPage;
                    }
                }
            }

            return BlockKind.Ok;
        }

        private static bool IsPrivate(IPAddress address)
        {
            if (address.AddressFamily != AddressFamily.InterNetwork) return false;

            byte[] b = address.GetAddressBytes();
            if (b[0] == 10) return true;                                  // 10/8
            if (b[0] == 127) return true;                                 // loopback
            if (b[0] == 192 && b[1] == 168) return true;                  // 192.168/16
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;     // 172.16/12
            if (b[0] == 169 && b[1] == 254) return true;                  // link-local
            if (b[0] == 198 && (b[1] == 18 || b[1] == 19)) return true;   // fake-ip (Clash)
            if (b[0] == 0) return true;
            return false;
        }

        /// <summary>
        /// Собирает IP-заглушки провайдера: резолвим заведомо заблокированные домены
        /// и ищем адреса, которые повторяются у разных доменов.
        /// </summary>
        public void LearnStubIps(IEnumerable<string> blockedHosts)
        {
            Dictionary<string, int> seen = new Dictionary<string, int>(StringComparer.Ordinal);

            foreach (string host in blockedHosts)
            {
                try
                {
                    foreach (IPAddress address in Dns.GetHostAddresses(host))
                    {
                        if (address.AddressFamily != AddressFamily.InterNetwork) continue;
                        string key = address.ToString();
                        int count;
                        seen.TryGetValue(key, out count);
                        seen[key] = count + 1;
                    }
                }
                catch { }
            }

            // адрес, который отдали минимум двум разным заблокированным доменам — почти наверняка заглушка
            lock (_gate)
            {
                _stubIps.Clear();
                foreach (KeyValuePair<string, int> kv in seen)
                {
                    if (kv.Value >= 2)
                    {
                        _stubIps.Add(kv.Key);
                        Log.Debug("DIAG", "IP-заглушка провайдера: " + kv.Key + " (у " + kv.Value + " доменов)");
                    }
                }
            }
        }

        public int StubIpCount
        {
            get { lock (_gate) return _stubIps.Count; }
        }

        // -------------------------------------------------------------- tcp/tls

        /// <summary>
        /// Стадия, на которой оборвалась проверка. Нужна, чтобы «нет ответа» перестало
        /// быть одним словом: таймаут на SYN, на рукопожатии и на чтении — три разных
        /// диагноза с разным лечением.
        /// </summary>
        public enum ProbeStage
        {
            Tcp,        // установка соединения
            Tls,        // рукопожатие
            Write,      // отправка запроса после рукопожатия
            Read        // чтение ответа после рукопожатия
        }

        /// <summary>
        /// Чистая классификация отказа: без сети, без сокетов — только стадия,
        /// исключение и факт проверки сертификата. Сделана public именно для selftest:
        /// проверять диагноз на живой сети бессмысленно, сегодня провайдер может
        /// не блокировать, и тест «пройдёт», ничего не проверив (как с DnsCheck.Judge).
        /// </summary>
        public static BlockKind Classify(ProbeStage stage, Exception ex, bool certOk)
        {
            // Подмена сертификата видна только там, где рукопожатие вообще дошло до
            // сертификата. Если TCP не встал, колбэк не вызывался и certOk остался true.
            if (!certOk && stage != ProbeStage.Tcp)
                return BlockKind.TlsMitm;

            if (ex == null) return BlockKind.Ok;

            SocketException socket = FindSocketError(ex);
            if (socket != null)
            {
                switch (socket.SocketErrorCode)
                {
                    case SocketError.ConnectionRefused:
                        // Порт закрыт. Это НЕ «firewall прислал RST»: лечится не стратегией,
                        // а проверкой адреса и порта, поэтому диагноз отдельный.
                        return BlockKind.Refused;
                    case SocketError.ConnectionReset:
                    case SocketError.ConnectionAborted:
                        return BlockKind.TcpReset;
                    case SocketError.TimedOut:
                        return TimeoutAt(stage);
                    case SocketError.HostUnreachable:
                    case SocketError.NetworkUnreachable:
                    case SocketError.HostDown:
                    case SocketError.NetworkDown:
                    case SocketError.HostNotFound:
                    case SocketError.NoData:
                        return BlockKind.OsError;
                }
            }

            if (IsTimeout(ex)) return TimeoutAt(stage);

            if (ex is System.Security.Authentication.AuthenticationException)
            {
                string ignored;
                return ClassifyAuthError(ex, out ignored);
            }

            // Обрыв без данных при рукопожатии Windows маскирует под EOF — это RST.
            if (stage == ProbeStage.Tls && ex is IOException)
                return BlockKind.TcpReset;

            return BlockKind.OsError;
        }

        private static BlockKind TimeoutAt(ProbeStage stage)
        {
            switch (stage)
            {
                case ProbeStage.Tcp: return BlockKind.SynDrop;      // блок по адресу
                case ProbeStage.Tls: return BlockKind.TlsDrop;      // блок по имени в SNI
                case ProbeStage.Write: return BlockKind.SendTimeout;
                case ProbeStage.Read: return BlockKind.ReadTimeout;
                default: return BlockKind.Timeout;
            }
        }

        /// <summary>
        /// Один адрес: TCP, затем TLS 1.3, при необходимости TLS 1.2.
        ///
        /// Версии разделены намеренно: «сайт не открывается» и «режут только TLS 1.3»
        /// снаружи выглядят одинаково, а лечение разное (второе лечится отключением
        /// 1.3 в браузере, а не стратегией).
        /// </summary>
        private BlockKind ProbeAddress(IPAddress address, string host, int timeoutSec, bool probeTls12, out string detail)
        {
            detail = "";

            TcpClient client;
            BlockKind tcp = OpenTcp(address, timeoutSec, out client, out detail);
            if (tcp != BlockKind.Ok)
                return tcp;   // TCP не поднялся: дальше говорить не о чем

            using (client)
            {
                // Если эта Windows сама не умеет TLS 1.3, начинать с него бессмысленно:
                // провал был бы свойством системы, а не блокировкой провайдера.
                SslProtocols primary = LocalTls13Supported() ? SslProtocols.Tls13 : SslProtocols.Tls12;

                BlockKind first = HandshakeAndCheck(client, host, primary, timeoutSec, out detail);
                if (BlockKindText.IsOk(first)) return first;

                // Подмену сертификата второй протокол не исправит: подменяют всё подряд.
                if (first == BlockKind.TlsMitm) return first;

                if (primary != SslProtocols.Tls13) return first;   // вторую версию пробовать нечем

                // Повторяем только там, где версия протокола действительно может быть
                // причиной. RST и мусор вместо TLS от версии не зависят.
                if (!probeTls12 ||
                    (first != BlockKind.TlsDrop && first != BlockKind.TlsAlert && first != BlockKind.Timeout))
                    return first;

                string detail13 = detail;

                // Отдельное соединение: после неудачного рукопожатия поток непригоден.
                TcpClient client12;
                string tcpDetail12;
                BlockKind tcp12 = OpenTcp(address, timeoutSec, out client12, out tcpDetail12);
                if (tcp12 != BlockKind.Ok) return first;

                using (client12)
                {
                    string detail12;
                    // Второй заход ограничен: если рукопожатие не уложилось в 5 с, оно
                    // всё равно нерабочее, а ждать его дважды по 8 с — это минуты на
                    // экране «Глубокая проверка».
                    int timeout12 = Math.Min(timeoutSec, VersionProbeTimeoutSec);
                    BlockKind second = HandshakeAndCheck(client12, host, SslProtocols.Tls12, timeout12, out detail12);

                    BlockKind decided = DecideVersion(first, second);
                    if (decided == BlockKind.NoTls13)
                        detail = "TLS 1.3 не проходит (" + detail13 + "), TLS 1.2 проходит (" + detail12 + ")";
                    else if (decided == BlockKind.Ok)
                        detail = "TLS 1.3 отказал (" + detail13 + "), TLS 1.2 работает — сайт открывается";
                    else if (decided == BlockKind.TlsMitm)
                        detail = detail12;
                    else
                        // Без префикса «TLS 1.2:» второй раз: иначе получается
                        // «TLS 1.2 тоже: TLS 1.2: таймаут» — читается как опечатка.
                        detail = detail13 + "; повтор с TLS 1.2: " + StripProto(detail12);

                    return decided;
                }
            }
        }

        /// <summary>TCP-соединение отдельным шагом: таймаут здесь — блок по IP, а не по SNI.</summary>
        private static BlockKind OpenTcp(IPAddress address, int timeoutSec, out TcpClient client, out string detail)
        {
            detail = "";
            client = null;

            TcpClient candidate = new TcpClient();
            try
            {
                IAsyncResult connect = candidate.BeginConnect(address, 443, null, null);
                if (!connect.AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(timeoutSec)))
                {
                    detail = "TCP connect: таймаут";
                    candidate.Close();
                    return BlockKind.SynDrop;
                }

                candidate.EndConnect(connect);
                client = candidate;
                return BlockKind.Ok;
            }
            catch (Exception ex)
            {
                SocketException socket = FindSocketError(ex);
                detail = "TCP: " + (socket != null ? socket.SocketErrorCode.ToString() : FirstLine(ex.Message));
                try { candidate.Close(); } catch { }
                return Classify(ProbeStage.Tcp, ex, true);
            }
        }

        /// <summary>
        /// Рукопожатие выбранной версией TLS плюс проверка сертификата.
        ///
        /// Колбэк НЕ глотает проверку: он запоминает результат и пропускает соединение
        /// дальше. Раньше здесь стоял `delegate { return true; }`, то есть подменённый
        /// сертификат проходил как успех — та же грабля, что чинили в Telegram-прокси
        /// (GatewayCheck), только в диагностике.
        /// </summary>
        private static BlockKind HandshakeAndCheck(TcpClient client, string host, SslProtocols protocols,
                                                   int timeoutSec, out string detail)
        {
            detail = "";

            bool certOk = true;
            List<SslPolicyErrors> certErrors = new List<SslPolicyErrors>();

            RemoteCertificateValidationCallback check = (sender, cert, chain, errors) =>
            {
                if (errors != SslPolicyErrors.None)
                {
                    certOk = false;
                    certErrors.Add(errors);
                }
                return true;   // соединение продолжаем, но факт подмены записали
            };

            SslClientAuthenticationOptions options = new SslClientAuthenticationOptions
            {
                TargetHost = host,
                EnabledSslProtocols = protocols,
                // Без проверки отзыва: CRL ходит в сеть, а сеть здесь и проверяется.
                // Недоступный CRL дал бы «ошибку цепочки» на исправном сертификате.
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                RemoteCertificateValidationCallback = check
            };

            client.ReceiveTimeout = timeoutSec * 1000;
            client.SendTimeout = timeoutSec * 1000;

            // Настоящий TLS-handshake, а не самодельный ClientHello: сервер отвергает
            // синтетический hello (alert 50 = decode_error), и рабочий сайт выглядит
            // заблокированным.
            using (SslStream ssl = new SslStream(client.GetStream(), false, check))
            {
                try
                {
                    ssl.AuthenticateAsClient(options);
                }
                catch (Exception ex)
                {
                    BlockKind kind = Classify(ProbeStage.Tls, ex, certOk);
                    detail = ProtoName(protocols) + ": " + StageReason(kind) + " (" + Reason(ex) + ")";
                    return kind;
                }

                if (!certOk)
                {
                    detail = ProtoName(protocols) + ": подмена сертификата — " + CertErrorsText(certErrors);
                    return BlockKind.TlsMitm;
                }

                return PostHandshakeProbe(ssl, host, out detail);
            }
        }

        /// <summary>
        /// Рукопожатие прошло — но это ещё не «страница открылась». Пишем HEAD и ждём
        /// первые байты: только так видно, что чтение висит (сервер не отвечает) или
        /// зависла запись. Таймаут короткий: нужен факт «данные идут или нет».
        ///
        /// Любая ошибка чтения, кроме таймаута, остаётся OK: рукопожатие состоялось,
        /// значит блокировки нет, а сервер вправе не отвечать на HEAD и закрыться.
        /// </summary>
        private static BlockKind PostHandshakeProbe(SslStream ssl, string host, out string detail)
        {
            detail = "рукопожатие прошло (" + ssl.SslProtocol + ")";

            byte[] request = Encoding.ASCII.GetBytes(
                "HEAD / HTTP/1.1\r\nHost: " + host + "\r\nUser-Agent: AutoZapret\r\nConnection: close\r\n\r\n");

            try
            {
                // Только при поддержке таймаутов: на потоке без них присваивание бросает,
                // и общий catch превратил бы это в «соединение закрыто» без причины.
                if (ssl.CanTimeout) { ssl.WriteTimeout = PostHandshakeTimeoutMs; ssl.ReadTimeout = PostHandshakeTimeoutMs; }
            }
            catch { }

            try
            {
                ssl.Write(request, 0, request.Length);
            }
            catch (Exception ex)
            {
                BlockKind kind = Classify(ProbeStage.Write, ex, true);
                if (kind == BlockKind.SendTimeout)
                {
                    detail = "запись висит после рукопожатия (" + ssl.SslProtocol + ")";
                    return kind;
                }
                return BlockKind.Ok;
            }

            try
            {
                byte[] buffer = new byte[1];
                int read = ssl.Read(buffer, 0, buffer.Length);
                if (read > 0) detail = "рукопожатие прошло и сервер ответил (" + ssl.SslProtocol + ")";
                return BlockKind.Ok;
            }
            catch (Exception ex)
            {
                BlockKind kind = Classify(ProbeStage.Read, ex, true);
                if (kind == BlockKind.ReadTimeout)
                {
                    detail = "сервер молчит после рукопожатия (" + ssl.SslProtocol + ")";
                    return kind;
                }
                return BlockKind.Ok;
            }
        }

        private static string ProtoName(SslProtocols protocols)
        {
            if (protocols == SslProtocols.Tls13) return "TLS 1.3";
            if (protocols == SslProtocols.Tls12) return "TLS 1.2";
            return "TLS";
        }

        /// <summary>Убирает ведущее «TLS 1.2: » из причины, когда версия уже названа рядом.</summary>
        private static string StripProto(string text)
        {
            const string prefix = "TLS 1.2: ";
            if (text != null && text.StartsWith(prefix, StringComparison.Ordinal))
                return text.Substring(prefix.Length);
            return text ?? "";
        }

        /// <summary>
        /// Причина отказа одной строкой. Именно причина, а не повтор вердикта: экран
        /// уже пишет «TLS DROP», и второй раз то же самое в скобках — шум.
        /// </summary>
        private static string StageReason(BlockKind kind)
        {
            switch (kind)
            {
                case BlockKind.TlsDrop: return "таймаут рукопожатия";
                case BlockKind.TlsAlert: return "TLS-алерт";
                case BlockKind.TlsSpoof: return "мусор вместо TLS";
                case BlockKind.TcpReset: return "RST";
                case BlockKind.TlsMitm: return "подмена сертификата";
                case BlockKind.SendTimeout: return "таймаут записи";
                case BlockKind.ReadTimeout: return "таймаут чтения";
                case BlockKind.Refused: return "отказ в соединении";
                case BlockKind.OsError: return "ошибка сети";
                default: return BlockKindText.Short(kind);
            }
        }

        /// <summary>
        /// Умеет ли ЭТА Windows TLS 1.3 (SChannel). Без такой проверки «1.3 не прошёл,
        /// а 1.2 прошёл» на старой десятке означало бы «режут 1.3» там, где его не
        /// умеет сама система, — выдуманный диагноз на ровном месте.
        /// </summary>
        private static bool LocalTls13Supported()
        {
            Version v = Environment.OSVersion.Version;
            if (v.Major > 10) return true;                   // Windows 11 и новее
            if (v.Major == 10) return v.Build >= 20180;      // 20180 — первая сборка с TLS 1.3 в SChannel
            return false;
        }

        /// <summary>
        /// Итог двух прогонов по версиям протокола. Вынесено в чистую функцию, чтобы
        /// «режут 1.3» проверялось без сети: снаружи это выглядит как «сайт не открылся»,
        /// и ошибку здесь не поймать иначе.
        /// </summary>
        public static BlockKind DecideVersion(BlockKind tls13, BlockKind tls12)
        {
            if (tls12 == BlockKind.TlsMitm) return BlockKind.TlsMitm;

            if (BlockKindText.IsOk(tls12))
            {
                // Явный alert на 1.3 — обычно сервер, который 1.3 не умеет, а не DPI:
                // сайт открывается по 1.2, и называть его заблокированным было бы ложью.
                if (tls13 == BlockKind.TlsAlert) return BlockKind.Ok;
                return BlockKind.NoTls13;
            }

            // 1.2 тоже не прошёл: вердикт по первой попытке (её причина информативнее).
            return tls13;
        }

        private static string CertErrorsText(List<SslPolicyErrors> errors)
        {
            List<string> parts = new List<string>();
            foreach (SslPolicyErrors e in errors)
            {
                string text;
                if ((e & SslPolicyErrors.RemoteCertificateNameMismatch) != 0) text = "имя в сертификате не совпало";
                else if ((e & SslPolicyErrors.RemoteCertificateChainErrors) != 0) text = "цепочка не сходится к доверенному корню";
                else if ((e & SslPolicyErrors.RemoteCertificateNotAvailable) != 0) text = "сертификат не предъявлен";
                else text = e.ToString();

                if (!parts.Contains(text)) parts.Add(text);
            }

            return parts.Count == 0 ? "ошибка проверки" : string.Join("; ", parts.ToArray());
        }

        /// <summary>Короткая причина из стека исключений — для журнала и экрана.</summary>
        private static string Reason(Exception ex)
        {
            SocketException socket = FindSocketError(ex);
            if (socket != null) return socket.SocketErrorCode.ToString();
            return FirstLine(ex.Message);
        }

        private static SocketException FindSocketError(Exception ex)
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

        /// <summary>
        /// Таймаут опознаётся по типу и по тексту: SocketException.TimedOut приходит не
        /// всегда, а SslStream на молчащем сервере бросает IOException с текстом
        /// «Время ожидания операции истекло» / «The operation has timed out».
        /// </summary>
        private static bool IsTimeout(Exception ex)
        {
            if (ex is TimeoutException) return true;

            string text = CollectText(ex);
            return text.Contains("timed out") || text.Contains("таймаут") ||
                   text.Contains("истекло") || text.Contains("timeout");
        }

        /// <summary>
        /// Разбор ошибки TLS-рукопожатия по тексту. Эвристики из dpi-detector
        /// (utils/error_classifier.py), адаптированы под формулировки .NET.
        /// </summary>
        private static BlockKind ClassifyAuthError(Exception ex, out string detail)
        {
            string text = CollectText(ex);
            detail = "";

            // Windows: "Не удалось установить соединение: удаленный хост принудительно разорвал..."
            if (text.Contains("принудительно разорвал") || text.Contains("forcibly closed") ||
                text.Contains("connection was closed") || text.Contains("reset by peer") ||
                text.Contains("сброс"))
            {
                detail = "RST при рукопожатии";
                return BlockKind.TcpReset;
            }

            if (text.Contains("wrong version number") || text.Contains("неверный номер версии") ||
                text.Contains("record overflow") || text.Contains("decode_error") ||
                text.Contains("decode error") || text.Contains("не удается декодировать"))
            {
                detail = "подмена ответа (не-TLS данные)";
                return BlockKind.TlsSpoof;
            }

            if (text.Contains("unrecognized_name") || text.Contains("unrecognized name"))
            {
                detail = "SNI-блок (unrecognized_name)";
                return BlockKind.TlsAlert;
            }

            if (text.Contains("handshake_failure") || text.Contains("handshake failure"))
            {
                detail = "DPI-алерт (handshake_failure)";
                return BlockKind.TlsAlert;
            }

            if (text.Contains("protocol_version") || text.Contains("protocol version"))
            {
                detail = "блок версии протокола";
                return BlockKind.TlsAlert;
            }

            if (text.Contains("eof") || text.Contains("преждевременный") ||
                text.Contains("premature") || text.Contains("неожиданно закрыт"))
            {
                detail = "обрыв на рукопожатии";
                return BlockKind.TcpReset;
            }

            if (text.Contains("timed out") || text.Contains("таймаут") || text.Contains("истекло"))
            {
                detail = "таймаут рукопожатия";
                return BlockKind.Timeout;
            }

            // Сюда сертификат попадает только если колбэк ничего не записал, а текст
            // всё равно про сертификат. Это подмена, а не «сайт недоступен»: раньше
            // такой ответ уходил в TlsAlert, и человек шёл менять стратегию.
            if (text.Contains("certificate") || text.Contains("сертификат"))
            {
                detail = "проблема с сертификатом (подмена)";
                return BlockKind.TlsMitm;
            }

            detail = FirstLine(ex.Message);
            return BlockKind.TlsAlert;
        }

        private static string CollectText(Exception ex)
        {
            StringBuilder sb = new StringBuilder();
            Exception current = ex;
            for (int i = 0; i < 8 && current != null; i++)
            {
                sb.Append(current.Message.ToLowerInvariant()).Append(" | ");
                current = current.InnerException;
            }
            return sb.ToString();
        }

        private static string FirstLine(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            int nl = text.IndexOfAny(new[] { '\r', '\n' });
            string line = nl < 0 ? text : text.Substring(0, nl);
            return line.Length > 90 ? line.Substring(0, 87) + "…" : line;
        }

    }
}
