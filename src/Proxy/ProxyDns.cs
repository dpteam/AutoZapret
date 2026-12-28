using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using AutoZapret.Core;

namespace AutoZapret.Proxy
{
    /// <summary>
    /// Разрешение имён для апстримов Telegram-прокси: системный DNS и DoH
    /// наперегонки, с кэшем и паузой для DoH после отказа.
    ///
    /// Зачем: системный DNS в сетях с подменой может отдать чёрный адрес
    /// для `kws*.web.telegram.org` или домена Cloudflare. Раньше прямой путь
    /// ходил только через `Dns.GetHostAddresses`, и прокси не отличал
    /// «блокировку адреса» от «подмену DNS». DoH берём из нашего Core.Doh
    /// (предпочтительный сервер и bootstrap уже настроены в приложении).
    /// </summary>
    public static class ProxyDns
    {
        public const int CacheSeconds = 300;
        public const int DohDownSeconds = 30;

        private sealed class CacheEntry
        {
            public string Ip;
            public DateTime ExpiresUtc;
        }

        private static readonly object Gate = new object();
        private static readonly Dictionary<string, CacheEntry> Cache =
            new Dictionary<string, CacheEntry>(StringComparer.OrdinalIgnoreCase);
        private static DateTime _dohDownUntil = DateTime.MinValue;

        /// <summary>Последний источник ответа: "system", "doh" или "literal".</summary>
        public static string LastSource = "";

        public static string ResolveIpv4(string host, int timeoutMs = 3000)
        {
            if (string.IsNullOrWhiteSpace(host)) return null;

            IPAddress literal;
            if (IPAddress.TryParse(host, out literal))
            {
                LastSource = "literal";
                return literal.AddressFamily == AddressFamily.InterNetwork ? host : null;
            }

            string key = host.Trim().TrimEnd('.');
            DateTime now = DateTime.UtcNow;

            lock (Gate)
            {
                CacheEntry cached;
                if (Cache.TryGetValue(key, out cached) && cached.ExpiresUtc > now)
                {
                    LastSource = "cache";
                    return cached.Ip;
                }
            }

            Task<string> systemTask = Task.Run(delegate { return ResolveSystem(key); });

            Task<string> dohTask = null;
            bool dohAllowed = false;

            lock (Gate)
            {
                dohAllowed = DateTime.UtcNow >= _dohDownUntil;
            }

            if (dohAllowed)
            {
                dohTask = Task.Run(delegate
                {
                    string ip = ResolveDoh(key, timeoutMs);

                    if (string.IsNullOrEmpty(ip))
                    {
                        lock (Gate)
                        {
                            _dohDownUntil = DateTime.UtcNow.AddSeconds(DohDownSeconds);
                        }
                    }

                    return ip;
                });
            }

            DateTime deadline = DateTime.UtcNow.AddMilliseconds(Math.Max(500, timeoutMs) + 500);

            try
            {
                while (true)
                {
                    List<Task<string>> pending = new List<Task<string>>();
                    if (!systemTask.IsCompleted) pending.Add(systemTask);
                    if (dohTask != null && !dohTask.IsCompleted) pending.Add(dohTask);

                    if (systemTask.IsCompleted)
                    {
                        string ip = SafeResult(systemTask);
                        if (!string.IsNullOrEmpty(ip))
                        {
                            Remember(key, ip);
                            LastSource = "system";

                            // DoH догоняет в фоне: если системный DNS ответил
                            // подменой, следующий запрос возьмёт верный адрес
                            // из кэша. Ждать его здесь нельзя — соединение
                            // уже должно идти.
                            ObserveDohLater(key, dohTask);
                            return ip;
                        }
                    }

                    if (dohTask != null && dohTask.IsCompleted)
                    {
                        string ip = SafeResult(dohTask);
                        if (!string.IsNullOrEmpty(ip))
                        {
                            Remember(key, ip);
                            LastSource = "doh";
                            return ip;
                        }
                    }

                    if (pending.Count == 0) break;
                    if (DateTime.UtcNow >= deadline) break;

                    Task<string> finished = Task.WhenAny(pending).GetAwaiter().GetResult();
                    if (finished == null) break;
                }
            }
            catch { }

            return null;
        }

        public static void Reset()
        {
            lock (Gate)
            {
                Cache.Clear();
                _dohDownUntil = DateTime.MinValue;
            }
            LastSource = "";
        }

        private static string ResolveSystem(string host)
        {
            try
            {
                IPAddress[] addresses = Dns.GetHostAddresses(host);
                foreach (IPAddress address in addresses)
                    if (address.AddressFamily == AddressFamily.InterNetwork)
                        return address.ToString();
            }
            catch { }

            return null;
        }

        private static string ResolveDoh(string host, int timeoutMs)
        {
            try
            {
                List<IPAddress> addresses = Doh.Resolve(host, timeoutMs);
                foreach (IPAddress address in addresses)
                    if (address.AddressFamily == AddressFamily.InterNetwork)
                        return address.ToString();
            }
            catch { }

            return null;
        }

        private static void ObserveDohLater(string key, Task<string> dohTask)
        {
            if (dohTask == null) return;

            try
            {
                dohTask.ContinueWith(delegate(Task<string> task)
                {
                    if (task.Status != TaskStatus.RanToCompletion) return;
                    string ip = task.Result;
                    if (!string.IsNullOrEmpty(ip)) Remember(key, ip);
                }, TaskScheduler.Default);
            }
            catch { }
        }

        private static string SafeResult(Task<string> task)
        {
            try
            {
                if (task.Status == TaskStatus.RanToCompletion) return task.Result;
            }
            catch { }

            return null;
        }

        private static void Remember(string host, string ip)
        {
            if (string.IsNullOrEmpty(host) || string.IsNullOrEmpty(ip)) return;

            lock (Gate)
            {
                Cache[host] = new CacheEntry
                {
                    Ip = ip,
                    ExpiresUtc = DateTime.UtcNow.AddSeconds(CacheSeconds)
                };

                if (Cache.Count > 256)
                {
                    List<string> expired = new List<string>();
                    DateTime now = DateTime.UtcNow;
                    foreach (KeyValuePair<string, CacheEntry> pair in Cache)
                        if (pair.Value.ExpiresUtc <= now) expired.Add(pair.Key);
                    foreach (string key in expired) Cache.Remove(key);
                }
            }
        }
    }
}
