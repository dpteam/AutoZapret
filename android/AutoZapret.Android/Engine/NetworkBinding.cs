using System;
using System.Collections.Generic;
using Android.Content;
using Android.Net;

namespace AutoZapret.Android.Engine
{
    /// <summary>
    /// Выбор сети для исходящих соединений.
    ///
    /// Проблема, которую это решает (проверена на живом телефоне). Когда
    /// включены одновременно Wi-Fi и мобильная сеть, Android держит обе
    /// активными и сам решает, через какую отправить пакет. Решение не всегда
    /// то, что нужно: у оператора адрес может быть заблокирован по IP, а через
    /// домашний Wi-Fi тот же адрес открывается.
    ///
    /// Симптом ровно такой: DoH отвечает (1.1.1.1 доступен везде), а connect
    /// к адресу YouTube висит до таймаута. Снаружи это выглядит как «обход не
    /// работает», хотя дело в маршруте.
    ///
    /// Почему привязка процесса, а не сокета к локальному IP. Пробовали второе:
    /// сокет с source-адресом одной сети уходит в таблицу маршрутов другой и
    /// отбрасывается — с привязкой к Wi-Fi не открывался даже 1.1.1.1:443.
    /// `BindProcessToNetwork` — штатный механизм Android, он переключает
    /// маршрутизацию для всех сокетов процесса.
    /// </summary>
    public static class NetworkBinding
    {
        /// <summary>
        /// Какую сеть использовать для исходящих соединений.
        ///
        /// Зачем выбор руками. Автоматика берёт сеть по умолчанию, а она не
        /// всегда рабочая: домашний Wi-Fi без интернета или с captive portal,
        /// мобильная с блокировкой по IP. Человек должен иметь возможность
        /// переключить, не выключая Wi-Fi в системе.
        /// </summary>
        public const string ModeAuto = "auto";
        public const string ModeWifi = "wifi";
        public const string ModeMobile = "mobile";

        public static string ModeName(string mode)
        {
            if (mode == ModeWifi) return "только Wi-Fi";
            if (mode == ModeMobile) return "только мобильная";

            return "автоматически";
        }

        /// <summary>
        /// IPv4-адрес сети нужного типа. Пусто — сети нет или режим auto.
        ///
        /// Нужен движку: его дочерний процесс не наследует
        /// BindProcessToNetwork, поэтому при двух сетях он выберет маршрут сам.
        /// Флаг `-I` в byedpi привязывает исходящие соединения к этому адресу.
        /// </summary>
        public static string AddressOf(Context context, string mode)
        {
            if (string.IsNullOrEmpty(mode) || mode == ModeAuto) return "";

            try
            {
                ConnectivityManager manager =
                    context.GetSystemService(Context.ConnectivityService) as ConnectivityManager;

                if (manager == null) return "";

                foreach (Network network in manager.GetAllNetworks())
                {
                    NetworkCapabilities caps = manager.GetNetworkCapabilities(network);

                    if (caps == null) continue;
                    if (!caps.HasCapability(NetCapability.Internet)) continue;

                    bool match = (mode == ModeWifi && caps.HasTransport(TransportType.Wifi)) ||
                                 (mode == ModeMobile && caps.HasTransport(TransportType.Cellular));

                    if (!match) continue;

                    LinkProperties props = manager.GetLinkProperties(network);

                    if (props == null) continue;

                    string iface = props.InterfaceName ?? "";

                    if (iface.StartsWith("tun", StringComparison.OrdinalIgnoreCase)) continue;

                    foreach (LinkAddress link in props.LinkAddresses)
                    {
                        Java.Net.InetAddress address = link == null ? null : link.Address;

                        if (address == null) continue;

                        byte[] raw = address.GetAddress();

                        if (raw != null && raw.Length == 4) return address.HostAddress;
                    }
                }
            }
            catch
            {
            }

            return "";
        }

        /// <summary>
        /// Привязать ПРОЦЕСС к выбранной сети. Возвращает описание результата.
        ///
        /// mode: auto — снять привязку (пусть решает система), wifi/mobile —
        /// привязать к сети этого типа. Если запрошенной сети нет, привязка
        /// снимается: иначе приложение осталось бы вообще без связи.
        /// </summary>
        public static string BindProcess(Context context, string mode)
        {
            try
            {
                ConnectivityManager manager =
                    context.GetSystemService(Context.ConnectivityService) as ConnectivityManager;

                if (manager == null) return "нет доступа к сведениям о сети";

                if (string.IsNullOrEmpty(mode) || mode == ModeAuto)
                {
                    manager.BindProcessToNetwork(null);
                    return "автоматически (решает система)";
                }

                Network wanted = FindNetwork(manager, mode);

                if (wanted == null)
                {
                    manager.BindProcessToNetwork(null);
                    return "сети «" + ModeName(mode) + "» нет — оставил автоматически";
                }

                manager.BindProcessToNetwork(wanted);

                LinkProperties props = manager.GetLinkProperties(wanted);

                string iface = props == null ? "?" : (props.InterfaceName ?? "?");

                return ModeName(mode) + " (" + iface + ")";
            }
            catch (Exception ex)
            {
                return "ошибка привязки: " + ex.GetType().Name;
            }
        }

        /// <summary>Снять привязку (при остановке прокси).</summary>
        public static void Unbind(Context context)
        {
            try
            {
                ConnectivityManager manager =
                    context.GetSystemService(Context.ConnectivityService) as ConnectivityManager;

                if (manager != null) manager.BindProcessToNetwork(null);
            }
            catch
            {
            }
        }

        // ------------------------------------------- подложные сети VPN

        // GetAllNetworks помечен устаревшим в API 31: приложениям не положено
        // видеть ВСЕ сети сразу. Замена (обратный вызов и свой список) не даёт
        // набора в момент Establish — а он нужен Builder, иначе первую секунду
        // VPN объявляет «подложной сети нет», и метрованность считается по
        // пустому набору. Поэтому здесь тот же вызов, что и в AddressOf и
        // Describe выше; предупреждение подавляем осознанно, чтобы сборка не
        // росла в предупреждениях на ровном месте.
#pragma warning disable CA1422

        /// <summary>
        /// Физические сети с интернетом — то, что может быть подложкой VPN.
        ///
        /// Порядок не случайный: документация `VpnService.setUnderlyingNetworks`
        /// требует «в порядке убывания предпочтения», и Wi-Fi в нём первый —
        /// телефон сам предпочитает Wi-Fi мобильной, а мы объявляем системе то
        /// же самое. При двух живых сетях порядок решает, от какой из них
        /// наследуется метрованность и к какой относится учёт трафика.
        ///
        /// VPN исключается по транспорту, а не по имени интерфейса (`tun`):
        /// это наш же туннель. Если объявить подложкой его, исключённый из VPN
        /// трафик уйдёт в него по кругу — ровно эта ошибка уже была при выборе
        /// `ActiveNetwork` (см. комментарий в `ZapretVpnService.StartTunnel`).
        /// </summary>
        public static List<Network> PhysicalNetworks(Context context)
        {
            List<Network> result = new List<Network>();

            try
            {
                ConnectivityManager manager =
                    context.GetSystemService(Context.ConnectivityService) as ConnectivityManager;

                if (manager == null) return result;

                List<Network> wifi = new List<Network>();
                List<Network> cellular = new List<Network>();
                List<Network> ethernet = new List<Network>();
                List<Network> other = new List<Network>();

                foreach (Network network in manager.GetAllNetworks())
                {
                    NetworkCapabilities caps = manager.GetNetworkCapabilities(network);

                    if (caps == null) continue;
                    if (!caps.HasCapability(NetCapability.Internet)) continue;
                    if (caps.HasTransport(TransportType.Vpn)) continue;

                    if (caps.HasTransport(TransportType.Wifi)) wifi.Add(network);
                    else if (caps.HasTransport(TransportType.Cellular)) cellular.Add(network);
                    else if (caps.HasTransport(TransportType.Ethernet)) ethernet.Add(network);
                    else other.Add(network);
                }

                result.AddRange(wifi);
                result.AddRange(cellular);
                result.AddRange(ethernet);
                result.AddRange(other);
            }
            catch
            {
            }

            return result;
        }

        /// <summary>
        /// Надо ли сообщать системе новый набор подложных сетей.
        ///
        /// Здесь только приведение `Network` к идентификатору; само решение —
        /// чистая функция `UnderlyingNetworks.ShouldUpdate`, и её проверяет
        /// `--selftest` на десктопе (файл подключён ссылкой в
        /// `AutoZapret.csproj`). Дублировать правило в двух местах нельзя:
        /// поправят в одном — проверка останется зелёной на другом.
        /// </summary>
        public static bool ShouldUpdateUnderlying(Network[] current, Network[] next)
        {
            return UnderlyingNetworks.ShouldUpdate(Ids(current), Ids(next));
        }

        /// <summary>
        /// Идентификаторы сетей для сравнения. `Network.ToString()` в Android —
        /// это netId сети, то есть ровно её идентификатор в системе.
        /// </summary>
        public static string[] Ids(Network[] networks)
        {
            if (networks == null) return new string[0];

            List<string> ids = new List<string>();

            foreach (Network network in networks)
            {
                if (network == null) continue;

                ids.Add(network.ToString());
            }

            return ids.ToArray();
        }

        /// <summary>
        /// Набор сетей словами — для журнала: «Wi-Fi (wlan0), мобильная
        /// (rmnet_data0)». Без этого строка «подложная сеть изменилась» не
        /// говорит, что именно поменялось, а разбираться придётся по логу с
        /// телефона, где netId ничего не значит.
        /// </summary>
        public static string DescribeNetworks(Context context, Network[] networks)
        {
            if (networks == null || networks.Length == 0) return "нет";

            List<string> parts = new List<string>();

            try
            {
                ConnectivityManager manager =
                    context.GetSystemService(Context.ConnectivityService) as ConnectivityManager;

                foreach (Network network in networks)
                {
                    if (network == null) continue;

                    string kind = "другая";

                    NetworkCapabilities caps = manager == null
                        ? null
                        : manager.GetNetworkCapabilities(network);

                    if (caps != null)
                    {
                        if (caps.HasTransport(TransportType.Wifi)) kind = "Wi-Fi";
                        else if (caps.HasTransport(TransportType.Cellular)) kind = "мобильная";
                        else if (caps.HasTransport(TransportType.Ethernet)) kind = "Ethernet";
                        else if (caps.HasTransport(TransportType.Vpn)) kind = "VPN";
                    }

                    LinkProperties props = manager == null
                        ? null
                        : manager.GetLinkProperties(network);

                    parts.Add(kind + " (" + (props == null ? "?" : (props.InterfaceName ?? "?")) + ")");
                }
            }
            catch
            {
            }

            if (parts.Count == 0) return "нет";

            return string.Join(", ", parts.ToArray());
        }

#pragma warning restore CA1422

        private static Network FindNetwork(ConnectivityManager manager, string mode)
        {
            foreach (Network network in manager.GetAllNetworks())
            {
                NetworkCapabilities caps = manager.GetNetworkCapabilities(network);

                if (caps == null) continue;
                if (!caps.HasCapability(NetCapability.Internet)) continue;

                // VPN-сеть пропускаем: привязка к ней даст петлю.
                LinkProperties props = manager.GetLinkProperties(network);
                string iface = props == null ? "" : (props.InterfaceName ?? "");

                if (iface.StartsWith("tun", StringComparison.OrdinalIgnoreCase)) continue;

                if (mode == ModeWifi && caps.HasTransport(TransportType.Wifi)) return network;
                if (mode == ModeMobile && caps.HasTransport(TransportType.Cellular)) return network;
            }

            return null;
        }

        /// <summary>
        /// Какие сети реально могут выйти в интернет — для строки в журнале.
        /// Без этого поведение при двух сетях выглядит случайным.
        /// </summary>
        public static List<string> Describe(Context context)
        {
            List<string> result = new List<string>();

            try
            {
                ConnectivityManager manager =
                    context.GetSystemService(Context.ConnectivityService) as ConnectivityManager;

                if (manager == null) return result;

                foreach (Network network in manager.GetAllNetworks())
                {
                    NetworkCapabilities caps = manager.GetNetworkCapabilities(network);

                    if (caps == null || !caps.HasCapability(NetCapability.Internet)) continue;

                    LinkProperties props = manager.GetLinkProperties(network);

                    if (props == null) continue;

                    string kind = "другая";

                    if (caps.HasTransport(TransportType.Wifi)) kind = "Wi-Fi";
                    else if (caps.HasTransport(TransportType.Cellular)) kind = "мобильная";
                    else if (caps.HasTransport(TransportType.Ethernet)) kind = "Ethernet";

                    result.Add(kind + " (" + (props.InterfaceName ?? "?") + ")");
                }
            }
            catch
            {
            }

            return result;
        }
    }
}
