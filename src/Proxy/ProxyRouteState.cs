using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using AutoZapret.Core;

namespace AutoZapret.Proxy
{
    /// <summary>
    /// Состояние маршрутов Telegram-прокси: какой маршрут запомнен рабочим
    /// и какие сейчас на паузе. Формат совместим с прототипом
    /// (`tg-proxy-routes.json`), но хранится через наш Json/AtomicFile.
    /// </summary>
    public sealed class ProxyRouteState
    {
        public Dictionary<string, string> PreferredRoutes =
            new Dictionary<string, string>(StringComparer.Ordinal);

        public Dictionary<string, long> CooldownUntilUtcTicks =
            new Dictionary<string, long>(StringComparer.Ordinal);

        public static ProxyRouteState Empty()
        {
            return new ProxyRouteState();
        }
    }

    /// <summary>
    /// Файловое хранилище состояния маршрутов: data/state/tg-proxy-routes.json.
    /// Битый файл читается как пустое состояние и не роняет прокси.
    /// </summary>
    public sealed class ProxyRouteStateStore
    {
        private readonly string _path;

        public ProxyRouteStateStore(string path = null)
        {
            _path = string.IsNullOrWhiteSpace(path)
                ? Path.Combine(Paths.StateDir, "tg-proxy-routes.json")
                : path;
        }

        public string FilePath { get { return _path; } }

        public ProxyRouteState Load()
        {
            try
            {
                if (!File.Exists(_path)) return ProxyRouteState.Empty();

                Dictionary<string, object> root = Json.ParseObjectSafe(
                    File.ReadAllText(_path, Encoding.UTF8));

                if (root == null) return ProxyRouteState.Empty();

                Dictionary<string, object> preferred =
                    Json.GetObject(root, "preferredRoutes") ??
                    Json.GetObject(root, "PreferredRoutes");

                Dictionary<string, object> cooldowns =
                    Json.GetObject(root, "cooldownUntilUtcTicks") ??
                    Json.GetObject(root, "CooldownUntilUtcTicks");

                ProxyRouteState state = ProxyRouteState.Empty();

                if (preferred != null)
                {
                    foreach (KeyValuePair<string, object> pair in preferred)
                    {
                        string route = pair.Value as string;
                        if (!string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(route))
                            state.PreferredRoutes[pair.Key] = route.Trim();
                    }
                }

                long nowTicks = DateTimeOffset.UtcNow.UtcTicks;

                if (cooldowns != null)
                {
                    foreach (KeyValuePair<string, object> pair in cooldowns)
                    {
                        long until;
                        if (!TryTicks(pair.Value, out until)) continue;
                        if (until > nowTicks && !string.IsNullOrWhiteSpace(pair.Key))
                            state.CooldownUntilUtcTicks[pair.Key] = until;
                    }
                }

                return state;
            }
            catch (Exception ex)
            {
                Log.Debug("PROXY", "состояние маршрутов не прочитано: " + ex.Message);
                return ProxyRouteState.Empty();
            }
        }

        public void Save(ProxyRouteState state)
        {
            if (state == null) state = ProxyRouteState.Empty();

            try
            {
                Dictionary<string, object> root = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "schema", 1L }
                };

                Dictionary<string, object> preferred = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (KeyValuePair<string, string> pair in state.PreferredRoutes)
                    if (!string.IsNullOrEmpty(pair.Key) && !string.IsNullOrEmpty(pair.Value))
                        preferred[pair.Key] = pair.Value;

                Dictionary<string, object> cooldowns = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (KeyValuePair<string, long> pair in state.CooldownUntilUtcTicks)
                    if (!string.IsNullOrEmpty(pair.Key)) cooldowns[pair.Key] = pair.Value;

                root["preferredRoutes"] = preferred;
                root["cooldownUntilUtcTicks"] = cooldowns;

                string dir = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                AtomicFile.WriteAllText(_path, Json.Stringify(root), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Log.Debug("PROXY", "состояние маршрутов не сохранено: " + ex.Message);
            }
        }

        private static bool TryTicks(object value, out long ticks)
        {
            ticks = 0;
            if (value == null) return false;

            try
            {
                if (value is long) { ticks = (long)value; return true; }
                if (value is int) { ticks = (int)value; return true; }
                if (value is double)
                {
                    double d = (double)value;
                    if (double.IsNaN(d) || double.IsInfinity(d)) return false;
                    ticks = (long)d;
                    return true;
                }

                return long.TryParse(Convert.ToString(value), out ticks);
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Общая для маршрутов память на процесс: предпочтительный маршрут на
    /// сеть (DC/медиа) и карантин конкретных маршрутов. Перенесено из
    /// прототипа, но поверх наших UpstreamRoutes и CfProxyPool.
    ///
    /// Ключи как в прототипе:
    ///   предпочтение: "{wsdc}|main" или "{wsdc}|media" -> "direct:host" / "front:host";
    ///   карантин:     "{wsdc}|main|{routeKey}" -> UTC-ticks окончания.
    ///
    /// Запись асинхронная (debounce), чтобы Remember/Fail на каждом соединении
    /// не писали файл. Flush() сохраняет синхронно — для Stop и selftest.
    /// </summary>
    public static class ProxyRouteBook
    {
        private static readonly object Gate = new object();

        private static ProxyRouteStateStore _store = new ProxyRouteStateStore();
        private static ProxyRouteState _state = ProxyRouteState.Empty();
        private static bool _loaded;
        private static Timer _saveTimer;
        private static int _dirty;

        public static string DefaultStorePath
        {
            get { return new ProxyRouteStateStore().FilePath; }
        }

        /// <summary>Подменить хранилище (selftest): состояние перечитывается из файла.</summary>
        public static void UseStore(ProxyRouteStateStore store)
        {
            lock (Gate)
            {
                if (_saveTimer != null)
                {
                    try { _saveTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
                }

                _store = store ?? new ProxyRouteStateStore();
                _state = ProxyRouteState.Empty();
                _loaded = false;
                _dirty = 0;
            }
        }

        /// <summary>Вернуться к обычному файлу состояния (после selftest).</summary>
        public static void UseDefaultStore()
        {
            UseStore(new ProxyRouteStateStore());
        }

        public static int WsDc(int dc)
        {
            return dc == 203 ? 2 : dc;
        }

        public static string PreferredKey(int dc, bool isMedia)
        {
            return WsDc(dc) + "|" + (isMedia ? "media" : "main");
        }

        public static string CooldownKey(int dc, bool isMedia, string routeKey)
        {
            return PreferredKey(dc, isMedia) + "|" + (routeKey ?? "");
        }

        public static string DirectRoute(string domain)
        {
            return "direct:" + (domain ?? "").Trim().ToLowerInvariant();
        }

        public static string FrontRoute(string host, int port)
        {
            return (port == 80 ? "front80:" : "front:") + (host ?? "").Trim().ToLowerInvariant();
        }

        public static string TcpRoute(string host, int port)
        {
            return "tcp:" + (host ?? "").Trim() + ":" + port;
        }

        public static string PreferredRouteHost(string routeKey)
        {
            if (string.IsNullOrEmpty(routeKey)) return "";
            int colon = routeKey.IndexOf(':');
            return colon >= 0 && colon + 1 < routeKey.Length
                ? routeKey.Substring(colon + 1)
                : routeKey;
        }

        public static string Describe()
        {
            lock (Gate)
            {
                EnsureLoadedLocked();
                PruneExpiredLocked();

                List<string> parts = new List<string>();

                foreach (KeyValuePair<string, string> pair in _state.PreferredRoutes)
                    parts.Add("предпочтение " + pair.Key + " -> " + pair.Value);

                int cooling = _state.CooldownUntilUtcTicks.Count;
                if (cooling > 0) parts.Add("на паузе " + cooling);

                return parts.Count == 0 ? "маршруты не запомнены" : string.Join(", ", parts.ToArray());
            }
        }

        public static string GetPreferred(int dc, bool isMedia)
        {
            string key = PreferredKey(dc, isMedia);

            lock (Gate)
            {
                EnsureLoadedLocked();
                string route;
                return _state.PreferredRoutes.TryGetValue(key, out route) ? route : "";
            }
        }

        public static void SetPreferred(int dc, bool isMedia, string routeKey)
        {
            if (string.IsNullOrWhiteSpace(routeKey)) return;

            string key = PreferredKey(dc, isMedia);
            bool changed = false;

            lock (Gate)
            {
                EnsureLoadedLocked();
                string old;
                if (!_state.PreferredRoutes.TryGetValue(key, out old) ||
                    !string.Equals(old, routeKey, StringComparison.Ordinal))
                {
                    _state.PreferredRoutes[key] = routeKey;
                    changed = true;
                }
            }

            if (changed) ScheduleSave();
        }

        public static void ClearPreferredIf(int dc, bool isMedia, string routeKey)
        {
            if (string.IsNullOrWhiteSpace(routeKey)) return;

            string key = PreferredKey(dc, isMedia);
            bool changed = false;

            lock (Gate)
            {
                EnsureLoadedLocked();
                string old;
                if (_state.PreferredRoutes.TryGetValue(key, out old) &&
                    string.Equals(old, routeKey, StringComparison.Ordinal))
                {
                    _state.PreferredRoutes.Remove(key);
                    changed = true;
                }
            }

            if (changed) ScheduleSave();
        }

        public static bool IsCooling(int dc, bool isMedia, string routeKey)
        {
            if (string.IsNullOrWhiteSpace(routeKey)) return false;

            string key = CooldownKey(dc, isMedia, routeKey);

            lock (Gate)
            {
                EnsureLoadedLocked();
                long until;
                if (!_state.CooldownUntilUtcTicks.TryGetValue(key, out until)) return false;

                if (until > DateTimeOffset.UtcNow.UtcTicks) return true;

                _state.CooldownUntilUtcTicks.Remove(key);
                ScheduleSave();
                return false;
            }
        }

        public static int GetCooldownSeconds(int dc, bool isMedia, string routeKey)
        {
            if (string.IsNullOrWhiteSpace(routeKey)) return 0;

            string key = CooldownKey(dc, isMedia, routeKey);

            lock (Gate)
            {
                EnsureLoadedLocked();
                long until;
                if (!_state.CooldownUntilUtcTicks.TryGetValue(key, out until)) return 0;

                long left = until - DateTimeOffset.UtcNow.UtcTicks;
                if (left <= 0)
                {
                    _state.CooldownUntilUtcTicks.Remove(key);
                    ScheduleSave();
                    return 0;
                }

                return (int)Math.Ceiling(left / (double)TimeSpan.TicksPerSecond);
            }
        }

        public static void SetCooldown(int dc, bool isMedia, string routeKey, int seconds)
        {
            if (string.IsNullOrWhiteSpace(routeKey)) return;

            string key = CooldownKey(dc, isMedia, routeKey);
            long until = DateTimeOffset.UtcNow.AddSeconds(Math.Max(1, seconds)).UtcTicks;

            lock (Gate)
            {
                EnsureLoadedLocked();
                _state.CooldownUntilUtcTicks[key] = until;
            }

            ScheduleSave();
        }

        public static void ClearCooldown(int dc, bool isMedia, string routeKey)
        {
            if (string.IsNullOrWhiteSpace(routeKey)) return;

            string key = CooldownKey(dc, isMedia, routeKey);
            bool changed = false;

            lock (Gate)
            {
                EnsureLoadedLocked();
                changed = _state.CooldownUntilUtcTicks.Remove(key);
            }

            if (changed) ScheduleSave();
        }

        /// <summary>Забыть всё и записать пустое состояние (ручной сброс, selftest).</summary>
        public static void ResetAll()
        {
            lock (Gate)
            {
                if (_saveTimer != null)
                {
                    try { _saveTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
                }

                _state = ProxyRouteState.Empty();
                _loaded = true;
                _dirty = 0;
                _store.Save(ProxyRouteState.Empty());
            }
        }

        /// <summary>Сохранить состояние синхронно (Stop, selftest).</summary>
        public static void Flush()
        {
            ProxyRouteState snapshot;
            ProxyRouteStateStore store;

            lock (Gate)
            {
                if (_saveTimer != null)
                {
                    try { _saveTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
                }

                if (_dirty == 0 && !_loaded) return;

                EnsureLoadedLocked();
                PruneExpiredLocked();

                snapshot = CopyLocked();
                store = _store;
                _dirty = 0;
            }

            store.Save(snapshot);
        }

        private static void ScheduleSave()
        {
            Interlocked.Exchange(ref _dirty, 1);

            lock (Gate)
            {
                if (_saveTimer == null)
                {
                    _saveTimer = new Timer(delegate { Flush(); }, null, 1000, Timeout.Infinite);
                }
                else
                {
                    try { _saveTimer.Change(1000, Timeout.Infinite); } catch { }
                }
            }
        }

        private static void EnsureLoadedLocked()
        {
            if (_loaded) return;

            _loaded = true;
            _state = _store.Load();
        }

        private static void PruneExpiredLocked()
        {
            long now = DateTimeOffset.UtcNow.UtcTicks;
            List<string> expired = null;

            foreach (KeyValuePair<string, long> pair in _state.CooldownUntilUtcTicks)
            {
                if (pair.Value > now) continue;

                if (expired == null) expired = new List<string>();
                expired.Add(pair.Key);
            }

            if (expired == null) return;

            foreach (string key in expired) _state.CooldownUntilUtcTicks.Remove(key);
            Interlocked.Exchange(ref _dirty, 1);
        }

        private static ProxyRouteState CopyLocked()
        {
            ProxyRouteState copy = ProxyRouteState.Empty();

            foreach (KeyValuePair<string, string> pair in _state.PreferredRoutes)
                copy.PreferredRoutes[pair.Key] = pair.Value;

            foreach (KeyValuePair<string, long> pair in _state.CooldownUntilUtcTicks)
                copy.CooldownUntilUtcTicks[pair.Key] = pair.Value;

            return copy;
        }
    }
}
