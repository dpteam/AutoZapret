using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Text;

namespace AutoZapret.Core
{
    /// <summary>
    /// Настройки приложения.
    ///
    /// Правила:
    ///   * запись только через AtomicFile (temp -> File.Replace -> .bak);
    ///   * битый файл уезжает в *.corrupt-«ts», приложение стартует с дефолтами
    ///     и НЕ падает - пользователь не должен остаться без окна из-за одного байта;
    ///   * Normalize() приводит любые значения в допустимые границы (порт, режимы),
    ///     чтобы в UI не приезжал «порт 999999» из старого файла;
    ///   * секрет прокси не пишется в лог (только через Log.Secret).
    /// </summary>
    public sealed class Settings
    {
        public const int CurrentSchema = 1;

        // ---- engine
        public string EngineKind = "v1";           // v1 | v2 | own
        public string EngineVersion = "";          // заполняется после fetch-engine

        // ---- zapret
        public string StrategyId = "flowseal.general";

        // Выбор стратегии помнится ДЛЯ КАЖДОГО движка отдельно: у zapret 1 и
        // zapret 2 разные наборы id (flowseal.* и zapret2.*), и при смене движка
        // прошлый выбор «сгорал» — человек каждый раз заново искал свою стратегию.
        public string StrategyIdV1 = "";
        public string StrategyIdV2 = "";
        public string GameFilter = "off";          // off | tcp | udp | tcp+udp
        public string IpsetMode = "loaded";        // off | loaded | any
        public bool AutoStart = false;             // включать обход при запуске приложения
        public bool AutoStartMigrated = false;     // разовая миграция: раньше было true
        public bool SystemDns = false;             // локальный DoH-резолвер для всей системы
        public string DohServer = "";              // выбранный DoH-сервер; пусто — по умолчанию
        public bool OwnFakeSwap = true;            // свой движок: менять QUIC-фейк на каждый поток

        /// <summary>
        /// Ручной выбор QUIC-фейка для своего движка (имя .bin из библиотеки).
        /// Пусто — ротация как раньше. Задан и валиден — используется всегда,
        /// даже при включённой смене фейка: явный выбор человека важнее ротации.
        /// </summary>
        public string OwnQuicFake = "";

        /// <summary>
        /// Фоновое снятие TLS/QUIC фейков с посещаемых сайтов (WinDivert sniff).
        /// По умолчанию выключено: это лишний перехват пакетов и запись файлов.
        /// </summary>
        public bool CaptureFakes = false;
        public bool GameFilterMigrated = false;    // разовая миграция: игровой фильтр был включён
        public bool ReconnectOnStrategy = true;    // перезапускать обход при смене стратегии
        public bool ServiceMode = false;           // запускать как службу, а не как процесс

        /// <summary>
        /// Перезапускать службу при смене стратегии.
        ///
        /// По умолчанию ВЫКЛЮЧЕНО, и это осознанно. Служба работает без окна и
        /// держит обход для всей системы: перезапуск — это разрыв всех
        /// соединений на несколько секунд. Человек, который просто листает
        /// список стратегий и смотрит описания, не должен из-за этого терять
        /// загрузку. Включают те, кому нужно «поменял и сразу работает».
        /// </summary>
        public bool ServiceRestartOnStrategy = false;
        public bool AutoPilot = false;             // автоподбор стратегии в фоне

        /// <summary>
        /// Пауза между переключениями автопилота, минуты.
        ///
        /// Каждый перезапуск движка рвёт все соединения, поэтому «нашёл, что не
        /// работает — переключил» без паузы превращается в мигание интернета:
        /// цикл проверки короче, чем время стабилизации сети. 0 — без паузы.
        /// </summary>
        public int AutoPilotCooldownMinutes = 30;

        /// <summary>Потолок переключений автопилота за час (0 — без потолка).</summary>
        public int AutoPilotMaxPerHour = 2;

        /// <summary>
        /// Сколько целей нужно, чтобы вывод «стратегия не работает» считался
        /// доказанным. При 1–2 целях это лотерея (0% или 100%), поэтому набор
        /// добирается встроенными целями до этого числа.
        /// </summary>
        public int AutoPilotMinTargets = 3;

        public bool ProcessPresets = false;        // переключать стратегию под запущенное приложение

        /// <summary>
        /// Проверять стратегии по доменам из своего списка, а не по встроенным.
        ///
        /// По умолчанию выключено: встроенный набор (youtube, discord, google)
        /// — то, с чего начинает большинство, и он же даёт сравнимый результат
        /// между людьми. Включают те, у кого проблема с конкретным сайтом,
        /// которого в наборе нет.
        /// </summary>
        public bool ProbeOwnList = false;

        // ---- proxy
        public bool ProxyEnabled = false;
        public string ProxyHost = "127.0.0.1";
        public int ProxyPort = 1443;
        public string ProxySecret = "";            // 32 hex-символа, без префикса dd

        /// <summary>
        /// Публичный пул CfProxy как последний резерв.
        ///
        /// Когда прямой путь и свой релей недоступны, можно выйти через чужие
        /// Cloudflare Worker'ы из списка Flowseal/tg-ws-proxy. Содержимое
        /// остаётся зашифрованным (TLS до Telegram), но владелец воркера видит,
        /// к какому DC вы идёте, сколько передаёте и когда.
        ///
        /// Флаг существовал и раньше, но НИГДЕ не использовался: значение
        /// сохранялось в настройках и ничего не меняло. Теперь он управляет
        /// резервом по-настоящему.
        /// </summary>
        public bool ProxyCfProxy = true;

        /// <summary>
        /// Свои домены для прослойки CfProxy — пробуются ПЕРЕД публичным пулом.
        ///
        /// Зачем: публичный пул — чужие домены. Они умирают, их блокируют по
        /// имени, и тогда резерва нет вовсе. Свой домен это решает, и воркер
        /// разворачивать не нужно — реле работает на edge Cloudflare.
        ///
        /// Что нужно человеку:
        ///   1) купить домен и добавить его в Cloudflare (NS на Cloudflare);
        ///   2) в Cloudflare включить SSL-режим «Flexible» — Cloudflare
        ///      тогда сам терминирует TLS, а к Telegram идёт по 80;
        ///   3) создать A-записи `kws1`, `kws2`, `kws3`, `kws4`, `kws5` и
        ///      `kws203` на IP дата-центров Telegram (адреса — как в DcTable;
        ///      `kws203` можно не заводить, он ходит через `kws2`).
        ///
        /// После этого `kws{dc}.(свой домен)` отвечает тем же `/apiws`, что и
        /// публичный пул, и трафик не идёт через чужой воркер.
        ///
        /// Список, а не одна строка: доменов может быть несколько (запасной,
        /// второй DC-набор), и порядок здесь — это порядок попыток.
        /// Значения нормализуются в Normalize() через NormalizeDomains().
        /// </summary>
        public List<string> ProxyOwnDomains = new List<string>();

        /// <summary>
        /// Держать прогретые WS-соединения к Telegram.
        ///
        /// Одно соединение клиента стоит ДВУХ полных TLS-рукопожатий (до релея
        /// и от релея до Telegram), а Telegram открывает десятки соединений
        /// подряд. Выгодно заранее держать несколько уже поднятых: новый
        /// клиент забирает готовое и сразу шлёт свой relay_init.
        ///
        /// Это НЕ мультиплексирование: соединение достаётся одному клиенту
        /// целиком. Выключают те, кому важен каждый открытый сокет или кто
        /// платит за трафик; цена выключения — задержка на каждом соединении.
        /// </summary>
        public bool ProxyWarmPool = true;

        /// <summary>
        /// Сколько прогретых соединений держать на одно направление (DC + медиа).
        ///
        /// Границы 1..16: меньше одного — пула нет, больше шестнадцати — это
        /// десятки простаивающих TLS-соединений к Telegram без всякой пользы.
        /// </summary>
        public int ProxyWarmPoolSize = 4;

        /// <summary>
        /// Внешний релей для Telegram (Cloudflare Worker или свой сервер).
        ///
        /// Пусто — подключаемся к Telegram напрямую. Задано (например
        /// `cdn.example.workers.dev`) — сначала пробуем туннель через релей,
        /// потому что в сетях с блокировкой по адресу прямой путь не работает
        /// вообще, а релей меняет адрес назначения.
        /// </summary>
        public string ProxyRelay = "";

        // ---- HTTP-прокси для программ
        //
        // Отдельно от Telegram-прокси: тот говорит по MTProto через WebSocket,
        // а этот понимает `CONNECT`/`HTTPS_PROXY` — то есть то, что умеют
        // curl, git, npm, pip и любая программа с настройкой прокси.
        //
        // Зачем он нужен, если есть WinDivert: перехват пакетов не меняет
        // решения программы и не лечит подмену DNS. Прокси резолвит имена сам
        // (через DoH) и забирает трафик в свой процесс — это второй,
        // независимый путь.

        /// <summary>Поднимать прокси при старте приложения и держать включённым.</summary>
        public bool HttpProxyEnabled = false;

        /// <summary>
        /// Порт. 12334 — как в примере пользователя, чтобы
        /// `setx HTTPS_PROXY "http://127.0.0.1:12334"` работал сразу.
        /// Границы 1024..65535: ниже 1024 — привилегированные порты, и
        /// прокси молча не запустится.
        /// </summary>
        public int HttpProxyPort = 12334;

        /// <summary>
        /// Адрес прослушивания. Только `127.0.0.1` (эта машина) или `0.0.0.0`
        /// (вся локальная сеть). Второе — осознанный выбор с предупреждением:
        /// прокси не требует пароля, и любой в сети сможет через него ходить.
        /// </summary>
        public string HttpProxyBind = "127.0.0.1";

        /// <summary>
        /// Резолвить имена через DoH, а не системным резолвером. Это и есть
        /// лечение подмены DNS: системный ответ может быть заглушкой.
        /// </summary>
        public bool HttpProxyDoh = true;

        /// <summary>
        /// Прежние значения `HTTPS_PROXY`/`HTTP_PROXY`/`NO_PROXY`, если они были
        /// чужими (корпоративный прокси, ручная настройка).
        ///
        /// Зачем хранить: кнопка «Прописать в систему» перезаписывает переменные
        /// пользователя. Если перезаписать и потом «просто удалить», человек
        /// потеряет рабочую настройку, которую ставил не он и не мы. Поэтому
        /// перед записью читаем, запоминаем здесь и возвращаем при «Убрать».
        ///
        /// Пустая строка означает «прежнего значения не было» — тогда при
        /// «Убрать» переменная именно удаляется, а не затирается пустотой.
        /// </summary>
        public string HttpProxyPrevHttps = "";
        public string HttpProxyPrevHttp = "";
        public string HttpProxyPrevNoProxy = "";

        /// <summary>
        /// Не снимать переменные окружения при выходе из приложения.
        ///
        /// По умолчанию ВЫКЛЮЧЕНО, и это защита, а не осторожность: прокси
        /// живёт внутри нашего процесса. Программа закрылась — порт умер, а
        /// `HTTPS_PROXY` остался. После этого интернет «умирает» у всех
        /// программ сразу, и человек ищет причину в провайдере.
        ///
        /// Включают те, у кого прокси поднят службой и живёт дольше окна.
        /// </summary>
        public bool HttpProxyKeepOnExit = false;

        // ---- ui
        public string Theme = "dark";
        public bool SimpleMode = true;
        public bool MinimizeToTray = false;
        public bool StartMinimized = false;
        public bool CloseToTrayHintShown = false;
        public bool CloseToTrayChosen = false;      // пользователь явно трогал переключатель
        public string Language = "ru";              // ru | en

        // ---- updates
        public bool UpdateEngine = true;
        public bool UpdateApp = true;
        public bool UpdateLists = true;
        public string UpdateChannel = "stable";    // stable | beta

        // ---- misc
        public string LastRunVersion = "";
        public string LastRunAt = "";

        /// <summary>Язык интерфейса. Всё, что не «en», — русский.</summary>
        public static string NormalizeLanguage(string value)
        {
            if (string.IsNullOrEmpty(value)) return "ru";
            return string.Equals(value.Trim(), "en", StringComparison.OrdinalIgnoreCase) ? "en" : "ru";
        }

        private static readonly object Gate = new object();
        private static Settings _current;

        /// <summary>Текущие настройки. Никогда не null.</summary>
        public static Settings Current
        {
            get
            {
                lock (Gate)
                {
                    if (_current == null) _current = Load();
                    return _current;
                }
            }
        }

        /// <summary>Подменить текущие (после загрузки из другого места, в тестах).</summary>
        public static void SetCurrent(Settings settings)
        {
            lock (Gate) _current = settings ?? new Settings();
        }

        // ------------------------------------------------------------------ load

        public static Settings Load()
        {
            string path = Paths.SettingsFile;
            string text = AtomicFile.ReadAllTextOrNull(path);

            if (text == null)
            {
                // может быть, есть бэкап от прошлой атомарной записи
                text = AtomicFile.ReadAllTextOrNull(path + ".bak");
                if (text != null) Log.Warn("APP", "settings.json отсутствует, читаю .bak");
            }

            if (text == null)
            {
                Settings fresh = new Settings();
                fresh.Normalize();
                return fresh;
            }

            Dictionary<string, object> map = Json.ParseObjectSafe(text);
            if (map == null)
            {
                string moved = AtomicFile.Quarantine(path);
                Log.Error("APP", "settings.json не разобрался" + (moved != null ? ", перемещён в " + moved : ""));
                Settings fallback = new Settings();
                fallback.Normalize();
                return fallback;
            }

            Settings s = FromMap(map);
            s.Normalize();
            return s;
        }

        private static Settings FromMap(Dictionary<string, object> map)
        {
            Settings s = new Settings();

            Dictionary<string, object> engine = Json.GetObject(map, "engine");
            if (engine != null)
            {
                s.EngineKind = Json.GetString(engine, "kind", s.EngineKind);
                s.EngineVersion = Json.GetString(engine, "version", s.EngineVersion);

                // Незнакомое значение (старая версия, правка руками) сводим к v1:
                // иначе список движков окажется без выбранного пункта, а
                // переключение начнёт работать «через раз».
                if (s.EngineKind != "v1" && s.EngineKind != "v2" && s.EngineKind != "own")
                    s.EngineKind = "v1";
            }

            Dictionary<string, object> zapret = Json.GetObject(map, "zapret");
            if (zapret != null)
            {
                s.StrategyId = Json.GetString(zapret, "strategyId", s.StrategyId);
                s.GameFilter = Json.GetString(zapret, "gameFilter", s.GameFilter);
                s.IpsetMode = Json.GetString(zapret, "ipsetMode", s.IpsetMode);
                s.AutoStart = Json.GetBool(zapret, "autoStart", s.AutoStart);
                s.AutoStartMigrated = Json.GetBool(zapret, "autoStartMigrated", s.AutoStartMigrated);
                s.ReconnectOnStrategy = Json.GetBool(zapret, "reconnectOnStrategy", s.ReconnectOnStrategy);
                s.ServiceRestartOnStrategy = Json.GetBool(zapret, "serviceRestartOnStrategy", s.ServiceRestartOnStrategy);
                s.SystemDns = Json.GetBool(zapret, "systemDns", s.SystemDns);
                s.OwnFakeSwap = Json.GetBool(zapret, "ownFakeSwap", s.OwnFakeSwap);
                s.OwnQuicFake = Json.GetString(zapret, "ownQuicFake", s.OwnQuicFake);
                s.CaptureFakes = Json.GetBool(zapret, "captureFakes", s.CaptureFakes);

                // Разовая миграция: раньше «включать обход при старте» было
                // включено по умолчанию, и приложение само лезло в сеть при
                // каждом запуске. Кто этого хотел — включит обратно в настройках.
                if (!s.AutoStartMigrated)
                {
                    s.AutoStart = false;
                    s.AutoStartMigrated = true;
                }

                // Разовая миграция: игровой фильтр был включён по умолчанию, а это
                // `--wf-tcp=…,1024-65535` — WinDivert ловит ВЕСЬ трафик машины.
                // У Flowseal игровой фильтр по умолчанию выключен, и перехват
                // только нужных портов. Лишний перехват — это лишние потери пакетов,
                // из-за которых TLS-соединения рвутся «сами по себе».
                s.GameFilterMigrated = Json.GetBool(zapret, "gameFilterMigrated", s.GameFilterMigrated);

                if (!s.GameFilterMigrated)
                {
                    if (string.Equals(s.GameFilter, "tcp+udp", StringComparison.OrdinalIgnoreCase))
                        s.GameFilter = "off";

                    s.GameFilterMigrated = true;
                }
                s.ServiceMode = Json.GetBool(zapret, "serviceMode", s.ServiceMode);
                s.AutoPilot = Json.GetBool(zapret, "autoPilot", s.AutoPilot);
                s.AutoPilotCooldownMinutes = Json.GetInt(zapret, "autoPilotCooldown", s.AutoPilotCooldownMinutes);
                s.AutoPilotMaxPerHour = Json.GetInt(zapret, "autoPilotMaxPerHour", s.AutoPilotMaxPerHour);
                s.AutoPilotMinTargets = Json.GetInt(zapret, "autoPilotMinTargets", s.AutoPilotMinTargets);
                s.ProcessPresets = Json.GetBool(zapret, "processPresets", s.ProcessPresets);
                s.ProbeOwnList = Json.GetBool(zapret, "probeOwnList", s.ProbeOwnList);
                s.StrategyIdV1 = Json.GetString(zapret, "strategyIdV1", s.StrategyIdV1);
                s.StrategyIdV2 = Json.GetString(zapret, "strategyIdV2", s.StrategyIdV2);

                // Миграция к «своя стратегия на каждый движок»: раньше выбор был
                // один общий. Кладём его в слот того движка, который сейчас выбран,
                // чтобы у человека ничего не поменялось после обновления.
                if (s.StrategyIdV1.Length == 0 && s.StrategyIdV2.Length == 0 && s.StrategyId.Length > 0)
                {
                    if (string.Equals(s.EngineKind, "v2", StringComparison.OrdinalIgnoreCase))
                        s.StrategyIdV2 = s.StrategyId;
                    else
                        s.StrategyIdV1 = s.StrategyId;
                }
            }

            Dictionary<string, object> dns = Json.GetObject(map, "dns");
            if (dns != null)
            {
                s.DohServer = Json.GetString(dns, "dohServer", s.DohServer);
            }

            Dictionary<string, object> proxy = Json.GetObject(map, "proxy");
            if (proxy != null)
            {
                s.ProxyEnabled = Json.GetBool(proxy, "enabled", s.ProxyEnabled);
                s.ProxyHost = Json.GetString(proxy, "host", s.ProxyHost);
                s.ProxyPort = Json.GetInt(proxy, "port", s.ProxyPort);
                s.ProxySecret = Json.GetString(proxy, "secret", s.ProxySecret);
                s.ProxyRelay = Json.GetString(proxy, "relay", s.ProxyRelay);
                s.ProxyCfProxy = Json.GetBool(proxy, "cfProxy", s.ProxyCfProxy);
                s.ProxyOwnDomains = NormalizeDomains(ReadStringArray(proxy, "ownDomains"));
                s.ProxyWarmPool = Json.GetBool(proxy, "warmPool", s.ProxyWarmPool);
                s.ProxyWarmPoolSize = Json.GetInt(proxy, "warmPoolSize", s.ProxyWarmPoolSize);

                s.HttpProxyEnabled = Json.GetBool(proxy, "httpEnabled", s.HttpProxyEnabled);
                s.HttpProxyPort = Json.GetInt(proxy, "httpPort", s.HttpProxyPort);
                s.HttpProxyBind = Json.GetString(proxy, "httpBind", s.HttpProxyBind);
                s.HttpProxyDoh = Json.GetBool(proxy, "httpDoh", s.HttpProxyDoh);
                s.HttpProxyPrevHttps = Json.GetString(proxy, "httpPrevHttps", s.HttpProxyPrevHttps);
                s.HttpProxyPrevHttp = Json.GetString(proxy, "httpPrevHttp", s.HttpProxyPrevHttp);
                s.HttpProxyPrevNoProxy = Json.GetString(proxy, "httpPrevNoProxy", s.HttpProxyPrevNoProxy);
                s.HttpProxyKeepOnExit = Json.GetBool(proxy, "httpKeepOnExit", s.HttpProxyKeepOnExit);
            }

            Dictionary<string, object> ui = Json.GetObject(map, "ui");
            if (ui != null)
            {
                s.Theme = Json.GetString(ui, "theme", s.Theme);
                s.SimpleMode = Json.GetBool(ui, "simpleMode", s.SimpleMode);

                // Раньше «Закрывать в трей» было включено по умолчанию, и крестик
                // лишь прятал окно — приходилось закрывать дважды. Старые файлы
                // без отметки выбора считаем согласившимися на обычное закрытие;
                // явный выбор хранится в closeToTrayChosen.
                s.CloseToTrayChosen = Json.GetBool(ui, "closeToTrayChosen", false);
                s.MinimizeToTray = s.CloseToTrayChosen &&
                                   Json.GetBool(ui, "minimizeToTray", false);

                s.StartMinimized = Json.GetBool(ui, "startMinimized", s.StartMinimized);
                s.CloseToTrayHintShown = Json.GetBool(ui, "closeToTrayHintShown", s.CloseToTrayHintShown);
                s.Language = Json.GetString(ui, "language", s.Language);
            }

            Dictionary<string, object> updates = Json.GetObject(map, "updates");
            if (updates != null)
            {
                s.UpdateEngine = Json.GetBool(updates, "engine", s.UpdateEngine);
                s.UpdateApp = Json.GetBool(updates, "app", s.UpdateApp);
                s.UpdateLists = Json.GetBool(updates, "lists", s.UpdateLists);
                s.UpdateChannel = Json.GetString(updates, "channel", s.UpdateChannel);
            }

            Dictionary<string, object> misc = Json.GetObject(map, "misc");
            if (misc != null)
            {
                s.LastRunVersion = Json.GetString(misc, "lastRunVersion", s.LastRunVersion);
                s.LastRunAt = Json.GetString(misc, "lastRunAt", s.LastRunAt);
            }

            return s;
        }

        /// <summary>
        /// Читает массив строк из JSON-объекта. Всё, что не строка, пропускаем:
        /// в файле мог оказаться `null`, число или вложенный объект после
        /// правки руками, а падать из-за одной записи настройки не должны.
        /// </summary>
        private static List<string> ReadStringArray(Dictionary<string, object> map, string key)
        {
            List<string> result = new List<string>();

            List<object> raw = Json.GetArray(map, key);
            if (raw == null) return result;

            foreach (object item in raw)
            {
                string text = item as string;
                if (text != null) result.Add(text);
            }

            return result;
        }

        // ------------------------------------------------------------------ save

        public void Save()
        {
            Normalize();
            string json = ToJson();
            AtomicFile.WriteAllText(Paths.SettingsFile, json);
            lock (Gate) _current = this;
        }

        public string ToJson()
        {
            Dictionary<string, object> root = new Dictionary<string, object>(StringComparer.Ordinal);
            root["schema"] = CurrentSchema;

            root["engine"] = Map(
                "kind", EngineKind,
                "version", EngineVersion);

            root["zapret"] = Map(
                "strategyId", StrategyId,
                "strategyIdV1", StrategyIdV1,
                "strategyIdV2", StrategyIdV2,
                "gameFilter", GameFilter,
                "ipsetMode", IpsetMode,
                "autoStart", AutoStart,
                "autoStartMigrated", AutoStartMigrated,
                "gameFilterMigrated", GameFilterMigrated,
                "reconnectOnStrategy", ReconnectOnStrategy,
                "serviceRestartOnStrategy", ServiceRestartOnStrategy,
                "systemDns", SystemDns,
                "ownFakeSwap", OwnFakeSwap,
                "ownQuicFake", OwnQuicFake,
                "captureFakes", CaptureFakes,
                "serviceMode", ServiceMode,
                "autoPilot", AutoPilot,
                "autoPilotCooldown", AutoPilotCooldownMinutes,
                "autoPilotMaxPerHour", AutoPilotMaxPerHour,
                "autoPilotMinTargets", AutoPilotMinTargets,
                "processPresets", ProcessPresets,
                "probeOwnList", ProbeOwnList);

            root["dns"] = Map(
                "dohServer", DohServer);

            root["proxy"] = Map(
                "enabled", ProxyEnabled,
                "host", ProxyHost,
                "port", (long)ProxyPort,
                "secret", ProxySecret,
                "relay", ProxyRelay,
                "cfProxy", ProxyCfProxy,
                "ownDomains", ProxyOwnDomains,
                "warmPool", ProxyWarmPool,
                "warmPoolSize", (long)ProxyWarmPoolSize,
                "httpEnabled", HttpProxyEnabled,
                "httpPort", (long)HttpProxyPort,
                "httpBind", HttpProxyBind,
                "httpDoh", HttpProxyDoh,
                "httpPrevHttps", HttpProxyPrevHttps,
                "httpPrevHttp", HttpProxyPrevHttp,
                "httpPrevNoProxy", HttpProxyPrevNoProxy,
                "httpKeepOnExit", HttpProxyKeepOnExit);

            root["ui"] = Map(
                "theme", Theme,
                "simpleMode", SimpleMode,
                "minimizeToTray", MinimizeToTray,
                "closeToTrayChosen", CloseToTrayChosen,
                "startMinimized", StartMinimized,
                "closeToTrayHintShown", CloseToTrayHintShown,
                "language", Language);

            root["updates"] = Map(
                "engine", UpdateEngine,
                "app", UpdateApp,
                "lists", UpdateLists,
                "channel", UpdateChannel);

            root["misc"] = Map(
                "lastRunVersion", LastRunVersion,
                "lastRunAt", LastRunAt);

            return Json.Stringify(root);
        }

        private static Dictionary<string, object> Map(params object[] pairs)
        {
            Dictionary<string, object> map = new Dictionary<string, object>(StringComparer.Ordinal);
            for (int i = 0; i + 1 < pairs.Length; i += 2)
                map[Convert.ToString(pairs[i], CultureInfo.InvariantCulture)] = pairs[i + 1];
            return map;
        }

        // --------------------------------------------------------------- normalize

        /// <summary>Приводит всё в допустимые границы. Идемпотентно.</summary>
        public void Normalize()
        {
            EngineKind = OneOf(EngineKind, "v1", "v2", "own");
            GameFilter = OneOf(GameFilter, "off", "tcp", "udp", "tcp+udp");
            IpsetMode = OneOf(IpsetMode, "off", "loaded", "any");
            Theme = OneOf(Theme, "dark", "light", "oled");
            UpdateChannel = OneOf(UpdateChannel, "stable", "beta");

            if (string.IsNullOrWhiteSpace(StrategyId)) StrategyId = "flowseal.general";

            // Выбранный DoH-сервер: пусто — по умолчанию; мусор из правки
            // руками не должен попасть в HttpClient, поэтому нормализуем.
            DohServer = DohServers.NormalizeUri(DohServer);

            ProxyHost = NormalizeHost(ProxyHost);
            if (ProxyPort < 1 || ProxyPort > 65535) ProxyPort = 1443;
            ProxySecret = NormalizeSecret(ProxySecret);
            if (ProxySecret.Length == 0) ProxySecret = NewSecret();

            // Релей: убираем пробелы и переводы строк (человек копирует из
            // панели Cloudflare, там адрес легко приезжает с хвостом), но
            // сам формат не переписываем — разберёт WsTunnel и скажет, что не так.
            ProxyRelay = (ProxyRelay ?? "").Trim();

            // Свои домены CfProxy. Строка обязана быть здесь: поле, которого
            // нет в Normalize(), живёт в файле в том виде, в каком пришло
            // (пробелы, заглавные буквы, дубли), а Save() переписывает файл —
            // и «вписал домен, а он не работает» ищется в настройках Cloudflare
            // вместо одной строки кода. Заодно отсекаем мусор: он попал бы
            // в DNS-запрос и в TLS-рукопожатие.
            ProxyOwnDomains = NormalizeDomains(ProxyOwnDomains);

            // Пул прогретых соединений: размер держим в 1..16.
            //
            // Без этой строки значение вне границ (0 из старого файла, 99 из
            // правки руками) дошло бы до пула и молча превратилось бы в
            // «пул не работает» или «сотня сокетов к Telegram». Та же грабля,
            // что с EngineKind: новое поле обязано попасть в Normalize, иначе
            // Save() его тихо переписывает.
            if (ProxyWarmPoolSize < 1) ProxyWarmPoolSize = 1;
            if (ProxyWarmPoolSize > 16) ProxyWarmPoolSize = 16;

            // HTTP-прокси для программ.
            //
            // Порт ниже 1024 не «неудобен», а не запустится: bind на
            // привилегированный порт от обычного пользователя даёт отказ, и
            // человек ищет причину в стратегии. Значение вне границ приходит
            // из старого файла или правки руками.
            if (HttpProxyPort < 1024 || HttpProxyPort > 65535) HttpProxyPort = 12334;

            // Адрес — только два допустимых значения. Через OneOf, а не
            // проверкой на пустоту: `localhost`, `*` и `::` тоже приезжают из
            // правки руками, и каждый из них означает что-то своё, а прокси
            // умеет ровно два.
            HttpProxyBind = OneOf(HttpProxyBind, "127.0.0.1", "0.0.0.0");

            // Прежние значения переменных окружения. Обрезаем пробелы и
            // переводы строк: их присылает UI, а из реестра значение приходит
            // ровно тем, чем его записали. Пустая строка — «не было», и это
            // отличается от «было пустым» только намерением, а не смыслом.
            HttpProxyPrevHttps = (HttpProxyPrevHttps ?? "").Trim();
            HttpProxyPrevHttp = (HttpProxyPrevHttp ?? "").Trim();
            HttpProxyPrevNoProxy = (HttpProxyPrevNoProxy ?? "").Trim();

            // Пороги автопилота. Приходят из старого файла или правки руками,
            // поэтому в Normalize, а не только при применении в AppHost:
            // отрицательная пауза превращала бы проверку «прошло N минут» в
            // всегда-истину, а MinTargets=0 — в «вывод по нулю целей».
            if (AutoPilotCooldownMinutes < 0) AutoPilotCooldownMinutes = 0;
            if (AutoPilotCooldownMinutes > 1440) AutoPilotCooldownMinutes = 1440;

            if (AutoPilotMaxPerHour < 0) AutoPilotMaxPerHour = 0;
            if (AutoPilotMaxPerHour > 60) AutoPilotMaxPerHour = 60;

            if (AutoPilotMinTargets < 1) AutoPilotMinTargets = 1;
            if (AutoPilotMinTargets > 10) AutoPilotMinTargets = 10;

            if (string.IsNullOrEmpty(EngineVersion)) EngineVersion = "";

            // Имя фейка — только имя файла, без путей: значение приходит из UI
            // и из settings.json, который можно поправить руками. Путь наружу
            // (.., абсолютный путь) иначе увёл бы выбор в произвольный файл.
            OwnQuicFake = NormalizeFakeFileName(OwnQuicFake);
        }

        /// <summary>
        /// Оставляет от строки только безопасное имя .bin (без каталогов).
        /// Пустая строка означает «выбор не задан».
        /// </summary>
        public static string NormalizeFakeFileName(string value)
        {
            string name = (value ?? "").Trim();
            if (name.Length == 0) return "";

            int slash = name.LastIndexOfAny(new[] { '\\', '/' });
            if (slash >= 0) name = name.Substring(slash + 1);

            name = name.Trim();
            if (name.Length == 0 || name == "." || name == "..") return "";
            if (name.IndexOfAny(new[] { ':', '*', '?', '"', '<', '>', '|' }) >= 0) return "";
            if (!name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)) return "";

            return name;
        }

        /// <summary>
        /// Адрес прослушивания прокси: пусто или мусор — 127.0.0.1.
        ///
        /// Принимаем IP-литерал (в том числе 0.0.0.0 и ::) и localhost:
        /// TcpListener умеет слушать только адрес, а не имя, поэтому имя
        /// резолвить в настройках нельзя. Скобки IPv6 [::1] снимаем.
        /// </summary>
        public static string NormalizeHost(string value)
        {
            string host = (value ?? "").Trim();
            if (host.Length == 0) return "127.0.0.1";

            if (host.Length > 2 && host[0] == '[' && host[host.Length - 1] == ']')
                host = host.Substring(1, host.Length - 2);

            if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
                return "127.0.0.1";

            IPAddress parsed;
            if (!IPAddress.TryParse(host, out parsed)) return "127.0.0.1";

            return parsed.ToString();
        }

        /// <summary>Адрес, по которому локальный клиент дотягивается до прокси.</summary>
        public static string ProxyClientHost(string host)
        {
            string value = NormalizeHost(host);
            if (value == "0.0.0.0") return "127.0.0.1";
            if (value == "::") return "::1";
            return value;
        }

        /// <summary>
        /// 16 случайных байт в hex = 32 символа. Ровно столько требует MTProto-прокси.
        /// Префикс dd хранится отдельно, в ссылке tg://proxy.
        /// </summary>
        public static string NewSecret()
        {
            byte[] bytes = new byte[16];
            using (System.Security.Cryptography.RandomNumberGenerator rng =
                   System.Security.Cryptography.RandomNumberGenerator.Create())
            {
                rng.GetBytes(bytes);
            }
            StringBuilder sb = new StringBuilder(32);
            foreach (byte b in bytes) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        /// <summary>Оставляет только hex, приводит к нижнему регистру, обрезает/дополняет до 32.</summary>
        public static string NormalizeSecret(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";

            string v = value.Trim();
            if (v.StartsWith("dd", StringComparison.OrdinalIgnoreCase) && v.Length > 32)
                v = v.Substring(2);

            StringBuilder sb = new StringBuilder(32);
            foreach (char c in v)
            {
                if (sb.Length >= 32) break;
                if ((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')) sb.Append(c);
                else if (c >= 'A' && c <= 'F') sb.Append((char)(c + 32));
            }
            if (sb.Length != 32) return "";
            return sb.ToString();
        }

        /// <summary>Ссылка для Telegram. Всегда dd-префикс: обычная обфускация без Fake-TLS.</summary>
        public string BuildProxyLink(int? listeningPort = null)
        {
            string host = ProxyClientHost(ProxyHost);
            return "tg://proxy?server=" + host + "&port=" + (listeningPort ?? ProxyPort).ToString(CultureInfo.InvariantCulture) +
                   "&secret=dd" + ProxySecret;
        }

        /// <summary>
        /// Приводит список своих доменов к виду, пригодному для DNS и TLS.
        ///
        /// Возвращает только валидные домены в нижнем регистре, без дублей,
        /// в ИСХОДНОМ порядке: порядок — это порядок попыток, и человек,
        /// поставивший запасной домен вторым, ждёт именно этого.
        ///
        /// Зачем отдельная функция: то же правило нужно и при загрузке файла,
        /// и в Normalize(), и в CfProxyPool (домены могут прийти не из
        /// настроек). Одна реализация — один набор правил, иначе «в настройках
        /// нормально, а в пул уходит мусор».
        ///
        /// null и пустой список — нормальный вход: «своих доменов нет»,
        /// пул продолжает работать на публичном списке.
        /// </summary>
        public static List<string> NormalizeDomains(IEnumerable<string> raw)
        {
            List<string> result = new List<string>();
            if (raw == null) return result;

            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (string item in raw)
            {
                string domain = NormalizeDomain(item);
                if (domain.Length == 0) continue;
                if (!seen.Add(domain)) continue;

                result.Add(domain);
            }

            return result;
        }

        /// <summary>
        /// Один домен в нормальном виде или пустая строка, если это не домен.
        ///
        /// Правила взяты не из головы, а из того, что реально ломает запрос:
        ///   * заглавные буквы — DNS их не различает, но кэш пула и сравнение
        ///     «свой или чужой» регистрозависимы, и `Kws2.Example.COM`
        ///     перестал бы считаться тем же доменом;
        ///   * пробелы и переводы строк — человек копирует имя из панели
        ///     Cloudflare, и хвост приезжает вместе с ним;
        ///   * кириллица — это не «домен по-русски», а IDN, который в DNS
        ///     живёт в punycode; такое имя не разрешится, а виноватым будет
        ///     выглядеть обход;
        ///   * имя без точки — не домен, A-запись для него не создать.
        /// </summary>
        private static string NormalizeDomain(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";

            string domain = raw.Trim().ToLowerInvariant();

            // 253 — предел DNS в текстовом виде; 4 — минимально осмысленное
            // «a.bc». Короче — это не домен, длиннее — заведомо мусор.
            if (domain.Length < 4 || domain.Length > 253) return "";

            if (domain.IndexOf('.') < 0) return "";

            // Только [a-z0-9.-]. Заодно отсекает пробелы внутри, «/»,
            // «:» (порт пишут вместе с именем) и прочий мусор из буфера.
            foreach (char c in domain)
            {
                bool ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '.' || c == '-';
                if (!ok) return "";
            }

            if (domain[0] == '.' || domain[0] == '-') return "";
            if (domain[domain.Length - 1] == '.' || domain[domain.Length - 1] == '-') return "";

            // Метки проверяем отдельно: «bad-.com» и «a..b.com» проходят
            // проверки выше (домен не начинается и не кончается на дефис),
            // но в DNS таких имён нет — 63 символа на метку, без пустых
            // меток и без дефиса на краю. Такое имя не «не работает»,
            // его нельзя создать в Cloudflare вовсе.
            foreach (string label in domain.Split('.'))
            {
                if (label.Length == 0 || label.Length > 63) return "";
                if (label[0] == '-' || label[label.Length - 1] == '-') return "";
            }

            return domain;
        }

        private static string OneOf(string value, params string[] allowed)
        {
            if (!string.IsNullOrEmpty(value))
            {
                string v = value.Trim().ToLowerInvariant();
                foreach (string a in allowed)
                    if (string.Equals(a, v, StringComparison.Ordinal)) return a;
            }
            return allowed.Length > 0 ? allowed[0] : "";
        }
    }
}
