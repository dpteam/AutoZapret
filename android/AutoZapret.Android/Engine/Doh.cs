using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;

namespace AutoZapret.Android.Engine
{
    /// <summary>Запросы A через DNS-over-HTTPS без зависимости от системного DNS.</summary>
    public static class Doh
    {
        public static bool IsPoisoned(IPAddress ip)
        {
            if (ip == null || ip.AddressFamily != AddressFamily.InterNetwork) return false;
            byte[] b = ip.GetAddressBytes();
            return b[0] == 198 && (b[1] == 18 || b[1] == 19);
        }

        public static bool HasPoison(IEnumerable<IPAddress> addresses) => addresses?.Any(IsPoisoned) == true;

        public static string LastServer = "";
        private const int MaxEntries = 256;
        private const int MaxTtlSeconds = 300;
        private static readonly object Gate = new object();
        private static readonly Dictionary<string, (IPAddress[] Addresses, long Expires)> Cache =
            new(StringComparer.OrdinalIgnoreCase);
        private static int _generation;

        private static readonly string[] Servers =
        {
            "https://cloudflare-dns.com/dns-query",
            "https://dns.google/resolve"
        };
        private static readonly HttpClient Client = CreateClient();

        private static HttpClient CreateClient()
        {
            var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                UseCookies = false,
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(1),
                ConnectCallback = async (context, token) =>
                {
                    // Меняем только адрес TCP. Host, SNI и проверка сертификата идут по имени из URL.
                    IPAddress ip = context.DnsEndPoint.Host switch
                    {
                        "cloudflare-dns.com" => IPAddress.Parse("1.1.1.1"),
                        "dns.google" => IPAddress.Parse("8.8.8.8"),
                        _ => throw new HttpRequestException("Неизвестный сервер DoH")
                    };
                    var tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
                    try
                    {
                        Socks5Proxy.ProtectSocket(tcp);
                        await tcp.ConnectAsync(ip, context.DnsEndPoint.Port, token).ConfigureAwait(false);
                        return tcp.GetStream(); // NetworkStream владеет сокетом.
                    }
                    catch
                    {
                        tcp.Dispose();
                        throw;
                    }
                }
            };
            var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(4),
                MaxResponseContentBufferSize = 64 * 1024
            };
            client.DefaultRequestHeaders.Accept.ParseAdd("application/dns-json");
            return client;
        }

        public static List<IPAddress> Resolve(string host)
        {
            if (string.IsNullOrWhiteSpace(host)) return new();
            if (IPAddress.TryParse(host, out var direct)) return new() { direct };
            host = host.TrimEnd('.');
            if (host.Length is 0 or > 253) return new();

            int generation;
            lock (Gate)
            {
                generation = _generation;
                if (Cache.TryGetValue(host, out var entry))
                {
                    if (entry.Expires > Environment.TickCount64) return new(entry.Addresses);
                    Cache.Remove(host);
                }
            }

            foreach (string server in Servers)
            {
                try
                {
                    using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                    var result = Query(server, host, budget.Token, out long expires);
                    if (result.Count == 0) continue;
                    LastServer = server;
                    lock (Gate)
                    {
                        // Clear мог произойти при смене сети, пока запрос был в пути.
                        if (generation == _generation && expires > Environment.TickCount64)
                        {
                            if (Cache.Count >= MaxEntries && !Cache.ContainsKey(host))
                                Cache.Remove(Cache.MinBy(pair => pair.Value.Expires).Key);
                            Cache[host] = (result.ToArray(), expires);
                        }
                    }
                    return result;
                }
                catch (Exception e) when (e is HttpRequestException or OperationCanceledException
                    or JsonException or System.IO.IOException or InvalidOperationException)
                {
                    // Ошибка транспорта, HTTP или формата: пробуем второй сервер.
                }
            }
            return new();
        }

        public static int CachedCount
        {
            get
            {
                lock (Gate)
                {
                    long now = Environment.TickCount64;
                    return Cache.Values.Count(entry => entry.Expires > now);
                }
            }
        }

        public static void Clear()
        {
            lock (Gate)
            {
                _generation++;
                Cache.Clear();
            }
        }

        private static List<IPAddress> Query(string server, string host, CancellationToken token, out long expires)
        {
            expires = Environment.TickCount64 + MaxTtlSeconds * 1000L;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { host };
            var result = new List<IPAddress>();
            while (seen.Count <= 9)
            {
                // GetByteArrayAsync проверяет HTTP-статус и читает тело целиком, включая chunked.
                string url = server + "?name=" + Uri.EscapeDataString(host) + "&type=A";
                byte[] body = Client.GetByteArrayAsync(url, token).GetAwaiter().GetResult();
                long received = Environment.TickCount64;
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (!root.TryGetProperty("Status", out var status) || !status.TryGetInt32(out int code) || code != 0 ||
                    !root.TryGetProperty("Answer", out var answers) || answers.ValueKind != JsonValueKind.Array)
                    return new();

                // Записи могут идти в любом порядке. Если есть только CNAME, запрашиваем его цель.
                int before = seen.Count;
                while (seen.Count <= 9)
                {
                    string alias = null;
                    foreach (var rr in answers.EnumerateArray())
                    {
                        if (!rr.TryGetProperty("name", out var name) ||
                            !host.Equals(name.GetString()?.TrimEnd('.'), StringComparison.OrdinalIgnoreCase) ||
                            !rr.TryGetProperty("type", out var kind) || !kind.TryGetInt32(out int type) ||
                            (type != 1 && type != 5) || !rr.TryGetProperty("data", out var data)) continue;

                        int ttl = rr.TryGetProperty("TTL", out var value) && value.TryGetInt32(out int seconds)
                            ? Math.Max(0, seconds) : 0;
                        expires = Math.Min(expires, received + ttl * 1000L);
                        if (type == 5)
                        {
                            string target = data.GetString()?.TrimEnd('.');
                            if (string.IsNullOrEmpty(target) || target.Length > 253 ||
                                (alias != null && !alias.Equals(target, StringComparison.OrdinalIgnoreCase))) return new();
                            alias = target;
                        }
                        else if (IPAddress.TryParse(data.GetString(), out var ip) &&
                            ip.AddressFamily == AddressFamily.InterNetwork && !IsPoisoned(ip) && !result.Contains(ip))
                            result.Add(ip);
                    }
                    if (alias == null) break;
                    if (result.Count != 0 || !seen.Add(alias)) return new();
                    host = alias;
                }
                if (result.Count != 0 || seen.Count == before) break;
            }
            return result;
        }
    }
}
