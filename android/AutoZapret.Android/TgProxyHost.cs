using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Android.Content;
using AutoZapret.Core;
using AutoZapret.Proxy;

namespace AutoZapret.Android
{
    /// <summary>
    /// Telegram MTProto-прокси на телефоне.
    ///
    /// ЧТО ЭТО
    ///   Тот же `TgProxyServer`, что на десктопе и на Linux — файлы берутся из
    ///   `src/Proxy` как есть, копий нет. Человек открывает ссылку `tg://proxy`
    ///   в Telegram, и трафик идёт: Telegram → наш прокси → (свой релей /
    ///   публичный пул CfProxy / напрямую) → серверы Telegram.
    ///
    /// ЗАЧЕМ НА ТЕЛЕФОНЕ
    ///   Провайдер режет `149.154.167.x`, а Cloudflare — нет. Прокси уводит
    ///   соединение на чужой адрес, и Telegram работает даже там, где прямой
    ///   путь закрыт. Ровно та же задача, что на десктопе.
    ///
    /// ЧЕМ ОТЛИЧАЕТСЯ ОТ ДЕСКТОПА
    ///   * слушаем только `127.0.0.1` — снаружи телефон не должен быть открыт;
    ///   * путь данных задаёт `Paths.SetDataDir(FilesDir)`: APK — это zip,
    ///     писать в него нельзя, а `LocalApplicationData` на Android указывает
    ///     в неочевидное место;
    ///   * живёт в foreground-сервисе (`ZapretVpnService`), иначе система режет
    ///     фоновый трафик и соединения висят до таймаута.
    /// </summary>
    public static class TgProxyHost
    {
        /// <summary>Порт по умолчанию. 1443 — как у десктопа, чтобы ссылки совпадали.</summary>
        public const int DefaultPort = 1443;

        /// <summary>Адрес по умолчанию: только петля, снаружи телефон не открыт.</summary>
        public const string DefaultHost = "127.0.0.1";

        private static readonly object Gate = new object();

        private static TgProxyServer _server;
        private static string _secret = "";
        private static string _lastError = "";
        private static bool _pathsReady;

        /// <summary>
        /// Локальный SOCKS5 обхода, к которому ходит прокси. "" — напрямую.
        ///
        /// Помним отдельно, потому что при смене настроек (релей, пул) прокси
        /// перезапускается, а `TgProxyServer` не отдаёт своё значение наружу.
        /// Без этой копии перезапуск после смены релея сбросил бы обход — и
        /// прокси ушёл бы в прямой путь, то есть «на телефоне не работает».
        /// </summary>
        private static string _upstream = "";

        /// <summary>Прокси запущен.</summary>
        public static bool IsRunning
        {
            get { lock (Gate) return _server != null && _server.IsRunning; }
        }

        /// <summary>Порт, который реально слушается. 0 — не запущен.</summary>
        public static int Port
        {
            get { lock (Gate) return _server != null && _server.IsRunning ? _server.Port : 0; }
        }

        /// <summary>Секрет в hex без префикса dd. Пусто — ещё не создан.</summary>
        public static string Secret
        {
            get { lock (Gate) return _secret; }
        }

        /// <summary>Ошибка последнего запуска. Пусто — запуск удался.</summary>
        public static string LastError
        {
            get
            {
                lock (Gate)
                {
                    if (_server != null && !string.IsNullOrEmpty(_server.LastError)) return _server.LastError;
                    return _lastError ?? "";
                }
            }
        }

        /// <summary>Настройки адреса и порта из SharedPreferences.</summary>
        public static string ConfiguredHost(Context context)
        {
            if (context == null) return DefaultHost;
            ISharedPreferences prefs = context.GetSharedPreferences("autozapret", FileCreationMode.Private);
            return Settings.NormalizeHost(prefs.GetString("tg_proxy_host", DefaultHost));
        }

        public static int ConfiguredPort(Context context)
        {
            if (context == null) return DefaultPort;
            ISharedPreferences prefs = context.GetSharedPreferences("autozapret", FileCreationMode.Private);
            int port = prefs.GetInt("tg_proxy_port", DefaultPort);
            return port >= 1 && port <= 65535 ? port : DefaultPort;
        }

        /// <summary>
        /// Привязать каталог данных к каталогу приложения.
        ///
        /// Без этого переносимый код (`Paths`, кэш списков CfProxy) не знает,
        /// куда писать: на Android `AppDomain.BaseDirectory` — это APK, и
        /// запись туда невозможна.
        /// </summary>
        public static void InitPaths(Context context)
        {
            lock (Gate)
            {
                if (_pathsReady) return;
                if (context == null) return;

                string dir = context.FilesDir != null
                    ? context.FilesDir.AbsolutePath
                    : context.CacheDir.AbsolutePath;

                Paths.SetDataDir(Path.Combine(dir, "data"));
                Paths.EnsureDirectories();

                _pathsReady = true;
            }
        }

        /// <summary>
        /// Взять секрет из настроек или создать новый.
        ///
        /// 16 случайных байт через `RandomNumberGenerator`: секрет — это ключ,
        /// и предсказуемый ключ означает, что прокси может использовать кто
        /// угодно. В журнал не пишем (правило проекта).
        /// </summary>
        public static string EnsureSecret(Context context)
        {
            lock (Gate)
            {
                if (_secret.Length > 0) return _secret;

                if (context != null)
                {
                    ISharedPreferences prefs = context.GetSharedPreferences("autozapret", FileCreationMode.Private);
                    string saved = prefs.GetString("tg_proxy_secret", "");

                    if (saved != null && saved.Length == 32)
                    {
                        _secret = saved;
                        return _secret;
                    }
                }

                byte[] raw = new byte[16];

                using (RandomNumberGenerator rng = RandomNumberGenerator.Create())
                {
                    rng.GetBytes(raw);
                }

                StringBuilder hex = new StringBuilder(32);

                foreach (byte b in raw) hex.Append(b.ToString("x2"));

                _secret = hex.ToString();

                if (context != null)
                {
                    ISharedPreferences prefs = context.GetSharedPreferences("autozapret", FileCreationMode.Private);
                    ISharedPreferencesEditor editor = prefs.Edit();
                    editor.PutString("tg_proxy_secret", _secret);
                    editor.Apply();
                }

                return _secret;
            }
        }

        /// <summary>
        /// Запустить. Возвращает null при успехе, иначе текст ошибки.
        ///
        /// relay пусто — путь выберется сам: свой релей, затем публичный пул
        /// CfProxy, затем прямой. Порядок задан в `TgProxyServer.OpenUpstream`.
        ///
        /// upstreamSocks — локальный SOCKS5 обхода. На Android он ОБЯЗАТЕЛЕН,
        /// если обход включён: там это не системный перехват, а прокси, и без
        /// него наши соединения уходят мимо обхода. Проверено на телефоне:
        /// TCP:443 до Cloudflare не проходит вообще, а на ПК с работающим
        /// winws2 — проходит.
        /// </summary>
        public static string Start(Context context, int port, string relay, bool cfProxy,
                                   string upstreamSocks = null, string host = null)
        {
            lock (Gate)
            {
                if (_server != null && _server.IsRunning) return null;

                InitPaths(context);

                string secret = EnsureSecret(context);
                string bindHost = Settings.NormalizeHost(string.IsNullOrEmpty(host) ? ConfiguredHost(context) : host);
                int bindPort = port <= 0 ? ConfiguredPort(context) : port;

                TgProxyServer server = new TgProxyServer();

                // По умолчанию слушаем петлю: снаружи телефон открывать нельзя.
                // 0.0.0.0 или свой IP выбирают в настройках осознанно, с
                // предупреждением (как на десктопе).
                string error = server.Start(bindHost, bindPort, secret,
                                            relay, cfProxy, upstreamSocks);

                if (error != null)
                {
                    _lastError = error;
                    server.Dispose();
                    return error;
                }

                _lastError = "";
                _server = server;
                _upstream = upstreamSocks ?? "";
                return null;
            }
        }

        /// <summary>
        /// Сообщить прокси, через какой SOCKS5 ходить наружу.
        ///
        /// Вызывается, когда обход включают или выключают: прокси может быть
        /// уже запущен, и перезапускать его ради этого не нужно.
        /// </summary>
        public static void UpdateUpstreamSocks(string socks)
        {
            lock (Gate)
            {
                _upstream = socks ?? "";

                if (_server == null) return;

                try { _server.UpdateUpstreamSocks(socks); } catch { }
            }
        }

        /// <summary>Остановить. Безопасно вызывать повторно.</summary>
        public static void Stop()
        {
            lock (Gate)
            {
                if (_server == null) return;

                try { _server.Stop(); } catch { }
                try { _server.Dispose(); } catch { }

                _server = null;
                _lastError = "";
            }
        }

        /// <summary>
        /// Ссылка для Telegram.
        ///
        /// `127.0.0.1` — потому что Telegram на том же телефоне, и порт наружу
        /// не открыт. Секрет с префиксом `dd`: это obfuscated2, как на десктопе.
        /// </summary>
        public static string BuildLink(Context context)
        {
            int port = Port;

            if (port <= 0) port = ConfiguredPort(context);

            string secret = EnsureSecret(context);
            string host = Settings.ProxyClientHost(ConfiguredHost(context));

            return "tg://proxy?server=" + host + "&port=" + port + "&secret=dd" + secret;
        }

        /// <summary>Строка состояния для экрана и журнала.</summary>
        public static string StatusLine(Context context)
        {
            lock (Gate)
            {
                if (_server == null || !_server.IsRunning) return "Telegram-прокси: выключен";

                ProxyStats stats = _server.Stats;

                return "Telegram-прокси: " + _server.Host + ":" + _server.Port +
                       ", соединений " + stats.TotalConnections +
                       ", отказов " + stats.Rejected;
            }
        }

        // ------------------------------------------------------------------ настройки
        //
        // Свой релей и публичный пул CfProxy.
        //
        // ПОЧЕМУ ЭТО ЗДЕСЬ, А НЕ В СЕРВИСЕ. Ключи `tg_proxy_relay` и
        // `tg_proxy_cf` читает `ZapretVpnService.StartTgProxy` — один раз, в
        // момент старта. Записать их можно было только broadcast-командой из
        // adb: в интерфейсе полей не было вовсе. То есть функция работала и
        // была недостижима. Читаем и пишем их здесь, рядом с остальным
        // состоянием прокси, чтобы пары «прочитать/записать» не разъезжались.

        /// <summary>
        /// Адрес своего релея из настроек. Пустая строка — не использовать.
        ///
        /// Хранится как есть (может быть несколько через запятую — `WsTunnel`
        /// это поддерживает). Обрезаем пробелы: их легко набрать на телефоне,
        /// а `WsTunnel.BuildUri` на « https://…» не разберёт адрес.
        /// </summary>
        public static string Relay(Context context)
        {
            if (context == null) return "";

            ISharedPreferences prefs = context.GetSharedPreferences("autozapret", FileCreationMode.Private);
            string value = prefs.GetString("tg_proxy_relay", "");

            return value == null ? "" : value.Trim();
        }

        /// <summary>
        /// Разрешён ли публичный пул CfProxy. По умолчанию — да.
        ///
        /// Это запасной путь: когда свой релей не задан или не отвечает, пул
        /// даёт хоть какой-то шанс. Выключают его осознанно — если человек не
        /// доверяет чужим доменам или его провайдер режет весь Cloudflare.
        /// </summary>
        public static bool CfProxyEnabled(Context context)
        {
            if (context == null) return true;

            ISharedPreferences prefs = context.GetSharedPreferences("autozapret", FileCreationMode.Private);

            return prefs.GetBoolean("tg_proxy_cf", true);
        }

        /// <summary>
        /// Сохранить релей и флаг пула. Возвращает текст ошибки или null.
        ///
        /// ВАЖНО ПРО РАБОТАЮЩИЙ ПРОКСИ. Настройки читаются только в `Start`,
        /// поэтому запущенный прокси о них не узнает. Снаружи это выглядело бы
        /// как «вписал релей, а он не используется» — ровно та ложь, из-за
        /// которой человек ищет причину в релее. Поэтому здесь же
        /// перезапускаем: остановка и старт занимают доли секунды, а ссылка
        /// `tg://proxy` не меняется (секрет и порт те же), так что Telegram
        /// переподключится сам.
        /// </summary>
        public static string SaveSettings(Context context, string relay, bool cfProxy,
                                          string host = null, int port = 0)
        {
            if (context == null) return "нет контекста";

            string value = (relay ?? "").Trim();

            // Проверяем адрес до сохранения: опечатка в схеме превращается в
            // «релей не отвечает», и виноватым выглядит релей, а не ввод.
            if (value.Length > 0)
            {
                foreach (string item in WsTunnel.SplitRelays(value))
                {
                    Uri uri;

                    if (!Uri.TryCreate(item, UriKind.Absolute, out uri))
                        return "неверный адрес релея: " + item;

                    if (uri.Scheme != "https" && uri.Scheme != "wss")
                        return "релей должен быть https:// или wss://, получено: " + uri.Scheme;
                }
            }

            if (port < 0 || port > 65535) return "порт должен быть от 1 до 65535";

            string bindHost = string.IsNullOrEmpty(host)
                ? ConfiguredHost(context)
                : Settings.NormalizeHost(host);

            int bindPort = port > 0 ? port : ConfiguredPort(context);

            ISharedPreferences prefs = context.GetSharedPreferences("autozapret", FileCreationMode.Private);
            ISharedPreferencesEditor editor = prefs.Edit();

            editor.PutString("tg_proxy_relay", value);
            editor.PutBoolean("tg_proxy_cf", cfProxy);
            editor.PutString("tg_proxy_host", bindHost);
            editor.PutInt("tg_proxy_port", bindPort);
            editor.Apply();

            lock (Gate)
            {
                // Если прокси не запущен — просто сохранили: при старте
                // ZapretVpnService прочитает те же ключи.
                if (_server == null || !_server.IsRunning) return null;

                // Перезапуск под тем же замком: иначе между Stop и Start
                // влезет второй вызов и получит «уже запущен» от первого.
                string secret = _secret;
                string upstream = _upstream;

                try { _server.Stop(); } catch { }
                try { _server.Dispose(); } catch { }
                _server = null;

                TgProxyServer server = new TgProxyServer();

                string error = server.Start(bindHost, bindPort, secret, value, cfProxy, upstream);

                if (error != null)
                {
                    _lastError = error;
                    try { server.Dispose(); } catch { }
                    return error;
                }

                _lastError = "";
                _server = server;
            }

            return null;
        }

        /// <summary>
        /// Сохранить секрет вручную или сгенерировать новый. Возвращает ошибку
        /// или null. Работающий прокси переходит на новый ключ сразу (старые
        /// ссылки в Telegram перестают работать).
        /// </summary>
        public static string SetSecret(Context context, string raw)
        {
            string normalized = Settings.NormalizeSecret(raw);
            if (normalized.Length != 32) return "Секрет должен быть 32 hex-символа (16 байт)";

            lock (Gate)
            {
                _secret = normalized;

                if (context != null)
                {
                    ISharedPreferences prefs = context.GetSharedPreferences("autozapret", FileCreationMode.Private);
                    ISharedPreferencesEditor editor = prefs.Edit();
                    editor.PutString("tg_proxy_secret", normalized);
                    editor.Apply();
                }

                if (_server != null && _server.IsRunning)
                {
                    string error = _server.UpdateSecret(normalized);
                    if (error != null) return error;
                }
            }

            return null;
        }

        // ------------------------------------------------------------------ проверки

        /// <summary>
        /// Проверить релей сквозным запросом: TCP → TLS → WebSocket /apiws.
        ///
        /// Возвращает текст ошибки или null. Порт берётся из `PortPlan`, как в
        /// рабочем пути: проверять 443, когда обход ходит через 80, значит
        /// получить «не работает» на рабочем релее.
        ///
        /// ЧЕРЕЗ ОБХОД. На Android обход — это локальный SOCKS5, а не
        /// системный перехват. `WsTunnel.Probe` ходит напрямую, поэтому для
        /// проверки он не годится: на этой сети прямое TCP:443 до Cloudflare
        /// не проходит вообще, и рабочий релей был бы объявлен мёртвым.
        /// </summary>
        public static string ProbeRelay(Context context, string relay, int timeoutMs)
        {
            string value = (relay ?? "").Trim();

            if (value.Length == 0) return "релей не задан";

            List<string> relays = WsTunnel.SplitRelays(value);

            if (relays.Count == 0) return "релей не задан";

            string domain = ProbeDomain();
            string last = "релей не отвечает";

            foreach (string item in relays)
            {
                foreach (int port in PortPlan.Attempts(PortPlan.Remembered()))
                {
                    TcpClient tcp;
                    string error;

                    SslStream telegram = WsTunnel.Connect(item, domain, port, timeoutMs,
                                                          out tcp, out error, _upstream);

                    if (telegram == null)
                    {
                        last = error ?? "релей не ответил";
                        continue;
                    }

                    try
                    {
                        string wsError;
                        WsClient ws = WsClient.Connect(telegram, domain, DcTable.WsPath, timeoutMs, out wsError);

                        if (ws == null)
                        {
                            last = "туннель есть, но /apiws не поднялся: " + wsError;
                            continue;
                        }

                        ws.Close();
                        PortPlan.Remember(port);

                        return null;
                    }
                    catch (Exception ex)
                    {
                        last = "туннель есть, но верх не удался: " + ex.GetType().Name;
                    }
                    finally
                    {
                        try { telegram.Dispose(); } catch { }
                        if (tcp != null) { try { tcp.Close(); } catch { } }
                    }
                }
            }

            return last;
        }

        /// <summary>
        /// Проверить публичный пул CfProxy.
        ///
        /// `VerifyAll` сам поднимает WS-апгрейд на `/apiws` и возвращает
        /// человеческую сводку; `WorkingCount`/`Count` дают числа. Отдельно
        /// ходить по доменам не нужно — и нельзя: список живёт внутри пула.
        /// </summary>
        public static string ProbePool(int timeoutMs, out int working, out int total)
        {
            working = 0;
            total = 0;

            try
            {
                // DC 2 — обычный, не медиа: медиа-точки отвечают реже, и
                // проверять по ним значит показывать «пул мёртв» на живом пуле.
                string summary = CfProxyPool.VerifyAll(2, timeoutMs);

                working = CfProxyPool.WorkingCount;
                total = CfProxyPool.Count;

                return summary;
            }
            catch (Exception ex)
            {
                return "проверка пула не удалась: " + ex.GetType().Name + ": " + ex.Message;
            }
        }

        /// <summary>
        /// Домен для проверки релея.
        ///
        /// Берём точку DC 2 — это то, к чему релей воркера и подключится.
        /// Список `DcTable.WsDomains` всегда непуст, но на всякий случай есть
        /// запасное имя: пустая строка в `BuildUri` дала бы «неверный адрес».
        /// </summary>
        private static string ProbeDomain()
        {
            try
            {
                List<string> names = DcTable.WsDomains(2, false);

                if (names != null && names.Count > 0 && names[0].Length > 0) return names[0];
            }
            catch { }

            return "kws2.web.telegram.org";
        }
    }
}
