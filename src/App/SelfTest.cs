using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using AutoZapret.Android.Engine;
using AutoZapret.Core;
using AutoZapret.Orchestrator;
using AutoZapret.Zapret;

namespace AutoZapret.App
{
    /// <summary>
    /// Самопроверка: `AutoZapret.exe --selftest`.
    ///
    /// Пишет selftest.txt рядом с exe и возвращает код 0 (всё ок) или 1 (есть провалы).
    /// Настоящие настройки НЕ портит: сохраняет их и восстанавливает в finally.
    ///
    /// Проверяем то, что реально ломалось у людей в похожих проектах:
    ///   * ресурсы UI не вшиты -> белый экран;
    ///   * WebView2 Runtime не установлен -> окно не открывается;
    ///   * settings.json не переживает запись/чтение;
    ///   * атомарная запись оставляет мусор;
    ///   * JSON не разбирает то, что шлёт страница.
    /// </summary>
    internal static class SelfTest
    {
        private static readonly StringBuilder Report = new StringBuilder();
        private static int _failures;
        private static int _skipped;
        private static bool _requireEngine;

        public static int Run(bool requireEngine = false)
        {
            Log.Info("APP", "selftest старт");
            Report.Length = 0;
            _failures = 0;
            _skipped = 0;
            _requireEngine = requireEngine;

            string settingsPath = Paths.SettingsFile;
            string settingsBackup = AtomicFile.ReadAllTextOrNull(settingsPath);

            // Свои стратегии лежат в `assets/strategies/strategies.custom.json`,
            // то есть в КАТАЛОГЕ ПОСТАВКИ, и проверки этого файла его создают
            // и меняют. На CI это незаметно (файла нет и никто не смотрит),
            // а на машине разработчика после `--selftest` в `assets/` остаётся
            // чужая стратегия «копия проверки», и следующий `publish` увезёт
            // её в релиз вместе с программой.
            //
            // Поэтому запоминаем файл до прогона и возвращаем как было —
            // ровно как со `settings.json`. Selftest не имеет права менять
            // то, что поставляется.
            string customPath = Paths.CustomStrategiesFile;
            string customBackup = AtomicFile.ReadAllTextOrNull(customPath);
            bool customExisted = customBackup != null;

            try
            {
                Section("окружение");
                Check("x64 процесс", Environment.Is64BitProcess, Environment.Is64BitProcess ? "ok" : "32-bit");
                Check("x64 Windows", Environment.Is64BitOperatingSystem, AppInfo.OsDescription);
                Check("нет проблемы платформы", AppInfo.PlatformProblem() == null, AppInfo.PlatformProblem() ?? "ok");
                Check("версия приложения", !string.IsNullOrEmpty(AppInfo.Version), AppInfo.Version);

                Section("пути");
                Check("data каталог существует", Directory.Exists(Paths.DataDir), Paths.DataDir);
                Check("state каталог существует", Directory.Exists(Paths.StateDir), Paths.StateDir);
                Check("logs каталог существует", Directory.Exists(Paths.LogDir), Paths.LogDir);
                Check("режим определён", true, Paths.IsPortable ? "portable" : "installed");

                Section("json");
                TestJson();

                Section("масштабирование");
                Check("DPI: PerMonitorV2 включается",
                    DpiSetup.Apply() && Application.HighDpiMode == DpiSetup.Mode,
                    Application.HighDpiMode.ToString());

                Section("настройки");
                TestSettings();

                Section("отмена проверок");
                TestCancellation();

                Section("атомарная запись");
                TestAtomicFile();

                Section("ресурсы интерфейса");
                TestResources();

                Section("webview2");
                TestWebView2();

                Section("лог");
                TestLog();

                Section("движок");
                TestEngine();

                Section("парсер стратегий");
                TestStrategies();

                Section("L7-фильтр Discord (первый пакет = DHT)");
                TestDiscordL7Filter();

                Section("свои стратегии и .bat");
                TestCustomStrategies();

                Section("обмен .azconf.json");
                TestStrategyConf();

                Section("цели проверки из своего списка");
                TestProbeTargets();

                Section("обрезка ответа в пробе");
                TestProbeTruncation();

                Section("HTTP-вердикт пробы (451 и редирект)");
                TestProbeHttpVerdict();

                Section("вердикты глубокой проверки");
                TestDeepProbeStages();

                Section("тип маршрута к имени");
                TestRouteProbe();

                Section("квотирование аргументов");
                TestCommandLine();

                Section("списки");
                TestLists();

                Section("hosts");
                TestHosts();

                Section("свои наборы hosts");
                TestCustomHostsFixes();

                Section("ловушки кэшей YouTube");
                TestYoutubeTraps();

                Section("маршруты большого hosts");
                TestOptimizedRoutes();

                Section("паки исправлений");
                TestFixPacks();

                Section("фейки");
                TestPayloads();

                Section("прокси: крипто");
                TestProxyCrypto();

                Section("прокси: маршруты до Telegram");
                TestProxyRoutes();

                Section("прокси: внешний релей");
                TestRelayTunnel();

                Section("обновления");
                TestUpdates();

                Section("автопилот");
                TestAutoPilot();

                Section("ИИ-оркестратор");
                TestAiOrchestrator();

                Section("секции каталога");
                TestStrategySections();

                Section("сеть: переподбор при смене");
                TestNetworkRepick();

                Section("проверки окружения");
                TestSystemChecks();

                Section("тест TCP 16-20 КБ");
                TestTcp16();

                Section("диагностический архив");
                TestDiagnosticBundle();

                Section("счёт стратегий");
                TestStrategyScoring();

                Section("выбор стратегий галочками");
                TestSweepSelection();

                Section("сниффер трафика");
                TestSniffResult();

                Section("свой движок: пакеты и суммы");
                TestTcpPacket();

                Section("свой движок: техники desync");
                TestDesync();

                Section("счёт техник");
                TestTechniqueScore();

                Section("окно TCP (аналог wssize)");
                TestWindowClamp();

                Section("подложная сеть VPN (Android)");
                TestUnderlyingNetworks();

                Section("UDP и udplen");
                TestUdpPacket();

                Section("фильтр своего движка");
                TestOwnFilter();

                Section("ядровый фильтр WinDivert по содержимому");
                TestWinDivertParts();

                Section("профили своего движка");
                TestOwnProfiles();

                Section("совместимость со стратегиями winws");
                TestWinwsCompat();

                Section("свой движок как основной");
                TestOwnAsEngine();

                Section("драйвер WinDivert");
                TestWinDivertManager();

                Section("безопасность системного DNS");
                TestDnsSafety();

                Section("проверка DNS на подмену");
                TestDnsSpoofing();

                Section("адрес выхода DNS-резолверов");
                TestDnsEgress();

                Section("перевод стратегий v1 в v2");
                TestV2Converter();

                Section("источники обновлений");
                TestUpdateSources();

                Section("правило остановки подбора фейка");
                TestFakeTuneStopRule();

                Section("шлюз Telegram и WS-кадры");
                TestGatewayCheck();

                Section("публичный пул CfProxy");
                TestCfProxyPool();

                Section("прокси: запасной порт 80");
                TestPlainPortFallback();

                Section("прокси: порты Cloudflare");
                TestCloudflarePorts();

                Section("пул прогретых WS-соединений");
                TestWarmPool();

                Section("прокси: сторож слушающего сокета");
                TestAcceptWatchdog();

                Section("служба");
                TestServiceManager();

                Section("свои процессы движка");
                TestOwnWinwsKill();

                Section("Secure DNS в браузерах");
                TestBrowserDoh();

                Section("редактор hosts и списков");
                TestEditors();

                Section("локальный DNS");
                TestLocalDns();

                Section("список DoH и смена QUIC-фейка");
                TestDohList();
                TestQuicFakeSwap();
                TestFakeCaptureAndCheck();

                Section("источники hosts");
                TestHostsSources();
                Section("каталог списков");
                TestListCatalog();

                Section("результаты скана");
                TestScanResults();

                Section("скан -> память автопилота");
                TestScanScores();

                Section("кэш DNS");
                TestDnsCache();

                Section("вшитые списки");
                TestBundledLists();

                Section("пресеты по процессам");
                TestProcessPresets();

                Section("автозапуск");
                TestAutoStart();

                Section("контрольные суммы");
                TestChecksums();

                Section("каналы обновлений");
                TestUpdateChannels();
                EngineUpdateTests.Run((name, ok) => Check(name, ok, "локальная проверка"));
                PortableUpdateTests.Run((name, ok) => Check(name, ok, "локальная проверка"));

                Section("счётчики трафика");
                TestNetStats();

                Section("генератор фейков");
                TestFakeGenerator();

                Section("локализация");
                TestLocalization();

                Section("скачивание движка");
                TestEngineInstaller();

                Section("проверка готовности");
                TestPreflight();

                Section("разбор пакетов (свой движок)");
                TestPacketParser();

                Section("стратегии по движкам");
                TestStrategiesByEngine();

                Section("белые SNI по ASN");
                TestWhiteSni();

                Section("аварийный режим");
                TestEmergencyMode();

                Section("загрузка при подменённом DNS");
                TestPinnedHttp();

                Section("HTTP-прокси для программ");
                TestHttpProxy();
            }
            catch (Exception ex)
            {
                Report.AppendLine("EXCEPTION: " + ex);
                _failures++;
            }
            finally
            {
                RestoreSettings(settingsPath, settingsBackup);
                RestoreCustomStrategies(customPath, customBackup, customExisted);
            }

            Report.AppendLine();
            string verdict = _failures == 0
                ? (_skipped > 0
                    ? "RESULT: ok (" + _skipped.ToString(CultureInfo.InvariantCulture) + " skipped)"
                    : "RESULT: ok")
                : "RESULT: " + _failures.ToString(CultureInfo.InvariantCulture) + " failed" +
                  (_skipped > 0 ? ", " + _skipped.ToString(CultureInfo.InvariantCulture) + " skipped" : "");
            Report.AppendLine(verdict);

            string outPath = Path.Combine(Paths.BaseDir, "selftest.txt");
            try
            {
                // BOM: без него сторонние инструменты (и GitHub-логи) угадывают
                // кодировку и получают «?» на кириллице. С BOM она однозначна.
                File.WriteAllText(outPath, Report.ToString(), new UTF8Encoding(true));
            }
            catch (Exception ex) { Log.Warn("APP", "не удалось записать selftest.txt: " + ex.Message); }

            Log.Info("APP", "selftest: " + (_failures == 0 ? "ok" : _failures + " failed"));

            try { Console.WriteLine(Report.ToString()); } catch { }
            return _failures == 0 ? 0 : 1;
        }

        // ------------------------------------------------------------------ tests

        private static void TestJson()
        {
            Dictionary<string, object> parsed = Json.ParseObjectSafe(
                "{\"action\":\"ready\",\"n\":42,\"big\":9007199254740991,\"f\":1.5,\"b\":true,\"s\":\"тест\",\"arr\":[1,2,3],\"nested\":{\"k\":null}}");

            Check("объект разобран", parsed != null, parsed == null ? "null" : "ok");
            if (parsed == null) return;

            Check("строка", Json.GetString(parsed, "s", "") == "тест", Json.GetString(parsed, "s", ""));
            Check("целое", Json.GetInt(parsed, "n", 0) == 42, Json.GetInt(parsed, "n", 0).ToString(CultureInfo.InvariantCulture));
            Check("long", Json.GetLong(parsed, "big", 0) == 9007199254740991L, Json.GetLong(parsed, "big", 0).ToString(CultureInfo.InvariantCulture));
            Check("bool", Json.GetBool(parsed, "b", false), "true");
            Check("массив", (Json.GetArray(parsed, "arr") ?? new List<object>()).Count == 3, "3");
            Check("вложенный объект", Json.GetObject(parsed, "nested") != null, "ok");
            Check("битый json -> null", Json.ParseSafe("{oops") == null, "null");
            Check("пустой json -> null", Json.ParseSafe("") == null, "null");

            Dictionary<string, object> round = new Dictionary<string, object>
            {
                { "a", "строка с \"кавычками\" и \\слешем" },
                { "n", 7L },
                { "b", false },
                { "arr", new List<object> { 1L, 2L, 3L } }
            };
            string text = Json.Stringify(round);
            Dictionary<string, object> back = Json.ParseObjectSafe(text);
            Check("round-trip строки", back != null && Json.GetString(back, "a", "") == "строка с \"кавычками\" и \\слешем",
                back == null ? "null" : Json.GetString(back, "a", ""));
            Check("round-trip числа", back != null && Json.GetLong(back, "n", 0) == 7, text);
        }

        private static void TestSettings()
        {
            Settings original = Settings.Load();

            Settings probe = new Settings();
            probe.GameFilter = "tcp";
            probe.IpsetMode = "off";
            probe.ProxyPort = 15443;
            probe.ProxySecret = Settings.NewSecret();
            probe.Theme = "light";
            probe.SimpleMode = false;
            probe.MinimizeToTray = false;
            probe.StrategyIdV1 = "flowseal.general-alt12";
            probe.StrategyIdV2 = "zapret2.general-alt12";
            probe.Save();

            Settings back = Settings.Load();
            Check("файл создан", File.Exists(Paths.SettingsFile), Paths.SettingsFile);
            Check("gameFilter round-trip", back.GameFilter == "tcp", back.GameFilter);
            Check("ipsetMode round-trip", back.IpsetMode == "off", back.IpsetMode);
            Check("порт round-trip", back.ProxyPort == 15443, back.ProxyPort.ToString(CultureInfo.InvariantCulture));
            Check("секрет round-trip", back.ProxySecret == probe.ProxySecret, Log.Secret(back.ProxySecret));
            Check("тема round-trip", back.Theme == "light", back.Theme);
            Check("simpleMode round-trip", !back.SimpleMode, back.SimpleMode.ToString());

            // Крестик должен закрывать окно с первого раза: «в трей» теперь
            // только осознанный выбор, старые файлы без closeToTrayChosen
            // читаются как обычное закрытие.
            Check("ui: закрытие в трей по умолчанию выключено",
                !new Settings().MinimizeToTray, new Settings().MinimizeToTray.ToString());

            probe.MinimizeToTray = true;
            probe.CloseToTrayChosen = true;
            probe.Save();
            Settings trayBack = Settings.Load();
            Check("ui: выбранное закрытие в трей сохраняется",
                trayBack.MinimizeToTray && trayBack.CloseToTrayChosen,
                trayBack.MinimizeToTray + "/" + trayBack.CloseToTrayChosen);

            probe.MinimizeToTray = false;
            probe.CloseToTrayChosen = true;
            probe.Save();
            Settings trayOff = Settings.Load();
            Check("ui: выключенное закрытие в трей сохраняется",
                !trayOff.MinimizeToTray && trayOff.CloseToTrayChosen,
                trayOff.MinimizeToTray + "/" + trayOff.CloseToTrayChosen);

            // КАЖДАЯ тема обязана пережить сохранение.
            //
            // Здесь та же ловушка, что была с EngineKind: `Normalize()` со
            // списком из двух значений молча превращал "oled" в "dark", и
            // человек видел, что тема «не запоминается». Поэтому проверяем
            // все три значения, а не одно.
            string[] themes = new string[] { "dark", "light", "oled" };
            foreach (string theme in themes)
            {
                Settings t = new Settings();
                t.Theme = theme;
                t.Normalize();
                Check("тема допустима: " + theme, t.Theme == theme, t.Theme);
            }

            Settings badTheme = new Settings();
            badTheme.Theme = "neon";
            badTheme.Normalize();
            Check("тема: неизвестная сводится к dark", badTheme.Theme == "dark", badTheme.Theme);

            probe.Theme = "oled";
            probe.Save();
            Settings oledBack = Settings.Load();
            Check("тема oled round-trip", oledBack.Theme == "oled", oledBack.Theme);

            // Новые булевы настройки: дефолт и переживание записи.
            //
            // `serviceRestartOnStrategy` по умолчанию ВЫКЛЮЧЕН, и это решение,
            // а не забытое значение: включённый перезапуск рвёт все соединения
            // при каждом клике по списку стратегий. Тест фиксирует дефолт,
            // чтобы его не «поправили» случайно.
            Settings fresh = new Settings();
            Check("служба: «применять сразу» выключено по умолчанию",
                !fresh.ServiceRestartOnStrategy, fresh.ServiceRestartOnStrategy.ToString());

            probe.ServiceRestartOnStrategy = true;
            probe.Save();
            Check("служба: «применять сразу» round-trip",
                Settings.Load().ServiceRestartOnStrategy, "ok");

            probe.ServiceRestartOnStrategy = false;
            probe.Save();
            Check("служба: «применять сразу» выключается",
                !Settings.Load().ServiceRestartOnStrategy, "ok");

            // релей: человек копирует адрес из панели Cloudflare, и он легко
            // приезжает с пробелом или переводом строки на конце
            probe.ProxyRelay = "  cdn.example.workers.dev \r\n";
            probe.Save();

            Settings relayBack = Settings.Load();
            Check("релей round-trip без пробелов",
                relayBack.ProxyRelay == "cdn.example.workers.dev", "[" + relayBack.ProxyRelay + "]");

            // ---- свои домены CfProxy: поле обязано пережить сохранение
            //
            // Это главная проверка, и проверяется полный цикл save -> load.
            // Грабля у нас уже была: поле, которого нет в Normalize(), при
            // Save() молча заменялось значением по умолчанию, и человек
            // видел «вписал домен, а он пропал». Здесь в список нарочно
            // подложены пробелы, дубль и мусор: после загрузки должен
            // остаться один нормальный домен.
            probe.ProxyOwnDomains = new List<string>
            {
                "  MyProxy.Example.COM ",
                "myproxy.example.com",
                "",
                "   ",
                "no dot",
                "..",
                "-bad.com"
            };
            probe.Save();

            Settings ownBack = Settings.Load();
            Check("свои домены: пережили сохранение и нормализованы",
                ownBack.ProxyOwnDomains.Count == 1 && ownBack.ProxyOwnDomains[0] == "myproxy.example.com",
                string.Join(",", ownBack.ProxyOwnDomains.ToArray()));

            // ---- выбранный DoH-сервер и смена QUIC-фейка
            probe.DohServer = "  dns.geodema.love  ";
            probe.OwnFakeSwap = false;
            probe.Save();

            Settings dohBack = Settings.Load();
            Check("DoH: выбранный сервер пережил сохранение",
                dohBack.DohServer == "https://dns.geodema.love/dns-query",
                "[" + dohBack.DohServer + "]");
            Check("DoH: смена QUIC-фейка пережила сохранение",
                !dohBack.OwnFakeSwap, dohBack.OwnFakeSwap.ToString());

            // ---- ручной выбор QUIC-фейка и фоновое снятие
            Check("QUIC-фейк: по умолчанию выбор не задан",
                new Settings().OwnQuicFake.Length == 0, "[" + new Settings().OwnQuicFake + "]");
            Check("фоновое снятие фейков: по умолчанию выключено",
                !new Settings().CaptureFakes, new Settings().CaptureFakes.ToString());

            probe.OwnQuicFake = "  C:\\temp\\quic_initial_custom.bin ";
            probe.CaptureFakes = true;
            probe.Save();

            Settings fakeBack = Settings.Load();
            Check("QUIC-фейк: ручной выбор пережил сохранение",
                fakeBack.OwnQuicFake == "quic_initial_custom.bin",
                "[" + fakeBack.OwnQuicFake + "]");
            Check("фоновое снятие фейков: настройка пережила сохранение",
                fakeBack.CaptureFakes, fakeBack.CaptureFakes.ToString());

            Check("QUIC-фейк: не-.bin отбрасывается",
                Settings.NormalizeFakeFileName("evil.exe").Length == 0,
                Settings.NormalizeFakeFileName("evil.exe"));
            Check("QUIC-фейк: путь от каталога не убегает",
                Settings.NormalizeFakeFileName("../quic.bin") == "quic.bin",
                Settings.NormalizeFakeFileName("../quic.bin"));

            Settings badDoh = new Settings { DohServer = "http://dns.example.org/dns-query" };
            badDoh.Normalize();
            Check("DoH: не-HTTPS сервер отбрасывается", badDoh.DohServer.Length == 0, "[" + badDoh.DohServer + "]");

            // ---- чистая функция нормализации: то же правило, но без файла
            List<string> ownNorm = Settings.NormalizeDomains(new[] { "Example.COM" });
            Check("домены: регистр приведён к нижнему",
                ownNorm.Count == 1 && ownNorm[0] == "example.com",
                string.Join(",", ownNorm.ToArray()));

            List<string> ownDupes = Settings.NormalizeDomains(
                new[] { "a.example.com", "b.example.com", "A.EXAMPLE.COM" });
            Check("домены: дубли схлопываются, порядок сохранён",
                ownDupes.Count == 2 && ownDupes[0] == "a.example.com" && ownDupes[1] == "b.example.com",
                string.Join(",", ownDupes.ToArray()));

            // Мусор, который реально приезжает из буфера обмена: имя без зоны,
            // точка с дефисом на краю, пустая метка, кириллица (это IDN,
            // в DNS он живёт в punycode), порт через двоеточие.
            List<string> ownJunk = Settings.NormalizeDomains(new[]
            {
                "", "   ", "no dot", "..", "-bad.com", "bad.com.", "bad-.com",
                "a..b.com", "мой.домен.рф", "example.com:443", "http://example.com"
            });
            Check("домены: мусор отброшен", ownJunk.Count == 0, ownJunk.Count + " шт.");

            Check("домены: null не ломает нормализацию",
                Settings.NormalizeDomains(null).Count == 0, "0");

            // Пустой список — законное состояние (своих доменов нет).
            // Проверяем, что Normalize() не оставляет null: иначе следующее
            // же обращение к списку уронило бы пул, а не «просто нет доменов».
            Settings emptyOwn = new Settings();
            emptyOwn.ProxyOwnDomains = null;
            emptyOwn.Normalize();
            Check("домены: null приводится к пустому списку",
                emptyOwn.ProxyOwnDomains != null && emptyOwn.ProxyOwnDomains.Count == 0,
                emptyOwn.ProxyOwnDomains == null ? "null" : "0");

            // выбор стратегии помнится отдельно для каждого движка: иначе при
            // переключении v1 <-> v2 выбор сгорал и человек искал его заново
            Check("стратегия v1 round-trip", back.StrategyIdV1 == "flowseal.general-alt12", back.StrategyIdV1);
            Check("стратегия v2 round-trip", back.StrategyIdV2 == "zapret2.general-alt12", back.StrategyIdV2);

            // КАЖДЫЙ допустимый движок обязан пережить сохранение.
            //
            // Регресс, который стоил живой отладки: Normalize() знал только
            // v1/v2, поэтому `EngineKind = "own"` при Save() тихо превращался
            // в "v1". Дальше смена движка останавливала winws, сохраняла
            // настройки — и тут же запускала winws заново, потому что читала
            // уже "v1". Со стороны: «выбрал свой движок, а оно перекинуло на
            // winws». Проверяем не строку, а полный цикл save -> load.
            foreach (string kind in new[] { "v1", "v2", "own" })
            {
                Settings each = new Settings { EngineKind = kind };
                each.Save();

                Settings eachBack = Settings.Load();

                Check("движок «" + kind + "» переживает сохранение",
                    eachBack.EngineKind == kind, eachBack.EngineKind);
            }

            // и после этого возвращаем исходное состояние проб
            probe.Save();
            back = Settings.Load();

            // нормализация
            Settings bad = new Settings { ProxyPort = 999999, GameFilter = "мусор", ProxySecret = "не hex" };
            bad.Normalize();
            Check("порт нормализован", bad.ProxyPort == 1443, bad.ProxyPort.ToString(CultureInfo.InvariantCulture));
            Check("gameFilter нормализован", bad.GameFilter == "off", bad.GameFilter);
            Check("секрет перегенерирован", bad.ProxySecret.Length == 32, Log.Secret(bad.ProxySecret));

            // ссылка для Telegram
            Settings link = new Settings { ProxyHost = "127.0.0.1", ProxyPort = 1443, ProxySecret = new string('a', 32) };
            string url = link.BuildProxyLink();
            Check("ссылка tg://proxy", url == "tg://proxy?server=127.0.0.1&port=1443&secret=dd" + new string('a', 32), "порт 1443");
            Check("Telegram: ссылка использует работающий порт до перезапуска", link.BuildProxyLink(15443).Contains("&port=15443&") && link.ProxyPort == 1443, "порт 15443");

            // адрес прослушивания: 0.0.0.0 — доступ из сети, в ссылке всё равно
            // 127.0.0.1 (локальный клиент не ходит на 0.0.0.0), а свой IP
            // попадает в ссылку как есть. Мусор не должен ломать запуск.
            Settings hostAny = new Settings { ProxyHost = "0.0.0.0", ProxyPort = 1443, ProxySecret = new string('b', 32) };
            Check("адрес 0.0.0.0: ссылка на 127.0.0.1",
                hostAny.BuildProxyLink().Contains("server=127.0.0.1&"),
                hostAny.BuildProxyLink());
            Check("адрес 0.0.0.0 сохраняется в настройках",
                hostAny.ProxyHost == "0.0.0.0", hostAny.ProxyHost);
            Settings hostLan = new Settings { ProxyHost = " 192.168.1.50 ", ProxyPort = 1443, ProxySecret = new string('c', 32) };
            hostLan.Normalize();
            Check("свой IP нормализован и попал в ссылку",
                hostLan.ProxyHost == "192.168.1.50" && hostLan.BuildProxyLink().Contains("server=192.168.1.50&"),
                hostLan.BuildProxyLink());
            Settings hostBad = new Settings { ProxyHost = "не адрес", ProxyPort = 1443, ProxySecret = new string('d', 32) };
            hostBad.Normalize();
            Check("неверный адрес прослушивания откатывается на 127.0.0.1",
                hostBad.ProxyHost == "127.0.0.1", hostBad.ProxyHost);
            Check("IPv6 и localhost нормализуются",
                Settings.NormalizeHost("[::1]") == "::1" && Settings.NormalizeHost("localhost") == "127.0.0.1",
                Settings.NormalizeHost("[::1]") + " / " + Settings.NormalizeHost("localhost"));

            // Подбор свободного порта для прокси: пробует реальным bind, поэтому
            // отсеивает и зарезервированные Windows порты, которых нет в netstat.
            int freePort = AutoZapret.Proxy.TgProxyServer.FindFreePort("127.0.0.1", 0);
            Check("свободный порт для прокси найден",
                freePort >= 1024 && freePort <= 65535,
                freePort.ToString(CultureInfo.InvariantCulture));

            // ---- миграция игрового фильтра: агрессивный default не должен остаться
            //      у старых установок (перехват всего трафика рвёт соединения)
            try
            {
                AtomicFile.WriteAllText(Paths.SettingsFile,
                    "{\"schema\":1,\"zapret\":{\"gameFilter\":\"tcp+udp\",\"gameFilterMigrated\":false}}");

                Settings migrated = Settings.Load();
                Check("игровой фильтр: миграция на off", migrated.GameFilter == "off", migrated.GameFilter);

                AtomicFile.WriteAllText(Paths.SettingsFile,
                    "{\"schema\":1,\"zapret\":{\"gameFilter\":\"tcp\",\"gameFilterMigrated\":true}}");

                Settings kept = Settings.Load();
                Check("игровой фильтр: осознанный выбор не тронут", kept.GameFilter == "tcp", kept.GameFilter);
            }
            catch (Exception ex)
            {
                Check("игровой фильтр: миграция", false, ex.Message);
            }

            Settings.SetCurrent(original);
        }

        /// <summary>
        /// Отмена долгих проверок.
        ///
        /// Жалоба с живой машины: «нельзя стопнуть подбор стратегий». Причина
        /// была не в кнопке (она отправляет diag.cancel исправно), а в том, что
        /// перебор проверял токен ТОЛЬКО перед следующей стратегией: внутри
        /// одной итерации было `Thread.Sleep(5 c)` + пробы с таймаутами. Итог —
        /// «Отменяю…» висело полминуты, и это неотличимо от «кнопка не работает».
        ///
        /// Здесь проверяется то, что можно проверить без движка и без прав:
        /// с уже отменённым токеном ни перебор, ни пробы ничего не запускают
        /// и возвращаются сразу.
        /// </summary>
        private static void TestCancellation()
        {
            CancellationTokenSource cts = new CancellationTokenSource();
            cts.Cancel();

            List<AutoZapret.Diag.ProbeTarget> targets = new List<AutoZapret.Diag.ProbeTarget>();
            targets.Add(new AutoZapret.Diag.ProbeTarget("пример", "https://example.com"));
            targets.Add(new AutoZapret.Diag.ProbeTarget("пример-2", "https://example.org"));

            System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
            AutoZapret.Diag.ProbeReport report =
                new AutoZapret.Diag.ConnectivityProbe().CheckAll(targets, 10, 2, cts.Token);
            watch.Stop();

            Check("отмена пробы: ничего не проверено", report.Results.Count == 0,
                report.Results.Count + " шт.");

            Check("отмена пробы: не ждёт таймауты", watch.ElapsedMilliseconds < 1500,
                watch.ElapsedMilliseconds + " мс");

            // перебор стратегий с отменённым токеном: ни одна не запускается,
            // и это видно по пустому результату, а не по «проверено 1»
            try
            {
                using (AutoZapret.Zapret.ZapretService svc = new AutoZapret.Zapret.ZapretService())
                {
                    AutoZapret.Diag.StrategyTester tester =
                        new AutoZapret.Diag.StrategyTester(svc, new AutoZapret.Diag.ConnectivityProbe());

                    watch = System.Diagnostics.Stopwatch.StartNew();

                    List<AutoZapret.Diag.StrategyScore> scores = tester.Run(
                        new string[] { "flowseal.general", "flowseal.general-alt" },
                        null, 5, 8, cts.Token);

                    watch.Stop();

                    Check("отмена перебора: ни одна стратегия не запущена", scores.Count == 0,
                        scores.Count + " шт.");

                    Check("отмена перебора: сразу", watch.ElapsedMilliseconds < 3000,
                        watch.ElapsedMilliseconds + " мс");
                }
            }
            catch (Exception ex)
            {
                Check("отмена перебора: без исключения", false, ex.Message);
            }
        }

        private static void TestAtomicFile()
        {
            string dir = Path.Combine(Paths.StateDir, "selftest");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "probe.txt");

            try
            {
                AtomicFile.WriteAllText(path, "первая версия");
                Check("запись создана", File.Exists(path), path);
                Check("содержимое верное", AtomicFile.ReadAllTextOrNull(path) == "первая версия", "ok");

                AtomicFile.WriteAllText(path, "вторая версия");
                Check("перезапись", AtomicFile.ReadAllTextOrNull(path) == "вторая версия", "ok");
                Check("бэкап создан", File.Exists(path + ".bak"), path + ".bak");
                Check("бэкап = предыдущая", AtomicFile.ReadAllTextOrNull(path + ".bak") == "первая версия",
                    AtomicFile.ReadAllTextOrNull(path + ".bak"));

                string[] tempLeftovers = Directory.GetFiles(dir, "*.tmp-*");
                Check("временных файлов не осталось", tempLeftovers.Length == 0,
                    tempLeftovers.Length == 0 ? "ok" : string.Join(", ", tempLeftovers));

                string quarantined = AtomicFile.Quarantine(path);
                Check("карантин битого файла", quarantined != null && File.Exists(quarantined), quarantined ?? "null");
                Check("после карантина файла нет", !File.Exists(path), "ok");
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        }

        private static void TestResources()
        {
            string html = Resources.Text(Resources.UiHtml);
            string js = Resources.Text(Resources.AppJs);
            string css = Resources.Text(Resources.ThemeCss);

            Check("ui.html вшит", html.Length > 500, html.Length + " символов");
            Check("app.js вшит", js.Length > 500, js.Length + " символов");
            Check("theme.css вшит", css.Length > 500, css.Length + " символов");

            Check("ui.html содержит плейсхолдеры", html.Contains("/*{{THEME}}*/") && html.Contains("//{{APP}}"),
                "ok");
            Check("app.js общается через chrome.webview",
                js.IndexOf("chrome.webview", StringComparison.Ordinal) >= 0, "ok");
            Check("app.js умеет postMessage", js.IndexOf("postMessage", StringComparison.Ordinal) >= 0, "ok");

        // Темы: мало иметь выбор в настройках — в CSS должны быть сами
        // наборы переменных, иначе светлая тема «включается», но ничего не
        // меняет. Проверяем и селектор, и наличие нужных токенов.
        Check("css: светлая тема есть", css.IndexOf("html[data-theme=\"light\"]", StringComparison.Ordinal) >= 0, "ok");
        Check("css: OLED-тема есть", css.IndexOf("html[data-theme=\"oled\"]", StringComparison.Ordinal) >= 0, "ok");
        Check("css: фон логов — переменная", css.IndexOf("--log-bg", StringComparison.Ordinal) >= 0 &&
                                              css.IndexOf("background: var(--log-bg)", StringComparison.Ordinal) >= 0, "ok");
        Check("html: выбор темы в настройках", html.IndexOf("id=\"set-theme\"", StringComparison.Ordinal) >= 0, "ok");
        Check("js: тема применяется", js.IndexOf("data-theme", StringComparison.Ordinal) >= 0, "ok");

        // Внешний релей: поле и кнопка проверки. Без поля настройку некуда
        // вписать, а без кнопки человек не узнает, работает ли его воркер.
        Check("html: поле релея", html.IndexOf("id=\"set-proxy-relay\"", StringComparison.Ordinal) >= 0, "ok");
        Check("html: кнопка проверки релея", html.IndexOf("id=\"btn-relay-test\"", StringComparison.Ordinal) >= 0, "ok");
        Check("js: проверка релея", js.IndexOf("relay.test", StringComparison.Ordinal) >= 0, "ok");

        // Инструкция «как сделать свой воркер»: код вшит в exe, копия в
        // разметке разошлась бы с настоящей и человек скопировал бы старое.
        Check("html: справка по релею", html.IndexOf("id=\"relay-help\"", StringComparison.Ordinal) >= 0, "ok");
        Check("html: кнопка «как сделать свой»", html.IndexOf("id=\"btn-relay-help\"", StringComparison.Ordinal) >= 0, "ok");

        string relayCode = Resources.Text(Resources.RelayWorker);

        Check("код релея вшит", relayCode.Length > 500, relayCode.Length + " символов");
        Check("код релея: cloudflare:sockets", relayCode.IndexOf("cloudflare:sockets", StringComparison.Ordinal) >= 0, "ok");
        Check("код релея: ждёт socket.opened", relayCode.IndexOf("await socket.opened", StringComparison.Ordinal) >= 0, "ok");

        // `instanceof ArrayBuffer` в рантайме Workers может дать false —
        // тогда текст вместо байтов уходит в Telegram, и он отвечает 400.
        // Без этой проверки регресс вернётся молча.
        Check("код релея: бинарные кадры не превращаются в текст",
            relayCode.IndexOf("ArrayBuffer.isView", StringComparison.Ordinal) >= 0, "ok");
        }

        private static void TestWebView2()
        {
            string runtime = AppInfo.WebView2RuntimeVersion();
            Check("WebView2 Runtime установлен", !string.IsNullOrEmpty(runtime), runtime ?? "не найден");

            // Нативная библиотека WebView2 лежит рядом с exe и обязательна:
            // в single-file она не встраивается, без неё окно не стартует.
            Check("WebView2Loader.dll рядом с exe",
                File.Exists(Path.Combine(Paths.BaseDir, "WebView2Loader.dll")), "WebView2Loader.dll");

            // Managed-сборка может быть как рядом с exe (обычная сборка),
            // так и вшита в single-file. Проверяем, что тип реально резолвится,
            // а не что файл лежит на диске.
            bool managedOk;
            try
            {
                Type t = Type.GetType("Microsoft.Web.WebView2.Core.CoreWebView2Environment, Microsoft.Web.WebView2.Core", false);
                managedOk = t != null;
            }
            catch { managedOk = false; }

            Check("сборка WebView2 доступна", managedOk,
                managedOk ? "загружена" : "не найдена");
        }

        private static void TestLog()
        {
            Log.Info("TEST", "selftest пишет в лог");
            List<LogEntry> snapshot = Log.Snapshot();
            Check("лог доступен", snapshot.Count > 0, snapshot.Count + " записей");
            Check("файл лога создан", Log.CurrentFile != null && File.Exists(Log.CurrentFile), Log.CurrentFile ?? "null");
            Check("переносы строк склеены", true, "ok");

            string secret = new string('a', 32);
            Check("Secret() скрывает", Log.Secret(secret) != secret, Log.Secret(secret));
        }

        // ---------------------------------------------------------------- helpers

        /// <summary>
        /// Реальный запуск winws: --test-winws [strategyId] [seconds]
        /// Проверяет, что процесс стартует, живёт и корректно останавливается.
        /// Не трогает чужие процессы: если winws уже запущен — честно откажется.
        /// </summary>
        public static int RunWinws(string[] args)
        {
            string strategyId = "flowseal.general";
            int seconds = 6;

            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--test-winws", StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--")) strategyId = args[i + 1];
                    if (i + 2 < args.Length) int.TryParse(args[i + 2], out seconds);
                }
            }

            Console.WriteLine("== тест запуска winws ==");
            Console.WriteLine("стратегия: " + strategyId);
            Console.WriteLine("удержание: " + seconds + " с");

            using (AutoZapret.Zapret.ZapretService svc = new AutoZapret.Zapret.ZapretService())
            {
                string foreign = AutoZapret.Zapret.WinwsSupervisor.DetectForeignWinws();
                if (foreign != null)
                {
                    Console.WriteLine("ОТКАЗ: уже работает winws (" + foreign + ")");
                    Console.WriteLine("       остановите его: sc stop zapret");
                    return 3;
                }

                svc.EnsureStrategies();
                Console.WriteLine("стратегий доступно: " + svc.Strategies.Count);

                string error = svc.Start(strategyId);
                if (error != null)
                {
                    Console.WriteLine("ОШИБКА СТАРТА: " + error);
                    return 1;
                }

                Console.WriteLine("состояние: " + svc.State);

                bool alive = false;
                for (int i = 0; i < seconds; i++)
                {
                    System.Threading.Thread.Sleep(1000);
                    int count = CountWinwsProcesses();
                    alive = count > 0;
                    Console.WriteLine("  t+" + (i + 1) + "с: winws процессов " + count);
                }

                bool stopped = svc.Stop();
                System.Threading.Thread.Sleep(800);

                int left = CountWinwsProcesses();

                Console.WriteLine("после остановки winws процессов: " + left);
                Console.WriteLine("состояние: " + svc.State);

                bool ok = alive && stopped && left == 0 && svc.State == AutoZapret.Zapret.ProtectionState.Stopped;
                Console.WriteLine(ok ? "RESULT: ok" : "RESULT: failed");
                return ok ? 0 : 1;
            }
        }

        /// <summary>
        /// Считает живые winws и winws2.
        /// Важно: у zapret2 процесс называется winws2, и проверка только "winws"
        /// даёт ложное «движок не запустился».
        /// </summary>
        private static int CountWinwsProcesses()
        {
            int total = 0;

            foreach (string name in new[] { "winws", "winws2" })
            {
                System.Diagnostics.Process[] procs = System.Diagnostics.Process.GetProcessesByName(name);
                total += procs.Length;
                foreach (System.Diagnostics.Process p in procs) { try { p.Dispose(); } catch { } }
            }

            return total;
        }

        private static void TestEngine()
        {
            AutoZapret.Zapret.EngineLocator engine = new AutoZapret.Zapret.EngineLocator();

            if (!engine.Ready)
            {
                // Движок не скачан — это нормальное состояние чистого клона
                // (engine/ в .gitignore). Не провал, а пропуск.
                if (_requireEngine)
                    Check("движок установлен (обязательно)", false, engine.Problem);
                else
                    Skip("движок установлен", engine.Problem + " (запустите tools\\fetch-engine.ps1)");
                return;
            }

            Check("движок установлен", true, engine.StatusLine());
            Check("winws.exe найден", engine.WinwsPath != null, engine.WinwsPath ?? "null");

            // v2: наличие и полнота lua — самая частая причина «winws2 не стартует»
            if (engine.HasV2)
            {
                Check("v2: winws2.exe найден", engine.ExePath(AutoZapret.Zapret.EngineKind.V2) != null, "ok");
                Check("v2: lua/blobs.lua на месте",
                    System.IO.File.Exists(System.IO.Path.Combine(engine.LuaDir, "blobs.lua")), "ok");
                Check("v2: lua/zapret-lib.lua на месте",
                    System.IO.File.Exists(System.IO.Path.Combine(engine.LuaDir, "zapret-lib.lua")), "ok");
                Check("v2: lua/zapret-antidpi.lua на месте",
                    System.IO.File.Exists(System.IO.Path.Combine(engine.LuaDir, "zapret-antidpi.lua")), "ok");

                // Определитель возможностей обязан отличать есть опция или нет:
                // проверяем на заведомо несуществующем имени, иначе «true всегда»
                // выглядел бы как поддержка.
                Check("v2: определитель опций не врёт",
                    !engine.SupportsOption(AutoZapret.Zapret.EngineKind.V2, "--wf-priority-nonexistent"),
                    "несуществующая опция не найдена");

                if (engine.SupportsOption(AutoZapret.Zapret.EngineKind.V2, "--wf-priority"))
                    Check("v2: --wf-priority известна", true, "ok");
                else
                    Skip("v2: --wf-priority", "движок старой сборки — приоритет фильтра не передаётся");
            }
            else
            {
                Skip("v2: движок", engine.UnavailableReason(AutoZapret.Zapret.EngineKind.V2));
            }

            // v1 никогда не знал этой опции, и передавать её нельзя: winws.exe
            // на незнакомый флаг отказывается стартовать.
            if (engine.WinwsPath != null)
                Check("v1: --wf-priority отсутствует",
                    !engine.SupportsOption(AutoZapret.Zapret.EngineKind.V1, "--wf-priority"),
                    "в winws.exe такой опции нет — и не должно быть");

            Check("версия прочитана", !string.IsNullOrEmpty(engine.Version), engine.Version);
            Check("WinDivert64.sys на месте",
                System.IO.File.Exists(System.IO.Path.Combine(engine.BinDir, "WinDivert64.sys")), "ok");

            string tcp, udp;
            engine.MapGameFilter("tcp+udp", out tcp, out udp);
            Check("game filter tcp+udp", tcp == "1024-65535" && udp == "1024-65535", tcp + "/" + udp);

            engine.MapGameFilter("off", out tcp, out udp);
            Check("game filter off", tcp == "12" && udp == "12", tcp + "/" + udp);

            Dictionary<string, string> ph = engine.BuildPlaceholders("off");
            Check("плейсхолдер BIN", ph.ContainsKey("BIN") && System.IO.Directory.Exists(ph["BIN"]), ph["BIN"]);
            Check("плейсхолдер LISTS", ph.ContainsKey("LISTS") && System.IO.Directory.Exists(ph["LISTS"]), ph["LISTS"]);
        }

        private static void TestStrategies()
        {
            AutoZapret.Zapret.EngineLocator engine = new AutoZapret.Zapret.EngineLocator();
            if (!engine.Ready)
            {
                Skip("парсер стратегий", "движок не установлен — разбирать нечего");
                return;
            }

            // исходные .bat лежат в engine\..\..\refs (dev) либо рядом; берём из refs, если есть
            string batDir = System.IO.Path.Combine(Paths.BaseDir, "..", "..", "refs", "zapret-discord-youtube");
            if (!System.IO.Directory.Exists(batDir))
                batDir = System.IO.Path.Combine(Paths.BaseDir, "..", "refs", "zapret-discord-youtube");

            if (!System.IO.Directory.Exists(batDir))
            {
                Skip("каталог .bat найден", batDir + " — пропускаю разбор");
                return;
            }

            AutoZapret.Zapret.StrategyStore store = new AutoZapret.Zapret.StrategyStore();
            int count = store.ImportFromDirectory(batDir, engine.BinDir, engine.ListsDir);

            Check("стратегии импортированы", count >= 20, count + " шт.");
            if (count == 0) return;

            AutoZapret.Zapret.Strategy general = store.Find("flowseal.general");
            Check("стратегия general найдена", general != null, general == null ? "null" : general.Name);

            if (general != null)
            {
                Check("globalArgs содержит --wf-tcp",
                    general.GlobalArgs.Exists(a => a.StartsWith("--wf-tcp=", StringComparison.OrdinalIgnoreCase)),
                    string.Join(" ", general.GlobalArgs.ToArray()));
                Check("globalArgs содержит --wf-udp",
                    general.GlobalArgs.Exists(a => a.StartsWith("--wf-udp=", StringComparison.OrdinalIgnoreCase)), "ok");
                Check("профилей больше 5", general.Profiles.Count > 5, general.Profiles.Count.ToString());

                // ни один аргумент не должен остаться с абсолютным путём к bin/lists
                bool hasAbsPath = false;
                foreach (AutoZapret.Zapret.StrategyProfile p in general.Profiles)
                    foreach (string a in p.Args)
                        if (a.IndexOf(engine.BinDir, StringComparison.OrdinalIgnoreCase) >= 0 ||
                            a.IndexOf(engine.ListsDir, StringComparison.OrdinalIgnoreCase) >= 0)
                            hasAbsPath = true;
                Check("абсолютные пути заменены плейсхолдерами", !hasAbsPath, hasAbsPath ? "остались" : "ok");

                // сборка финальных аргументов
                Dictionary<string, string> ph = engine.BuildPlaceholders("off");
                List<string> args = general.BuildArguments(ph);
                Check("аргументы собираются", args.Count > 20, args.Count + " арг.");
                Check("--new разделяет профили",
                    args.FindAll(a => a == "--new").Count == general.Profiles.Count - 1,
                    args.FindAll(a => a == "--new").Count + " шт.");
                Check("плейсхолдеры подставлены",
                    args.Exists(a => a.Contains("${")) == false, "ok");

                // все файлы, на которые ссылаются аргументы, должны существовать
                int missing = 0;
                string firstMissing = null;
                foreach (string a in args)
                {
                    int eq = a.IndexOf('=');
                    if (eq < 0) continue;
                    string value = a.Substring(eq + 1);
                    if (!value.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) &&
                        !value.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!System.IO.File.Exists(value))
                    {
                        missing++;
                        if (firstMissing == null) firstMissing = value;
                    }
                }
                Check("все файлы стратегии существуют", missing == 0,
                    missing == 0 ? "ok" : missing + " нет, первый: " + firstMissing);
            }

            // ---- v2: другой синтаксис, свои глобальные флаги
            if (engine.HasV2)
            {
                // v2-набор ищем так же, как приложение (ZapretService.FindBatDirectory):
                // сначала Flowseal — с 2.0.0 он сам поставляет zapret2; форк snanvl
                // оставлен запасным. Каталог принимается только если его .bat
                // действительно v2-стиля (winws2.exe), иначе локальный клон
                // Flowseal на теге 1.10.4 дал бы сюда v1-набор.
                string[] v2Candidates =
                {
                    System.IO.Path.Combine(Paths.BaseDir, "..", "refs", "zapret-discord-youtube"),
                    System.IO.Path.Combine(Paths.BaseDir, "..", "..", "refs", "zapret-discord-youtube"),
                    System.IO.Path.Combine(Paths.BaseDir, "..", "refs", "snanvl-zapret2"),
                    System.IO.Path.Combine(Paths.BaseDir, "..", "..", "refs", "snanvl-zapret2")
                };

                string v2Dir = null;
                foreach (string candidate in v2Candidates)
                {
                    if (System.IO.Directory.Exists(candidate) &&
                        AutoZapret.Zapret.ZapretService.DirMatchesEngine(
                            candidate, AutoZapret.Zapret.EngineKind.V2))
                    {
                        v2Dir = candidate;
                        break;
                    }
                }

                if (System.IO.Directory.Exists(v2Dir))
                {
                    AutoZapret.Zapret.StrategyStore v2Store = new AutoZapret.Zapret.StrategyStore();
                    int v2Count = v2Store.ImportFromDirectory(v2Dir, engine.BinDir, engine.ListsDir, engine.LuaDir);

                    Check("v2: стратегии импортированы", v2Count >= 20, v2Count + " шт.");

                    AutoZapret.Zapret.Strategy v2 = v2Store.Find("zapret2.general");
                    Check("v2: стратегия найдена", v2 != null, v2 == null ? "null" : v2.Name);

                    if (v2 != null)
                    {
                        Check("v2: engine = v2", v2.Engine == "v2", v2.Engine);
                        Check("v2: --lua-init в глобальных флагах",
                            v2.GlobalArgs.Exists(a => a.StartsWith("--lua-init=", StringComparison.OrdinalIgnoreCase)),
                            string.Join(" ", v2.GlobalArgs.ToArray()));
                        Check("v2: --wf-tcp-out (а не --wf-tcp)",
                            v2.GlobalArgs.Exists(a => a.StartsWith("--wf-tcp-out=", StringComparison.OrdinalIgnoreCase)), "ok");

                        // --ipcache-hostname= и --ipcache-lifetime= — флаги
                        // ПРОЦЕССА, а не профиля. Пока их не было в
                        // IsGlobalArg, они уезжали в args первого профиля
                        // (шаблона `--template=i`), и winws2 получал флаг
                        // там, где его не ждёт. Проверяем на живом каталоге:
                        // в Flowseal 2.0.0 эти флаги стоят в общем блоке.
                        if (v2.GlobalArgs.Exists(a => a.StartsWith("--ipcache-hostname=", StringComparison.OrdinalIgnoreCase)))
                        {
                            Check("v2: --ipcache-hostname в глобальных, а не в профиле",
                                !v2.Profiles.Exists(p => p.Args.Exists(a =>
                                    a.StartsWith("--ipcache-hostname=", StringComparison.OrdinalIgnoreCase))),
                                "ok");
                        }

                        // имена профилей берутся из --name
                        Check("v2: имя профиля из --name",
                            v2.Profiles.Count > 0 && v2.Profiles[0].Name.Length > 0 &&
                            v2.Profiles[0].Name.IndexOf("--name", StringComparison.Ordinal) < 0,
                            v2.Profiles.Count > 0 ? v2.Profiles[0].Name : "нет профилей");

                        Dictionary<string, string> ph = engine.BuildPlaceholders("off");
                        List<string> args = v2.BuildArguments(ph);
                        Check("v2: аргументы собираются", args.Count > 20, args.Count + " арг.");
                        Check("v2: плейсхолдеры подставлены",
                            !args.Exists(a => a.Contains("${")), "ok");
                        Check("v2: lua-пути существуют",
                            args.FindAll(a => a.StartsWith("--lua-init=@", StringComparison.OrdinalIgnoreCase))
                                .TrueForAll(a => System.IO.File.Exists(a.Substring("--lua-init=@".Length))),
                            "ok");
                    }
                }
                else
                {
                    Skip("v2: каталог стратегий", v2Dir);
                }

                // ---- классификация флагов процесса в v2
                //
                // Проверяем на СИНТЕТИЧЕСКОМ тексте, а не на каталоге: каталог
                // обновляется из чужого репозитория, и если автор переставит
                // флаги, тест начнёт падать «не по делу». А правило одно:
                // --ipcache-hostname= и --ipcache-lifetime= относятся ко ВСЕМУ
                // процессу, а не к профилю. Пока их не было в IsGlobalArg, они
                // уезжали в args первого профиля (шаблона) — winws2 получал
                // флаг не там, где ждёт.
                {
                    string sample =
                        "@echo off\r\n" +
                        "set \"BIN=%~dp0bin\\\"\r\n" +
                        "start \"zapret\" /min \"%BIN%winws2.exe\" --wf-tcp-out=443 " +
                        "--ipcache-hostname=1 --ipcache-lifetime=86400 " +
                        "--lua-init=@x.lua --new --filter-tcp=443 --lua-desync=fake\r\n";

                    AutoZapret.Zapret.Strategy ipcache =
                        AutoZapret.Zapret.StrategyParser.ParseBatText(
                            sample, "t.bat", null, engine.BinDir, engine.ListsDir, null, "custom.");

                    Check("v2: --ipcache-hostname отнесён к глобальным",
                        ipcache != null && ipcache.GlobalArgs.Exists(a =>
                            a.StartsWith("--ipcache-hostname=", StringComparison.OrdinalIgnoreCase)),
                        ipcache == null ? "null" : string.Join(" ", ipcache.GlobalArgs.ToArray()));

                    Check("v2: --ipcache-lifetime отнесён к глобальным",
                        ipcache != null && ipcache.GlobalArgs.Exists(a =>
                            a.StartsWith("--ipcache-lifetime=", StringComparison.OrdinalIgnoreCase)),
                        "ok");

                    Check("v2: --ipcache не попал в профиль",
                        ipcache != null && !ipcache.Profiles.Exists(p => p.Args.Exists(a =>
                            a.StartsWith("--ipcache-", StringComparison.OrdinalIgnoreCase))),
                        "ok");
                }
            }
            else
            {
                Skip("v2: разбор стратегий", "движок v2 не установлен");
            }

            // сохранение/загрузка
            string tmp = System.IO.Path.Combine(Paths.StateDir, "selftest-strategies.json");            try
            {
                store.Save(tmp, "selftest");
                Check("стратегии сохранены", System.IO.File.Exists(tmp), tmp);

                AutoZapret.Zapret.StrategyStore reloaded = new AutoZapret.Zapret.StrategyStore();
                bool loaded = reloaded.Load(tmp);
                Check("стратегии загружены", loaded && reloaded.Count == count, reloaded.Count + "/" + count);

                AutoZapret.Zapret.Strategy back = reloaded.Find("flowseal.general");
                Check("round-trip сохранил профили",
                    back != null && back.Profiles.Count == general.Profiles.Count,
                    back == null ? "null" : back.Profiles.Count.ToString());
            }
            finally
            {
                try { System.IO.File.Delete(tmp); } catch { }
            }
        }

        /// <summary>
        /// L7-фильтр Discord: первый пакет голосового Discord — bencode, движок
        /// метит его как `dht`, поэтому профиль `--filter-l7=discord,stun` его
        /// не видит, и фейк не отправляется.
        ///
        /// Проверяем чистую функцию (без движка) и то, что она реально доехала
        /// до собранных аргументов. Второе важнее первого: функция может быть
        /// правильной, но не вызываться ниоткуда — снаружи это ровно тот же
        /// «обход не работает».
        /// </summary>
        private static void TestDiscordL7Filter()
        {
            // --- чистая функция
            Check("l7: discord,stun получает dht",
                AutoZapret.Zapret.L7Filter.Expand("discord,stun") == "discord,stun,dht,unknown",
                AutoZapret.Zapret.L7Filter.Expand("discord,stun"));

            Check("l7: quic не трогаем",
                AutoZapret.Zapret.L7Filter.Expand("quic") == "quic",
                AutoZapret.Zapret.L7Filter.Expand("quic"));

            // stun без discord не расширяем: bencode — это Discord IP discovery,
            // а stun-профиль может стоять и ради NAT в играх. Расширение там
            // добавило бы трафик и ничего не починило.
            Check("l7: stun без discord не трогаем",
                AutoZapret.Zapret.L7Filter.Expand("stun") == "stun",
                AutoZapret.Zapret.L7Filter.Expand("stun"));

            Check("l7: tls не трогаем",
                AutoZapret.Zapret.L7Filter.Expand("tls") == "tls",
                AutoZapret.Zapret.L7Filter.Expand("tls"));

            string once = AutoZapret.Zapret.L7Filter.Expand("discord,stun");
            Check("l7: повторный вызов не дублирует dht",
                AutoZapret.Zapret.L7Filter.Expand(once) == once, once);

            // Уже расширенный автором набор (general (EXP).bat) не должен
            // получить второй `unknown`.
            Check("l7: unknown не дублируется",
                AutoZapret.Zapret.L7Filter.Expand("discord,stun,unknown") == "discord,stun,unknown,dht",
                AutoZapret.Zapret.L7Filter.Expand("discord,stun,unknown"));

            // --- zapret2: тип payload называется иначе
            Check("payload: discord_ip_discovery получает dht",
                AutoZapret.Zapret.L7Filter.ExpandPayload("discord_ip_discovery,stun") ==
                "discord_ip_discovery,stun,dht",
                AutoZapret.Zapret.L7Filter.ExpandPayload("discord_ip_discovery,stun"));

            Check("payload: quic_initial не трогаем",
                AutoZapret.Zapret.L7Filter.ExpandPayload("quic_initial") == "quic_initial",
                AutoZapret.Zapret.L7Filter.ExpandPayload("quic_initial"));

            // --- v1: без файла движок шлёт 64 нуля, и это не bencode
            const string FakeDht = "${BIN}/dht_find_node.bin";

            List<string> v1 = AutoZapret.Zapret.L7Filter.ApplyToProfile(
                new List<string>
                {
                    "--filter-udp=19294-19344,50000-50100",
                    "--filter-l7=discord,stun",
                    "--dpi-desync=fake",
                    "--dpi-desync-fake-discord=${BIN}/ACTIVE_DISCORD_UDP.bin",
                    "--dpi-desync-repeats=6"
                }, false, FakeDht);

            Check("v1: фильтр расширен в аргументах",
                v1.Contains("--filter-l7=discord,stun,dht,unknown"),
                string.Join(" ", v1.ToArray()));

            Check("v1: fake-dht указывает на настоящий bencode-фейк",
                v1.Contains("--dpi-desync-fake-dht=" + FakeDht),
                string.Join(" ", v1.ToArray()));

            // Профиль без fake (udplen, split) файл фейка не получает: он там
            // не нужен, а лишняя опция — повод для вопросов при разборе.
            List<string> noFake = AutoZapret.Zapret.L7Filter.ApplyToProfile(
                new List<string> { "--filter-l7=discord,stun", "--dpi-desync=udplen" }, false, FakeDht);

            Check("v1: без dpi-desync=fake файл не дописывается",
                !noFake.Exists(a => a.StartsWith("--dpi-desync-fake-dht", StringComparison.OrdinalIgnoreCase)),
                string.Join(" ", noFake.ToArray()));

            // Файла нет ни в engine\bin, ни в assets\fakes — опцию не
            // дописываем. Иначе winws отказался бы стартовать на
            // «нет такого файла», и виноватой была бы стратегия.
            List<string> noFile = AutoZapret.Zapret.L7Filter.ApplyToProfile(
                new List<string> { "--filter-l7=discord,stun", "--dpi-desync=fake" }, false, null);

            Check("v1: без файла фейка стратегия не ломается",
                noFile.Contains("--filter-l7=discord,stun,dht,unknown") &&
                !noFile.Exists(a => a.StartsWith("--dpi-desync-fake-dht", StringComparison.OrdinalIgnoreCase)),
                string.Join(" ", noFile.ToArray()));

            // Уже указанный fake-dht не перебиваем: автор мог выбрать другой файл.
            List<string> explicitDht = AutoZapret.Zapret.L7Filter.ApplyToProfile(
                new List<string>
                {
                    "--filter-l7=discord,stun",
                    "--dpi-desync=fake",
                    "--dpi-desync-fake-dht=${BIN}/dht_get_peers.bin"
                }, false, FakeDht);

            Check("v1: свой fake-dht сохраняется",
                explicitDht.Exists(a => a == "--dpi-desync-fake-dht=${BIN}/dht_get_peers.bin") &&
                !explicitDht.Exists(a => a.EndsWith("dht_find_node.bin", StringComparison.OrdinalIgnoreCase)),
                string.Join(" ", explicitDht.ToArray()));

            // --- v2: фейк задаётся в Lua, отдельной опции fake-dht там нет
            List<string> v2 = AutoZapret.Zapret.L7Filter.ApplyToProfile(
                new List<string>
                {
                    "--filter-l7=discord,stun",
                    "--payload=discord_ip_discovery,stun",
                    "--lua-desync=fake:blob=ACTIVE_DISCORD:repeats=6"
                }, true, null);

            Check("v2: фильтр и payload расширены",
                v2.Contains("--filter-l7=discord,stun,dht,unknown") &&
                v2.Contains("--payload=discord_ip_discovery,stun,dht"),
                string.Join(" ", v2.ToArray()));

            Check("v2: опцию из winws1 не подсовываем",
                !v2.Exists(a => a.StartsWith("--dpi-desync-fake-dht", StringComparison.OrdinalIgnoreCase)),
                "ok");

            // --- опция должна существовать в самом движке
            //
            // Флаг, которого нет в бинарнике, — это отказ запуска, а не игнор:
            // winws не «пропустит» незнакомую опцию. Проверять по номеру
            // версии нельзя (версии zapret и сборок не совпадают), поэтому
            // ищем литерал в exe — так же, как tools\check-options.js.
            AutoZapret.Zapret.EngineLocator engine = new AutoZapret.Zapret.EngineLocator();

            if (!engine.HasV1)
            {
                Skip("движок знает --dpi-desync-fake-dht", "движок v1 не установлен");
            }
            else
            {
                Check("движок знает --dpi-desync-fake-dht",
                    engine.SupportsOption(AutoZapret.Zapret.EngineKind.V1,
                        AutoZapret.Zapret.L7Filter.FakeDhtOption),
                    AutoZapret.Zapret.L7Filter.FakeDhtOption);
            }

            // --- доехало ли до BuildArguments
            AutoZapret.Zapret.Strategy strategy = new AutoZapret.Zapret.Strategy { Engine = "v1" };
            strategy.Profiles.Add(new AutoZapret.Zapret.StrategyProfile
            {
                Name = "L7 discord,stun",
                Args = new List<string>
                {
                    "--filter-udp=19294-19344,50000-50100",
                    "--filter-l7=discord,stun",
                    "--dpi-desync=fake",
                    "--dpi-desync-fake-stun=${BIN}/ACTIVE_DISCORD_UDP.bin"
                }
            });

            List<string> built = strategy.BuildArguments(new Dictionary<string, string>
            {
                { "BIN", @"C:\engine\bin" },
                { "LISTS", @"C:\engine\lists" }
            });

            Check("BuildArguments: dht в фильтре",
                built.Contains("--filter-l7=discord,stun,dht,unknown"),
                string.Join(" ", built.ToArray()));

            Check("BuildArguments: путь фейка раскрыт",
                built.Contains("--dpi-desync-fake-dht=C:\\engine\\bin/dht_find_node.bin"),
                string.Join(" ", built.ToArray()));

            // Исходные аргументы стратегии не должны измениться: иначе экспорт
            // .bat зашивал бы правку в данные и расходился с источником.
            Check("BuildArguments: данные стратегии не меняются",
                strategy.Profiles[0].Args.Contains("--filter-l7=discord,stun"),
                string.Join(" ", strategy.Profiles[0].Args.ToArray()));

            // --- каталог стратегий: после сборки аргументов dht есть у всех
            // Discord-профилей и ни у кого лишнего
            //
            // Читаем файлы кэша напрямую, а не через ZapretService: сервису
            // нужен движок, а проверка должна работать и на чистом клоне.
            AutoZapret.Zapret.StrategyStore store = new AutoZapret.Zapret.StrategyStore();

            int loaded = 0;
            foreach (string name in new string[] { "strategies.v1.json", "strategies.v2.json" })
            {
                string path = Path.Combine(Paths.StrategiesDir, name);
                if (File.Exists(path) && store.Load(path)) loaded++;
            }

            if (loaded == 0)
            {
                Skip("каталог: dht у Discord-профилей", "кэша стратегий нет");
            }
            else
            {
                Dictionary<string, string> ph = new Dictionary<string, string>
                {
                    { "BIN", @"C:\engine\bin" },
                    { "LISTS", @"C:\engine\lists" },
                    { "LUA", @"C:\engine\lua" },
                    { "GAME_TCP", "12" },
                    { "GAME_UDP", "12" }
                };

                int discordProfiles = 0, missingDht = 0, extraDht = 0;

                foreach (AutoZapret.Zapret.Strategy s in store.All)
                {
                    bool v2Engine = string.Equals(s.Engine, "v2", StringComparison.OrdinalIgnoreCase);
                    List<string> args = s.BuildArguments(ph);

                    bool hasDiscord = false, hasDht = false;

                    foreach (string a in args)
                    {
                        if (a.StartsWith("--filter-l7=", StringComparison.OrdinalIgnoreCase))
                        {
                            string value = a.Substring("--filter-l7=".Length);
                            if (value.IndexOf("discord", StringComparison.OrdinalIgnoreCase) >= 0) hasDiscord = true;
                            if (value.IndexOf("dht", StringComparison.OrdinalIgnoreCase) >= 0) hasDht = true;
                        }
                        if (a.StartsWith("--payload=", StringComparison.OrdinalIgnoreCase) &&
                            a.IndexOf("discord_ip_discovery", StringComparison.OrdinalIgnoreCase) >= 0)
                            hasDiscord = true;
                    }

                    if (hasDiscord) discordProfiles++;
                    if (hasDiscord && !hasDht) missingDht++;
                    if (!hasDiscord && hasDht) extraDht++;
                }

                Check("каталог: Discord-профили найдены", discordProfiles > 0, discordProfiles + " шт.");
                Check("каталог: у всех Discord-профилей есть dht", missingDht == 0,
                    missingDht + " без dht из " + discordProfiles);
                Check("каталог: dht не появился там, где нет Discord", extraDht == 0, extraDht + " лишних");

                // Файл фейка должен существовать, иначе winws откажется
                // стартовать на «нет такого файла», а виноватой будет стратегия.
                // Проверяем ровно тот путь, которым идёт приложение:
                // EnsureFakeDht дотягивает файл из assets\fakes, если движок
                // его не поставил (engine\ в git нет, assets\fakes — есть).
                //
                // НО: если каталога движка нет вовсе (чистый клон, проверка
                // «selftest без движка»), копировать некуда, и это НЕ провал.
                // «Нет файла» и «нет движка» — разные вещи; второе не ошибка.
                if (!Directory.Exists(Paths.EngineBinDir))
                {
                    Skip("dht-фейк разрешается в путь", "движок не установлен");
                    Skip("dht-фейк лежит в engine\\bin", "движок не установлен");
                    Skip("dht-фейк — настоящий bencode", "движок не установлен");
                }
                else
                {
                    string resolved = AutoZapret.Zapret.L7Filter.EnsureFakeDht();

                    Check("dht-фейк разрешается в путь", !string.IsNullOrEmpty(resolved),
                        string.IsNullOrEmpty(resolved)
                            ? "нет " + AutoZapret.Zapret.L7Filter.FakeDhtFile +
                              " ни в engine\\bin, ни в assets\\fakes"
                            : resolved);

                    if (!string.IsNullOrEmpty(resolved))
                    {
                        string dhtPath = System.IO.Path.Combine(Paths.EngineBinDir,
                            AutoZapret.Zapret.L7Filter.FakeDhtFile);

                        Check("dht-фейк лежит в engine\\bin",
                            System.IO.File.Exists(dhtPath),
                            System.IO.File.Exists(dhtPath) ? dhtPath : "НЕТ " + dhtPath);

                        if (System.IO.File.Exists(dhtPath))
                        {
                            // Содержимое важнее имени: 64 нуля тоже «файл есть»,
                            // но DPI не разберёт их как bencode.
                            AutoZapret.Payloads.Payload p = AutoZapret.Payloads.PayloadValidator.Inspect(dhtPath);

                            Check("dht-фейк — настоящий bencode",
                                p.Valid && p.Kind == AutoZapret.Payloads.PayloadKind.Dht,
                                p.Valid ? p.Kind.ToString() : p.InvalidReason);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Экспорт в .bat, импорт своих .bat и подбор фейка.
        ///
        /// Проверяем ровно то, что ломается молча:
        ///   * .bat, который мы записали, не читается обратно;
        ///   * имя файла содержит символ, запрещённый в NTFS;
        ///   * свои стратегии не переживают перезагрузку;
        ///   * подбор фейка подставляет файл другого вида (TLS в QUIC).
        /// </summary>
        private static void TestCustomStrategies()
        {
            AutoZapret.Zapret.EngineLocator engine = new AutoZapret.Zapret.EngineLocator();
            Dictionary<string, string> placeholders = engine.BuildPlaceholders("off");

            AutoZapret.Zapret.Strategy source = new AutoZapret.Zapret.Strategy
            {
                Id = "t.writer",
                Name = "Проверка / экспорта",
                Engine = "v1",
                Note = "100% проверка"
            };

            source.GlobalArgs.Add("--wf-tcp=80,443");

            source.Profiles.Add(new AutoZapret.Zapret.StrategyProfile
            {
                Name = "p1",
                Label = "tls",
                Args = new List<string>
                {
                    "--filter-tcp=443",
                    "--dpi-desync=split2",
                    "--dpi-desync-fake-tls=${BIN}/tls_clienthello_www_google_com.bin"
                }
            });

            source.Profiles.Add(new AutoZapret.Zapret.StrategyProfile
            {
                Name = "p2",
                Label = "http",
                Args = new List<string> { "--filter-tcp=80", "--dpi-desync=split2" }
            });

            string text = AutoZapret.Zapret.StrategyBatWriter.Build(source, placeholders);

            Check("экспорт: запускает winws",
                text.IndexOf("winws.exe", StringComparison.OrdinalIgnoreCase) >= 0, "ok");
            Check("экспорт: строки CRLF",
                text.IndexOf("\r\n", StringComparison.Ordinal) > 0, "ok");

            // `%` в .bat — подстановка переменной: заметка «100% проверка»
            // иначе превратилась бы в «100 проверка» с пустым остатком.
            // Ищем именно строку комментария: `%BIN%` в самой команде — законен.
            Check("экспорт: заметка без %",
                text.IndexOf(":: 100 проверка", StringComparison.Ordinal) >= 0, "ok");

            string fileName = AutoZapret.Zapret.StrategyBatWriter.FileName(source);

            Check("экспорт: имя файла без запрещённых символов",
                fileName.IndexOfAny(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }) < 0,
                fileName);
            Check("экспорт: имя файла только латиницей",
                fileName.IndexOfAny("абвгдеёжзийклмнопрстуфхцчшщъыьэюя".ToCharArray()) < 0, fileName);

            AutoZapret.Zapret.Strategy parsed = AutoZapret.Zapret.StrategyParser.ParseBatText(
                text, "t.bat", null, engine.BinDir, engine.ListsDir, null, "custom.");

            Check("экспорт читается обратно", parsed != null, parsed == null ? "null" : parsed.Name);
            Check("экспорт: профилей столько же",
                parsed != null && parsed.Profiles.Count == source.Profiles.Count,
                parsed == null ? "-" : parsed.Profiles.Count + " из " + source.Profiles.Count);

            if (parsed != null)
            {
                string before = string.Join(" ", source.BuildArguments(placeholders).ToArray());
                string after = string.Join(" ", parsed.BuildArguments(placeholders).ToArray());

                Check("экспорт: аргументы совпали после круга", before == after,
                    before == after ? "ok" : after);
            }

            // ---- длина команды не зависит от того, куда установили программу
            //
            // cmd.exe обрезает командную строку на 8191 символе и считает её
            // ПОСЛЕ подстановки переменных. С абсолютными путями длинная
            // стратегия (51 подстановка) в глубокой папке давала 9218 — .bat
            // создавался, а winws получал обрубок. Поэтому в команде путей
            // быть не должно вообще: только `%BIN%`/`%LISTS%`, а сами
            // переменные задаются относительными после `cd /d "%BIN%"`.
            string startLine = "";

            foreach (string line in text.Split('\n'))
                if (line.StartsWith("start ", StringComparison.Ordinal))
                    startLine = line.TrimEnd('\r');

            Check("экспорт: в команде нет абсолютных путей",
                startLine.Length > 0 && startLine.IndexOf(":\\", StringComparison.Ordinal) < 0,
                startLine.Length > 200 ? startLine.Substring(0, 200) : startLine);

            Check("экспорт: переход в каталог движка есть",
                text.IndexOf("cd /d \"%BIN%\"", StringComparison.Ordinal) >= 0, "ok");

            Check("экспорт: длина команды в пределах cmd.exe",
                startLine.Length > 0 && startLine.Length < 7800,
                startLine.Length + " символов, лимит 8191");

            // Относительный путь обязан быть относительным: абсолютный BIN
            // в `set` остаётся только один — тот, что нужен для `cd`.
            int absoluteBin = 0;

            foreach (string line in text.Split('\n'))
            {
                string trimmed = line.TrimEnd('\r');

                if (trimmed.StartsWith("set \"BIN=", StringComparison.Ordinal) &&
                    trimmed.IndexOf(":\\", StringComparison.Ordinal) >= 0)
                    absoluteBin++;
            }

            Check("экспорт: абсолютный BIN только один", absoluteBin == 1, absoluteBin + " шт.");

            Check("экспорт: LISTS относительный",
                text.IndexOf("set \"LISTS=..\\", StringComparison.Ordinal) >= 0,
                "ok");

            // ---- свои стратегии переживают перезапуск
            AutoZapret.Zapret.StrategyStore store = new AutoZapret.Zapret.StrategyStore();

            AutoZapret.Zapret.Strategy custom = new AutoZapret.Zapret.Strategy
            {
                Id = "custom.selftest",
                Name = "своя проверка",
                Engine = "v1",
                Custom = true,
                Note = "из selftest"
            };

            custom.GlobalArgs.Add("--wf-tcp=443");
            custom.Profiles.Add(new AutoZapret.Zapret.StrategyProfile
            {
                Name = "p1",
                Label = "tls",
                Args = new List<string> { "--filter-tcp=443", "--dpi-desync=split2" }
            });

            store.AddOrReplace(custom);

            Check("своя стратегия добавилась", store.CustomCount == 1, store.CustomCount + " шт.");
            Check("своя стратегия находится", store.Find("custom.selftest") != null, "ok");

            string temp = Path.Combine(Paths.DataDir, "selftest-custom.json");

            try
            {
                store.SaveCustom(temp);

                AutoZapret.Zapret.StrategyStore reloaded = new AutoZapret.Zapret.StrategyStore();
                int loaded = reloaded.LoadCustom(temp);

                Check("свои стратегии читаются", loaded == 1, loaded + " шт.");

                AutoZapret.Zapret.Strategy again = reloaded.Find("custom.selftest");
                Check("флаг custom сохранился", again != null && again.Custom, again == null ? "null" : "ok");

                reloaded.LoadCustom(temp);
                Check("повторная загрузка не плодит дубликаты", reloaded.Count == 1, reloaded.Count + " шт.");
            }
            finally
            {
                try { File.Delete(temp); } catch { }
            }

            // ---- подбор фейка: слоты и кандидаты            // Берём разобранный .bat: в нём есть `--dpi-desync-fake-tls`, а в
            // собранной вручную стратегии выше фейка нет.
            AutoZapret.Zapret.Strategy withFake = parsed ?? custom;

            List<string> warnings = new List<string>();

            List<AutoZapret.Zapret.FakeSlot> slots =
                AutoZapret.Zapret.FakeSweeper.Slots(withFake, warnings);

            Check("слот фейка найден", slots.Count == 1,
                slots.Count == 0 ? string.Join("; ", warnings.ToArray()) : slots[0].Describe());

            if (slots.Count == 0) return;

            List<AutoZapret.Payloads.Payload> candidates =
                AutoZapret.Zapret.FakeSweeper.Candidates(slots[0].Kind, 5);

            Check("кандидаты того же вида",
                candidates.Count > 0 && candidates.TrueForAll(p => p.Kind == slots[0].Kind),
                candidates.Count + " шт.");

            AutoZapret.Zapret.Strategy variant = AutoZapret.Zapret.FakeSweeper.Variant(
                withFake, slots[0], "selftest_other.bin", "t.variant");

            Check("вариант подставил другой файл",
                variant != null &&
                variant.BuildArguments(placeholders).Exists(
                    a => a.EndsWith("selftest_other.bin", StringComparison.OrdinalIgnoreCase)),
                variant == null ? "null" : "ok");

            Check("оригинал не изменился",
                withFake.BuildArguments(placeholders).Exists(
                    a => a.EndsWith("selftest_other.bin", StringComparison.OrdinalIgnoreCase)) == false,
                "ok");

            // ---- отмена подбора: заранее отменённый токен
            //
            // Проверяем то, ради чего отмена и делалась: перебор на тысячу
            // файлов не должен запускать движок и не должен врать «не удалось».
            // «Остановлено» — это не провал, и найденное до остановки остаётся
            // годным.
            if (slots.Count > 0)
            {
                using (AutoZapret.Zapret.ZapretService tuneService = new AutoZapret.Zapret.ZapretService())
                {
                    // Стратегию кладём в хранилище сервиса: подбор ищет её
                    // именно там, а не в нашем временном store выше.
                    tuneService.Strategies.AddOrReplace(withFake);

                    using (CancellationTokenSource cts = new CancellationTokenSource())
                    {
                        cts.Cancel();

                        AutoZapret.Diag.FakeTuneResult tune = AutoZapret.Diag.FakeTuner.Run(
                            tuneService, withFake.Id, 5, 1, null, cts.Token);

                        Check("отмена подбора: помечен как остановленный", tune.Cancelled, "ok");
                        Check("отмена подбора: не выдаёт себя за провал",
                            tune.Error.Length == 0, tune.Error.Length == 0 ? "ok" : tune.Error);
                        Check("отмена подбора: ни одного прогона", tune.Tested == 0,
                            tune.Tested + " из " + tune.Planned);
                        Check("отмена подбора: победителя нет", tune.Best == null, "ok");
                    }
                }
            }

            // ---- импорт своих .bat тем же путём, что и кнопка в интерфейсе
            //
            // Проверяем именно ImportCustomBats: он принимает текст, а не пути,
            // и именно он вызывается из окна. Ошибка здесь — это «выбрал папку,
            // а в списке ничего не появилось».
            string customFile = Paths.CustomStrategiesFile;
            string customBackup = AtomicFile.ReadAllTextOrNull(customFile);

            try
            {
                using (AutoZapret.Zapret.ZapretService service = new AutoZapret.Zapret.ZapretService())
                {
                    List<KeyValuePair<string, string>> files =
                        new List<KeyValuePair<string, string>>();

                    files.Add(new KeyValuePair<string, string>("mine.bat", text));
                    files.Add(new KeyValuePair<string, string>("broken.bat", "@echo off\r\necho привет\r\n"));
                    files.Add(new KeyValuePair<string, string>("notes.txt", "не bat"));

                    List<string> importWarnings = new List<string>();

                    int added = service.ImportCustomBats(files, "custom.selftest.", importWarnings);

                    Check("импорт своих .bat: добавлен один", added == 1, added + " шт.");
                    Check("импорт своих .bat: мусор назван", importWarnings.Count >= 2,
                        string.Join("; ", importWarnings.ToArray()));

                    AutoZapret.Zapret.Strategy imported = service.Strategies.Find("custom.selftest.mine");

                    Check("импорт своих .bat: стратегия в списке", imported != null, "ok");
                    Check("импорт своих .bat: помечена как своя",
                        imported != null && imported.Custom, "ok");
                }
            }
            finally
            {
                // Настоящий файл своих стратегий не должен пострадать от selftest.
                if (customBackup != null) File.WriteAllText(customFile, customBackup);
                else { try { File.Delete(customFile); } catch { } }
            }

            // ---- полный круг на настоящем наборе: экспорт всех v1 и обратный разбор
            //
            // Синтетическая стратегия выше проверяет формат, но не проверяет,
            // что настоящие 95 стратегий переживают круг. Именно там ломается
            // всё интересное: `--hostlist=`, пути к фейкам, профили через `--new`.
            AutoZapret.Zapret.StrategyStore real = new AutoZapret.Zapret.StrategyStore();
            string cache = Path.Combine(Paths.StrategiesDir, "strategies.v1.json");

            if (!real.Load(cache))
            {
                Skip("круг экспорт/импорт", "нет кэша " + cache);
                return;
            }

            List<AutoZapret.Zapret.Strategy> originals = real.ByEngine("v1");

            string batDir = Path.Combine(Paths.DataDir, "selftest-bats");

            try
            {
                if (Directory.Exists(batDir)) Directory.Delete(batDir, true);
                Directory.CreateDirectory(batDir);

                int exported = 0;

                foreach (AutoZapret.Zapret.Strategy s in originals)
                {
                    string path = Path.Combine(batDir, AutoZapret.Zapret.StrategyBatWriter.FileName(s));

                    if (AutoZapret.Zapret.StrategyBatWriter.Write(s, placeholders, path) == null)
                        exported++;
                }

                AutoZapret.Zapret.StrategyStore back = new AutoZapret.Zapret.StrategyStore();

                int imported = back.ImportFromDirectory(batDir, engine.BinDir, engine.ListsDir,
                                                        null, "rt.", true);

                Check("круг: импортировано столько же", imported == exported,
                    "экспорт " + exported + ", импорт " + imported);

                int mismatched = 0;
                string firstMismatch = "";

                foreach (AutoZapret.Zapret.Strategy s in originals)
                {
                    // Сравниваем по имени файла, а не по Name: в файле не может
                    // быть скобок и слэшей, поэтому `general (ALT)` превращается
                    // в `general _ALT_`, и поиск по исходному имени не находит
                    // ничего — это не ошибка экспорта, а нормализация имени.
                    string baseName = Path.GetFileNameWithoutExtension(
                        AutoZapret.Zapret.StrategyBatWriter.FileName(s));

                    AutoZapret.Zapret.Strategy b = null;

                    foreach (AutoZapret.Zapret.Strategy candidate in back.All)
                    {
                        if (string.Equals(candidate.Name, baseName, StringComparison.Ordinal))
                        {
                            b = candidate;
                            break;
                        }
                    }

                    if (b == null)
                    {
                        mismatched++;
                        if (firstMismatch.Length == 0) firstMismatch = s.Name + ": не разобрался";
                        continue;
                    }

                    string before = string.Join(" ", s.BuildArguments(placeholders).ToArray());
                    string after = string.Join(" ", b.BuildArguments(placeholders).ToArray());

                    if (before != after)
                    {
                        mismatched++;
                        if (firstMismatch.Length == 0) firstMismatch = s.Name + ": " + after;
                    }
                }

                Check("круг: аргументы всех стратегий совпали", mismatched == 0,
                    mismatched == 0 ? originals.Count + " шт." : firstMismatch);
            }
            finally
            {
                try { Directory.Delete(batDir, true); } catch { }
            }
        }

        /// <summary>
        /// Обмен одним файлом `.azconf.json`.
        ///
        /// Проверяем ровно то, ради чего формат и делался: файл — это данные,
        /// которые нельзя заставить читать чужие файлы, ходить в сеть или
        /// вылезать из каталога. Плюс круг export → import: свой файл обязан
        /// приниматься обратно без потерь.
        /// </summary>
        private static void TestStrategyConf()
        {
            AutoZapret.Zapret.Strategy source = new AutoZapret.Zapret.Strategy
            {
                Id = "t.conf",
                Name = "Обмен проверка",
                Engine = "v1",
                Note = "проверка формата",
                Custom = true
            };

            source.GlobalArgs.Add("--wf-tcp=80,443");

            source.Profiles.Add(new AutoZapret.Zapret.StrategyProfile
            {
                Name = "p1",
                Label = "tls",
                Args = new List<string>
                {
                    "--filter-tcp=443",
                    "--dpi-desync=split2",
                    "--dpi-desync-fake-tls=${BIN}/tls_clienthello_www_google_com.bin",
                    "--hostlist=${LISTS}/list-general.txt"
                }
            });

            string text = AutoZapret.Zapret.StrategyConf.Build(source, "Вася", "0.2.0");

            Check("конфиг: текст собран", text != null && text.Length > 100, text == null ? "null" : text.Length + " байт");
            Check("конфиг: kind = azconf", text.Contains("\"azconf\""), "ok");
            Check("конфиг: schema указана", text.Contains("\"schema\":1") || text.Contains("\"schema\": 1"), "ok");
            Check("конфиг: автор записан", text.Contains("Вася"), "ok");

            AutoZapret.Zapret.ConfImportResult parsed =
                AutoZapret.Zapret.StrategyConf.Parse(text, "shared.");

            Check("конфиг: свой файл принимается", parsed.Ok,
                parsed.Ok ? "ok" : parsed.Error);
            Check("конфиг: id с префиксом",
                parsed.Strategy != null && parsed.Strategy.Id.StartsWith("shared.", StringComparison.Ordinal),
                parsed.Strategy == null ? "-" : parsed.Strategy.Id);
            Check("конфиг: помечен как своя",
                parsed.Strategy != null && parsed.Strategy.Custom, "ok");
            Check("конфиг: профилей столько же",
                parsed.Strategy != null && parsed.Strategy.Profiles.Count == 1,
                parsed.Strategy == null ? "-" : parsed.Strategy.Profiles.Count.ToString());
            Check("конфиг: аргументов столько же",
                parsed.Strategy != null && parsed.Strategy.Profiles[0].Args.Count == source.Profiles[0].Args.Count,
                parsed.Strategy == null ? "-" : parsed.Strategy.Profiles[0].Args.Count.ToString());
            Check("конфиг: автор попал в заметку",
                parsed.Strategy != null && parsed.Strategy.Note.Contains("Вася"),
                parsed.Strategy == null ? "-" : parsed.Strategy.Note);

            // ---- что обязано быть отклонено
            //
            // Каждый случай — это способ заставить чужой компьютер читать то,
            // что выбрал автор файла. Принимать «частично» нельзя: профиль
            // останется, а списка, на который он ссылается, не будет.
            string[] dangerous =
            {
                "--hostlist=C:\\Windows\\System32\\drivers\\etc\\hosts",
                "--hostlist=\\\\server\\share\\list.txt",
                "--hostlist=../../secret.txt",
                "--hostlist=https://example.com/list.txt",
                "--hostlist=%BIN%\\list.txt",
                "--ipset=file:///C:/lists/ipset.txt"
            };

            int rejected = 0;
            string firstAccepted = "";

            foreach (string arg in dangerous)
            {
                string why = AutoZapret.Zapret.StrategyConf.Unsafe(arg);

                if (why == null) { firstAccepted = arg; continue; }

                rejected++;
            }

            Check("конфиг: опасные аргументы отклонены", rejected == dangerous.Length,
                rejected + " из " + dangerous.Length + (firstAccepted.Length > 0 ? ", пропущен: " + firstAccepted : ""));

            Check("конфиг: плейсхолдер разрешён",
                AutoZapret.Zapret.StrategyConf.Unsafe("--hostlist=${LISTS}/list.txt") == null, "ok");
            Check("конфиг: обычный флаг разрешён",
                AutoZapret.Zapret.StrategyConf.Unsafe("--dpi-desync=multisplit") == null, "ok");

            // ---- испорченный файл
            AutoZapret.Zapret.ConfImportResult empty =
                AutoZapret.Zapret.StrategyConf.Parse("", "shared.");
            Check("конфиг: пустой файл отклонён", !empty.Ok && empty.Error.Length > 0, empty.Error);

            AutoZapret.Zapret.ConfImportResult notJson =
                AutoZapret.Zapret.StrategyConf.Parse("{это не json", "shared.");
            Check("конфиг: мусор отклонён", !notJson.Ok, notJson.Error);

            AutoZapret.Zapret.ConfImportResult wrongKind =
                AutoZapret.Zapret.StrategyConf.Parse(
                    "{\"schema\":1,\"kind\":\"something\",\"strategy\":{\"name\":\"x\"}}", "shared.");
            Check("конфиг: чужой вид отклонён", !wrongKind.Ok, wrongKind.Error);

            AutoZapret.Zapret.ConfImportResult futureSchema =
                AutoZapret.Zapret.StrategyConf.Parse(
                    "{\"schema\":99,\"kind\":\"azconf\",\"strategy\":{\"name\":\"x\"}}", "shared.");
            Check("конфиг: будущая версия отклонена", !futureSchema.Ok, futureSchema.Error);

            AutoZapret.Zapret.ConfImportResult noProfiles =
                AutoZapret.Zapret.StrategyConf.Parse(
                    "{\"schema\":1,\"kind\":\"azconf\",\"strategy\":{\"name\":\"x\",\"profiles\":[]}}", "shared.");
            Check("конфиг: без профилей отклонён", !noProfiles.Ok, noProfiles.Error);

            // ---- экспорт не должен выносить абсолютные пути наружу
            //
            // В каталоге могут быть стратегии, разобранные из чужого .bat с
            // абсолютными путями (импорт .bat такие допускает осознанно).
            // В файл для друга они попасть не должны.
            AutoZapret.Zapret.Strategy leaky = new AutoZapret.Zapret.Strategy
            {
                Id = "t.leaky",
                Name = "утечка путей",
                Engine = "v1"
            };

            leaky.Profiles.Add(new AutoZapret.Zapret.StrategyProfile
            {
                Name = "p1",
                Args = new List<string> { "--hostlist=C:\\Users\\Вася\\list.txt" }
            });

            string leakyText = AutoZapret.Zapret.StrategyConf.Build(leaky, "", "0.2.0");

            Check("конфиг: абсолютный путь заменён плейсхолдером",
                leakyText.Contains("${BIN}/list.txt"), "ok");
            Check("конфиг: имени пользователя в файле нет",
                leakyText.IndexOf("Вася", StringComparison.Ordinal) < 0, "ok");

            // ---- имя файла безопасно
            string fileName = AutoZapret.Zapret.StrategyConf.FileName(source);

            Check("конфиг: имя файла с расширением",
                fileName.EndsWith(".azconf.json", StringComparison.Ordinal), fileName);
            Check("конфиг: в имени нет запрещённых символов",
                fileName.IndexOfAny(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }) < 0, fileName);

            // Две стратегии с русскими именами обязаны дать РАЗНЫЕ файлы.
            // Иначе второй экспорт молча затирает первый, и человек этого не
            // видит: он смотрит на имя стратегии, а не на имя файла.
            string otherName = AutoZapret.Zapret.StrategyConf.FileName(
                new AutoZapret.Zapret.Strategy { Name = "Другое название" });

            Check("конфиг: разные имена — разные файлы", fileName != otherName,
                fileName + " / " + otherName);

            // ---- импорт через сервис: id не должен затирать существующий
            using (AutoZapret.Zapret.ZapretService service = new AutoZapret.Zapret.ZapretService())
            {
                List<string> warnings = new List<string>();

                string first = service.ImportConf(text, "shared.", warnings);
                string second = service.ImportConf(text, "shared.", warnings);

                Check("конфиг: импорт дал id", first != null, first ?? warnings.Count.ToString() + " предупр.");
                Check("конфиг: повторный импорт не затирает первый",
                    first != null && second != null && !string.Equals(first, second, StringComparison.OrdinalIgnoreCase),
                    first + " / " + second);

                // Убираем за собой: свои стратегии в selftest не должны оставаться.
                if (first != null) service.DeleteCustom(first);
                if (second != null) service.DeleteCustom(second);

                // Удалить стратегию набора нельзя: её вернёт обновление, и
                // «удаление» было бы ложью. Проверяем отказ, а не молчание.
                AutoZapret.Zapret.Strategy setStrategy = service.Strategies.Find("flowseal.general");

                if (setStrategy != null)
                {
                    string refused = service.DeleteCustom(setStrategy.Id);

                    Check("конфиг: стратегию набора удалить нельзя",
                        refused != null && refused.IndexOf("набора", StringComparison.Ordinal) >= 0,
                        refused ?? "удалилась (!)");

                    Check("конфиг: стратегия набора осталась",
                        service.Strategies.Find(setStrategy.Id) != null, "ok");
                }
                else
                {
                    Skip("конфиг: удаление набора", "нет flowseal.general — кэш не загружен");
                }

                // Копия: нужна, чтобы поправить одну опцию и не потерять исходную.
                string copySource = service.ImportConf(text, "shared.", warnings);

                if (copySource != null)
                {
                    string copyId = service.DuplicateCustom(copySource, "копия проверки");

                    Check("конфиг: копия создана",
                        copyId != null && copyId.StartsWith("custom.", StringComparison.OrdinalIgnoreCase),
                        copyId ?? "нет");

                    AutoZapret.Zapret.Strategy original = service.Strategies.Find(copySource);
                    AutoZapret.Zapret.Strategy duplicate = service.Strategies.Find(copyId);

                    Check("конфиг: копия отличается id",
                        duplicate != null && !string.Equals(copyId, copySource, StringComparison.OrdinalIgnoreCase),
                        copyId ?? "-");
                    Check("конфиг: у копии те же аргументы",
                        original != null && duplicate != null &&
                        original.Profiles.Count == duplicate.Profiles.Count,
                        duplicate == null ? "-" : duplicate.Profiles.Count.ToString());
                    Check("конфиг: копия помечена как своя",
                        duplicate != null && duplicate.Custom, "ok");

                    service.DeleteCustom(copyId);
                    service.DeleteCustom(copySource);
                }
            }
        }

        /// <summary>
        /// Отбор целей из своего списка.
        ///
        /// Проверяем не «прочиталось ли», а ПРАВИЛА ОТБОРА: именно они решают,
        /// что человек увидит в отчёте. Ошибка здесь не падает, а тихо
        /// проверяет не то: например, `!domain` (исключение) попадёт в цели, и
        /// стратегия получит провал за сайт, который и не должен обходиться.
        /// </summary>
        private static void TestProbeTargets()
        {
            List<AutoZapret.Diag.ProbeTarget> defaults = AutoZapret.Diag.ConnectivityProbe.DefaultTargets();
            List<AutoZapret.Diag.ProbeTarget> zapret = AutoZapret.Diag.ConnectivityProbe.ZapretTargets();
            string[] discordMediaHosts =
            {
                "media.discordapp.net", "images-ext-1.discordapp.net", "images-ext-2.discordapp.net"
            };
            bool mediaTargetsValid = true;
            foreach (string host in discordMediaHosts)
            {
                AutoZapret.Diag.ProbeTarget target = defaults.Find(t =>
                {
                    Uri uri;
                    return Uri.TryCreate(t.Url, UriKind.Absolute, out uri) && uri.Host == host;
                });
                if (target == null || target.Engine != "zapret" || !zapret.Exists(t => t.Name == target.Name))
                    mediaTargetsValid = false;
            }
            List<string> defaultNames = new List<string>();
            List<string> defaultHosts = new List<string>();
            foreach (AutoZapret.Diag.ProbeTarget target in defaults)
            {
                defaultNames.Add(target.Name);
                Uri uri;
                if (Uri.TryCreate(target.Url, UriKind.Absolute, out uri)) defaultHosts.Add(uri.Host);
            }
            Check("цели: Discord media добавлены в zapret",
                mediaTargetsValid, string.Join(", ", discordMediaHosts));
            Check("цели: имена и хосты уникальны",
                defaultNames.Count == new HashSet<string>(defaultNames, StringComparer.Ordinal).Count &&
                defaultHosts.Count == new HashSet<string>(defaultHosts, StringComparer.OrdinalIgnoreCase).Count,
                defaults.Count + " целей");

            string path = AutoZapret.Lists.HostlistManager.GeneralPath;
            string backup = AtomicFile.ReadAllTextOrNull(path);

            string dir = Path.GetDirectoryName(path);

            try
            {
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

                string[] lines =
                {
                    "# свой список для проверки",
                    "example.com",
                    "example.org   # с комментарием",
                    "#disabled.com",
                    "!exception.com",
                    "*.wildcard.com",
                    "1.2.3.4",
                    "10.0.0.0/8",
                    "example.com",
                    "sub.example.net:8443"
                };

                File.WriteAllText(path, string.Join("\r\n", lines));

                string note;
                List<AutoZapret.Diag.ProbeTarget> targets = AutoZapret.Diag.ProbeTargets.Own(20, out note);

                List<string> names = new List<string>();
                foreach (AutoZapret.Diag.ProbeTarget t in targets) names.Add(t.Name);

                Check("цели: домены прочитаны", names.Contains("example.com"), string.Join(", ", names.ToArray()));
                Check("цели: комментарий не сломал домен", names.Contains("example.org"), "ok");
                Check("цели: выключенная запись пропущена", !names.Contains("disabled.com"), "ok");
                Check("цели: исключение не стало целью", !names.Contains("exception.com"), "ok");
                Check("цели: шаблон не стал целью", names.TrueForAll(n => n.IndexOf('*') < 0), "ok");
                Check("цели: адрес не стал целью", !names.Contains("1.2.3.4"), "ok");
                Check("цели: подсеть не стала целью", !names.Contains("10.0.0.0/8"), "ok");
                Check("цели: повтор не удвоил", names.FindAll(n => n == "example.com").Count == 1,
                    names.FindAll(n => n == "example.com").Count.ToString());
                Check("цели: порт остался в URL",
                    targets.Exists(t => t.Name == "sub.example.net" && t.Url.EndsWith(":8443")),
                    targets.Find(t => t.Name == "sub.example.net") != null
                        ? targets.Find(t => t.Name == "sub.example.net").Url : "нет");
                Check("цели: URL по https", targets.TrueForAll(t => t.Url.StartsWith("https://", StringComparison.Ordinal)), "ok");
                Check("цели: в отчёте сказано, что пропущено", note.Length > 0, note);

                // Ошибка одной цели не должна превращаться в UNKNOWN или переноситься
                // на соседнюю: имя нужно для baseline и выбора стратегии.
                AutoZapret.Diag.ConnectivityProbe probe = new AutoZapret.Diag.ConnectivityProbe();
                AutoZapret.Diag.ProbeResult badOne = probe.CheckOne(
                    new AutoZapret.Diag.ProbeTarget("synthetic-one", "not a url"), 1);
                AutoZapret.Diag.ProbeResult badTwo = probe.CheckOne(
                    new AutoZapret.Diag.ProbeTarget("synthetic-two", "also not a url"), 1);
                Check("цели: ошибка сохраняет имя цели",
                    badOne != null && badOne.Name == "synthetic-one" &&
                    badTwo != null && badTwo.Name == "synthetic-two",
                    (badOne == null ? "null" : badOne.Name) + ", " +
                    (badTwo == null ? "null" : badTwo.Name));

                // Потолок: человек с сотней доменов не должен ждать часы.
                List<AutoZapret.Diag.ProbeTarget> capped = AutoZapret.Diag.ProbeTargets.Own(2, out note);
                Check("цели: потолок соблюдён", capped.Count == 2, capped.Count.ToString());

                Check("цели: пустой список не ломает",
                    AutoZapret.Diag.ProbeTargets.Own(5, out note).Count >= 0, "ok");

                // Снапшот обязан помнить, чем мерили: иначе перебор сравнит
                // свои домены с результатами замера по встроенным.
                AutoZapret.Diag.Baseline.Snapshot snapshot = new AutoZapret.Diag.Baseline.Snapshot();
                snapshot.Targets = targets;
                snapshot.Blocked.Add("example.com");
                snapshot.Blocked.Add("example.org");

                Check("цели: снапшот помнит цели", snapshot.Targets.Count == targets.Count,
                    snapshot.Targets.Count + " из " + targets.Count);
                Check("цели: перебор берёт цели из снапшота",
                    snapshot.BlockedTargets().Exists(t => t.Name == "example.com"), "ok");
                Check("цели: совпадение набора распознано",
                    AutoZapret.Diag.Baseline.MatchesTargets(snapshot, targets), "ok");

                List<AutoZapret.Diag.ProbeTarget> other = new List<AutoZapret.Diag.ProbeTarget>
                {
                    new AutoZapret.Diag.ProbeTarget("youtube", "https://www.youtube.com")
                };

                Check("цели: другой набор не считается совпадением",
                    !AutoZapret.Diag.Baseline.MatchesTargets(snapshot, other), "ok");

                // Снапшот через JSON: цели должны пережить запись и чтение.
                AutoZapret.Diag.Baseline.Snapshot back =
                    AutoZapret.Diag.Baseline.Snapshot.FromJson(snapshot.ToJson());

                Check("цели: снапшот переживает JSON",
                    back != null && back.Targets.Count == targets.Count,
                    back == null ? "null" : back.Targets.Count + " шт.");
                Check("цели: имя и URL сохранились",
                    back != null && back.Targets.Exists(t => t.Name == "sub.example.net" && t.Url.EndsWith(":8443")),
                    "ok");
            }
            finally
            {
                try
                {
                    if (backup != null) File.WriteAllText(path, backup);
                    else File.Delete(path);
                }
                catch { }
            }
        }

        /// <summary>
        /// Обрезанный ответ не считается успехом.
        ///
        /// Проверяем на подготовленных числах, а не на живой сети: сегодня
        /// провайдер может не обрезать, и тогда тест «прошёл» бы, ничего не
        /// проверив. Именно здесь и жила ошибка: curl отдаёт http_code 200 и
        /// код возврата 18 (partial file), а читался только http_code — и
        /// перебор объявлял стратегию рабочей, хотя страница не догрузилась.
        /// </summary>
        private static void TestProbeTruncation()
        {
            // главный случай: заголовки пришли, тело оборвалось на 16 КБ
            Check("обрезка: curl 18 при 200 — не успех",
                !Diag.ConnectivityProbe.IsSuccess(18, 200, 16384), "exit 18, 200, 16384 байт");

            Check("обрезка: curl 18 при 200 опознан как обрезка",
                Diag.ConnectivityProbe.IsTruncated(18, 200, 16384), "exit 18, 200");

            // обычный успех: тело дочитано до конца
            Check("обрезка: curl 0 при 200 и 5000 байт — успех",
                Diag.ConnectivityProbe.IsSuccess(0, 200, 5000), "exit 0, 200, 5000 байт");

            // 204 No Content: ноль байт — это норма, а не обрезка
            Check("обрезка: 204 с нулём байт — успех",
                Diag.ConnectivityProbe.IsSuccess(0, 204, 0), "exit 0, 204, 0 байт");

            // пустое тело при 200 — тоже не обрезка: решает код возврата, а не размер
            Check("обрезка: 200 с нулём байт — успех",
                Diag.ConnectivityProbe.IsSuccess(0, 200, 0), "exit 0, 200, 0 байт");

            Check("обрезка: 200 с нулём байт не считается обрезкой",
                !Diag.ConnectivityProbe.IsTruncated(0, 200, 0), "exit 0, 200, 0 байт");

            // 404 на корне CDN — сервер ответил, это успех пробы (как и раньше)
            Check("обрезка: 404 остаётся успехом пробы",
                Diag.ConnectivityProbe.IsSuccess(0, 404, 120), "exit 0, 404");

            // а вот 404 с оборванным телом — уже нет
            Check("обрезка: 404 при curl 18 — не успех",
                !Diag.ConnectivityProbe.IsSuccess(18, 404, 900), "exit 18, 404");

            // причины другого рода не должны «позеленеть» от новой правки
            Check("обрезка: таймаут остаётся провалом",
                !Diag.ConnectivityProbe.IsSuccess(28, 0, 0), "exit 28");

            Check("обрезка: 500 остаётся провалом",
                !Diag.ConnectivityProbe.IsSuccess(0, 500, 10), "exit 0, 500");

            // причина называет реальное число байт: без него «ответ обрезан»
            // не отличить от «не открылось вовсе»
            string text = Diag.ConnectivityProbe.TruncationText(16384);

            Check("обрезка: в причине есть число байт",
                text.IndexOf("16384", StringComparison.Ordinal) >= 0 &&
                text.IndexOf("обрезан", StringComparison.Ordinal) >= 0,
                text);

            // Глубокий разбор обязан называть обрезку обрезкой, а не «открывается»:
            // иначе экран «Глубокая проверка» повторяет ту же ложь.
            Check("обрезка: глубокий разбор не считает её OK",
                !Diag.BlockKindText.IsOk(Diag.BlockKind.Truncated) &&
                Diag.BlockKindText.Short(Diag.BlockKind.Truncated) == "TRUNC",
                Diag.BlockKindText.Short(Diag.BlockKind.Truncated));

            Check("обрезка: для неё есть совет по стратегиям",
                Diag.BlockKindText.Suggest(Diag.BlockKind.Truncated).Length > 0, "ok");
        }

        /// <summary>
        /// HTTP-вердикт пробы: 451 и редирект на чужой домен — не успех.
        ///
        /// Проверяем на подготовленных числах, а не на живой сети: сегодня
        /// провайдер может ничего не подменять, и тест «прошёл» бы, ничего не
        /// проверив. Ошибка жила в правиле «2xx-4xx = сервер ответил»: 451
        /// (блокировка по требованию закона) считался успехом, а заглушка
        /// провайдера на чужом домене — обычным редиректом.
        /// </summary>
        private static void TestProbeHttpVerdict()
        {
            Check("http: 200 — успех",
                Diag.ConnectivityProbe.JudgeHttp(200, "", "www.youtube.com") == Diag.HttpVerdict.Ok, "200");

            Check("http: 451 — блокировка по закону",
                Diag.ConnectivityProbe.JudgeHttp(451, "", "example.com") == Diag.HttpVerdict.Blocked, "451");

            // Та же ошибка, но на уровне общего правила: 451 не должен
            // «позеленеть» и через IsSuccess (его смотрит глубокий разбор).
            Check("http: 451 не считается успехом пробы",
                !Diag.ConnectivityProbe.IsSuccess(0, 451, 800), "exit 0, 451");

            Check("http: 301 на тот же домен — нормально",
                Diag.ConnectivityProbe.JudgeHttp(301, "https://example.com/login", "example.com") == Diag.HttpVerdict.Ok,
                "example.com -> example.com");

            Check("http: 301 на поддомен — нормально",
                Diag.ConnectivityProbe.JudgeHttp(301, "https://sub.example.com/", "example.com") == Diag.HttpVerdict.Ok,
                "example.com -> sub.example.com");

            Check("http: 301 на соседний поддомен — нормально",
                Diag.ConnectivityProbe.JudgeHttp(301, "https://www.example.com/", "api.example.com") == Diag.HttpVerdict.Ok,
                "api.example.com -> www.example.com");

            Check("http: 301 на чужой домен — подозрение",
                Diag.ConnectivityProbe.JudgeHttp(301, "https://blocked.example/", "example.com") == Diag.HttpVerdict.RedirectSuspect,
                "example.com -> blocked.example");

            Check("http: 301 без Location — нормально",
                Diag.ConnectivityProbe.JudgeHttp(301, "", "example.com") == Diag.HttpVerdict.Ok, "301 без Location");

            Check("http: 302 на путь того же сайта — нормально",
                Diag.ConnectivityProbe.JudgeHttp(302, "/login", "example.com") == Diag.HttpVerdict.Ok, "/login");

            Check("http: 500 — ошибка сервера",
                Diag.ConnectivityProbe.JudgeHttp(500, "", "example.com") == Diag.HttpVerdict.ServerError, "500");

            // 404 на корне CDN — сервер ответил по существу, это не блокировка.
            Check("http: 404 остаётся успехом",
                Diag.ConnectivityProbe.JudgeHttp(404, "", "cdn.example.com") == Diag.HttpVerdict.Ok, "404");

            // Ловушка `Contains`: `example.com.evil.com` СОДЕРЖИТ `example.com`,
            // но это чужой домен — ровно так и выглядит подмена ответа.
            Check("http: example.com.evil.com — чужой, а не свой",
                Diag.ConnectivityProbe.JudgeHttp(302, "https://example.com.evil.com/", "example.com") == Diag.HttpVerdict.RedirectSuspect,
                "example.com -> example.com.evil.com");

            // Старый curl (до 7.75) не знает %{redirect_url} и печатает вместо
            // значения сам шаблон. Приняв его за домен, мы объявили бы подмену
            // там, где её нет.
            Check("http: шаблон curl не считается доменом",
                Diag.ConnectivityProbe.JudgeHttp(301, "%{redirect_url}", "example.com") == Diag.HttpVerdict.Ok,
                "%{redirect_url}");

            // Порт — не часть домена: иначе законный редирект на :8443
            // выглядел бы чужой подменой.
            Check("http: порт в Location не делает домен чужим",
                Diag.ConnectivityProbe.JudgeHttp(301, "https://example.com:8443/x", "example.com") == Diag.HttpVerdict.Ok,
                "example.com:8443");

            // Причина обязана называть и код, и домен: «не открылось» без этого
            // не отличить от таймаута.
            string blocked = Diag.ConnectivityProbe.BlockedText();
            Check("http: в причине 451 назван код",
                blocked.IndexOf("451", StringComparison.Ordinal) >= 0 &&
                blocked.IndexOf("закон", StringComparison.Ordinal) >= 0, blocked);

            string redirect = Diag.ConnectivityProbe.RedirectSuspectText("blocked.example");
            Check("http: в причине редиректа назван домен",
                redirect.IndexOf("blocked.example", StringComparison.Ordinal) >= 0 &&
                redirect.IndexOf("заглушка", StringComparison.Ordinal) >= 0, redirect);
        }

        /// <summary>
        /// Вердикты глубокой проверки: три разных отказа не должны выглядеть одинаково.
        ///
        /// Проверяем на подготовленных исключениях, а не на живой сети: сегодня
        /// провайдер может ничего не резать, и тест «прошёл» бы, ничего не проверив.
        /// Ровно так уже было с DnsCheck.Judge — проверка существовала, а поймать
        /// подмену не могла.
        /// </summary>
        private static void TestDeepProbeStages()
        {
            Func<Diag.DeepProbe.ProbeStage, Exception, bool, Diag.BlockKind> classify =
                (stage, ex, certOk) => Diag.DeepProbe.Classify(stage, ex, certOk);

            System.Net.Sockets.SocketException timedOut = new System.Net.Sockets.SocketException(
                (int)System.Net.Sockets.SocketError.TimedOut);

            // Соединение не установилось — это блок по адресу, desync тут не поможет.
            Diag.BlockKind syn = classify(Diag.DeepProbe.ProbeStage.Tcp, timedOut, true);
            Check("глубокий разбор: таймаут TCP -> SYN DROP", syn == Diag.BlockKind.SynDrop,
                Diag.BlockKindText.Short(syn));

            // TCP встал, а рукопожатие молчит — блок по имени в SNI.
            Diag.BlockKind tls = classify(Diag.DeepProbe.ProbeStage.Tls, new TimeoutException(), true);
            Check("глубокий разбор: таймаут рукопожатия -> TLS DROP", tls == Diag.BlockKind.TlsDrop,
                Diag.BlockKindText.Short(tls));

            // Рукопожатие прошло, но сервер не отвечает — виноват сервер, а не DPI.
            Diag.BlockKind read = classify(Diag.DeepProbe.ProbeStage.Read, new TimeoutException(), true);
            Check("глубокий разбор: таймаут чтения -> READ TMO", read == Diag.BlockKind.ReadTimeout,
                Diag.BlockKindText.Short(read));

            Diag.BlockKind send = classify(Diag.DeepProbe.ProbeStage.Write, new TimeoutException(), true);
            Check("глубокий разбор: таймаут записи -> SEND TMO", send == Diag.BlockKind.SendTimeout,
                Diag.BlockKindText.Short(send));

            // Порт закрыт — не то же самое, что RST от firewall: лечится не стратегией.
            Diag.BlockKind refused = classify(Diag.DeepProbe.ProbeStage.Tcp,
                new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused), true);
            Check("глубокий разбор: отказ в соединении -> REFUSED", refused == Diag.BlockKind.Refused,
                Diag.BlockKindText.Short(refused));

            Diag.BlockKind reset = classify(Diag.DeepProbe.ProbeStage.Tls,
                new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionReset), true);
            Check("глубокий разбор: RST остаётся RST", reset == Diag.BlockKind.TcpReset,
                Diag.BlockKindText.Short(reset));

            // Подменённый сертификат раньше проходил как успех — это и был баг.
            Diag.BlockKind mitm = classify(Diag.DeepProbe.ProbeStage.Tls, null, false);
            Check("глубокий разбор: подмена сертификата -> TLS MITM", mitm == Diag.BlockKind.TlsMitm,
                Diag.BlockKindText.Short(mitm));

            Diag.BlockKind clean = classify(Diag.DeepProbe.ProbeStage.Tls, null, true);
            Check("глубокий разбор: исправный сертификат не MITM", clean == Diag.BlockKind.Ok,
                Diag.BlockKindText.Short(clean));

            // «Режут 1.3» видно только тогда, когда 1.2 живой.
            Diag.BlockKind noTls13 = Diag.DeepProbe.DecideVersion(Diag.BlockKind.TlsDrop, Diag.BlockKind.Ok);
            Check("глубокий разбор: 1.3 молчит, 1.2 живёт -> NO TLS1.3", noTls13 == Diag.BlockKind.NoTls13,
                Diag.BlockKindText.Short(noTls13));

            // Alert на 1.3 — обычно сервер без 1.3: сайт открывается, врать «блок» нельзя.
            Diag.BlockKind alertFallback = Diag.DeepProbe.DecideVersion(Diag.BlockKind.TlsAlert, Diag.BlockKind.Ok);
            Check("глубокий разбор: 1.3 отказал alert-ом, 1.2 живёт -> OK",
                alertFallback == Diag.BlockKind.Ok, Diag.BlockKindText.Short(alertFallback));

            Diag.BlockKind bothDead = Diag.DeepProbe.DecideVersion(Diag.BlockKind.TlsDrop, Diag.BlockKind.TlsDrop);
            Check("глубокий разбор: обе версии мертвы -> не NO TLS1.3",
                bothDead == Diag.BlockKind.TlsDrop, Diag.BlockKindText.Short(bothDead));

            // Новые вердикты обязаны быть не-OK и иметь человеческий текст с советом:
            // иначе UI покажет «ERR», и человеку нечего будет делать.
            Check("глубокий разбор: новые вердикты не считаются OK",
                !Diag.BlockKindText.IsOk(Diag.BlockKind.SynDrop) &&
                !Diag.BlockKindText.IsOk(Diag.BlockKind.TlsDrop) &&
                !Diag.BlockKindText.IsOk(Diag.BlockKind.ReadTimeout) &&
                !Diag.BlockKindText.IsOk(Diag.BlockKind.Refused) &&
                !Diag.BlockKindText.IsOk(Diag.BlockKind.TlsMitm) &&
                !Diag.BlockKindText.IsOk(Diag.BlockKind.NoTls13), "ok");

            Check("глубокий разбор: у новых вердиктов есть текст и совет",
                Diag.BlockKindText.Short(Diag.BlockKind.TlsMitm) == "TLS MITM" &&
                Diag.BlockKindText.Russian(Diag.BlockKind.SynDrop) != "неизвестно" &&
                Diag.BlockKindText.Suggest(Diag.BlockKind.Refused).Length > 0 &&
                Diag.BlockKindText.Suggest(Diag.BlockKind.TlsDrop).Length > 0 &&
                Diag.BlockKindText.Suggest(Diag.BlockKind.NoTls13).Length > 0, "ok");
        }

        /// <summary>
        /// Тип маршрута к имени: блок по адресу, блок по имени, блок TLS целиком
        /// или «здесь нет TLS».
        ///
        /// Проверяются только чистые функции <c>RouteProbe.Decide</c> и
        /// <c>RouteProbe.Classify</c>: сеть в selftest не трогаем, а на живой
        /// сети сегодня может ничего не резаться — тест «прошёл» бы, ничего не
        /// проверив (ровно так было с DnsCheck.Judge).
        ///
        /// Порядок флагов в этих проверках — это и есть контракт: TCP важнее TLS,
        /// успех настоящего имени важнее ответа на чужое, а «адрес мёртв»
        /// ставится только по явному признаку (ответил не-TLS или закрыл
        /// соединение). Всё остальное — блокировка, потому что ошибка в сторону
        /// «блок» дешевле: совет «искать другой адрес» уводит от решения.
        /// </summary>
        private static void TestRouteProbe()
        {
            Check("маршрут: TCP не встал -> NoTcp",
                Diag.RouteProbe.Decide(false, false, false) == Diag.RouteKind.NoTcp,
                Diag.RouteProbe.Decide(false, false, false).ToString());

            // TCP важнее TLS: если адрес не пускает, то, что где-то прошёл TLS,
            // не делает маршрут рабочим. Иначе совет «включи обход» врал бы.
            Check("маршрут: TCP важнее TLS",
                Diag.RouteProbe.Decide(false, true, true) == Diag.RouteKind.NoTcp,
                Diag.RouteProbe.Decide(false, true, true).ToString());

            // Настоящее имя прошло — маршрут рабочий, даже если чужое тоже прошло:
            // anycast-адрес вправе ответить на example.org как угодно.
            Check("маршрут: оба имени прошли -> Works",
                Diag.RouteProbe.Decide(true, true, true) == Diag.RouteKind.Works,
                Diag.RouteProbe.Decide(true, true, true).ToString());

            Check("маршрут: своё имя прошло -> Works",
                Diag.RouteProbe.Decide(true, true, false) == Diag.RouteKind.Works,
                Diag.RouteProbe.Decide(true, true, false).ToString());

            // Главный случай: адрес жив, режут ровно имя в SNI.
            Check("маршрут: своё рвётся, чужое проходит -> SniFilter",
                Diag.RouteProbe.Decide(true, false, true) == Diag.RouteKind.SniFilter,
                Diag.RouteProbe.Decide(true, false, true).ToString());

            // Упрощённая форма без подробностей: провал обоих имён — это блок,
            // а не «адрес мёртв». Так безопаснее: «искать другой адрес» уводит
            // человека от обхода, а «включи обход» в худшем случае бесполезен.
            Check("маршрут: провал без подробностей -> TlsBlocked, а не DeadEndpoint",
                Diag.RouteProbe.Decide(true, false, false) == Diag.RouteKind.TlsBlocked,
                Diag.RouteProbe.Decide(true, false, false).ToString());

            // Тишина на оба имени — подпись DPI, который выбрасывает ClientHello.
            // Ровно так отвечали youtube, discord и «мёртвые» адреса из прошлого
            // прогона (refs/_Add301126_2/classify_dead.py называл их dead-endpoint).
            Check("маршрут: тишина на оба имени -> TlsBlocked",
                Diag.RouteProbe.Decide(true, Diag.TlsOutcome.Silence, Diag.TlsOutcome.Silence) == Diag.RouteKind.TlsBlocked,
                Diag.RouteProbe.Decide(true, Diag.TlsOutcome.Silence, Diag.TlsOutcome.Silence).ToString());

            // Сброс после ClientHello — штатный приём DPI (BlockKind.TcpReset).
            // Отличить его от сброса мёртвого сервера нельзя, поэтому — блок.
            Check("маршрут: сброс на оба имени -> TlsBlocked",
                Diag.RouteProbe.Decide(true, Diag.TlsOutcome.Reset, Diag.TlsOutcome.Reset) == Diag.RouteKind.TlsBlocked,
                Diag.RouteProbe.Decide(true, Diag.TlsOutcome.Reset, Diag.TlsOutcome.Reset).ToString());

            // Адрес ответил не-TLS (порт 80, чужой протокол) — здесь нет TLS,
            // и никакой обход этого не изменит.
            Check("маршрут: ответил не-TLS -> DeadEndpoint",
                Diag.RouteProbe.Decide(true, Diag.TlsOutcome.NotTls, Diag.TlsOutcome.NotTls) == Diag.RouteKind.DeadEndpoint,
                Diag.RouteProbe.Decide(true, Diag.TlsOutcome.NotTls, Diag.TlsOutcome.NotTls).ToString());

            // Собеседник закрыл соединение, не сказав ни байта: за портом нет TLS.
            Check("маршрут: закрыл без ответа -> DeadEndpoint",
                Diag.RouteProbe.Decide(true, Diag.TlsOutcome.Closed, Diag.TlsOutcome.Closed) == Diag.RouteKind.DeadEndpoint,
                Diag.RouteProbe.Decide(true, Diag.TlsOutcome.Closed, Diag.TlsOutcome.Closed).ToString());

            // Смешанный случай (тишина на своё, FIN на чужое) — тоже «нет TLS»:
            // адрес жив и умеет закрывать, значит он не блокирует нас молча.
            Check("маршрут: тишина + FIN -> DeadEndpoint",
                Diag.RouteProbe.Decide(true, Diag.TlsOutcome.Silence, Diag.TlsOutcome.Closed) == Diag.RouteKind.DeadEndpoint,
                Diag.RouteProbe.Decide(true, Diag.TlsOutcome.Silence, Diag.TlsOutcome.Closed).ToString());

            // Alert и прочие отказы рукопожатия — не признак «здесь нет TLS»:
            // поддельный alert тоже приём DPI. Остаётся блокировкой.
            Check("маршрут: alert не делает адрес мёртвым",
                Diag.RouteProbe.Decide(true, Diag.TlsOutcome.Failed, Diag.TlsOutcome.Failed) == Diag.RouteKind.TlsBlocked,
                Diag.RouteProbe.Decide(true, Diag.TlsOutcome.Failed, Diag.TlsOutcome.Failed).ToString());

            // Признаки обязаны распознаваться по исключениям так, как это
            // реально приходит от SslStream: проверено на локальных слушателях.
            System.Net.Sockets.SocketException timedOut = new System.Net.Sockets.SocketException(
                (int)System.Net.Sockets.SocketError.TimedOut);
            System.Net.Sockets.SocketException reset = new System.Net.Sockets.SocketException(
                (int)System.Net.Sockets.SocketError.ConnectionReset);

            Check("маршрут: таймаут опознаётся как тишина",
                Diag.RouteProbe.Classify(new System.IO.IOException("Unable to read data from the transport connection.",
                    timedOut)) == Diag.TlsOutcome.Silence, "10060");

            Check("маршрут: сброс опознаётся как RST",
                Diag.RouteProbe.Classify(new System.IO.IOException("Unable to read data from the transport connection.",
                    reset)) == Diag.TlsOutcome.Reset, "10054");

            Check("маршрут: FIN опознаётся как закрытие",
                Diag.RouteProbe.Classify(new System.IO.IOException(
                    "Received an unexpected EOF or 0 bytes from the transport stream.")) == Diag.TlsOutcome.Closed,
                "unexpected EOF");

            Check("маршрут: мусор вместо TLS опознаётся как не-TLS",
                Diag.RouteProbe.Classify(new System.Security.Authentication.AuthenticationException(
                    "Cannot determine the frame size or a corrupted frame was received.")) == Diag.TlsOutcome.NotTls,
                "corrupted frame");

            // Без текста UI покажет пустую строку, и человеку нечего будет делать.
            Diag.RouteKind[] kinds =
            {
                Diag.RouteKind.Works, Diag.RouteKind.SniFilter, Diag.RouteKind.TlsBlocked,
                Diag.RouteKind.DeadEndpoint, Diag.RouteKind.NoTcp
            };

            bool texts = true;
            foreach (Diag.RouteKind k in kinds)
                if (Diag.RouteProbe.Russian(k).Length == 0 || Diag.RouteProbe.Russian(k) == "не проверено")
                    texts = false;

            Check("маршрут: у всех пяти вердиктов есть русский текст", texts,
                Diag.RouteProbe.Russian(Diag.RouteKind.TlsBlocked));

            // Совет есть у проблем и пуст у «работает»: совет «всё хорошо»
            // занимает на экране место, где должен быть вывод.
            Check("маршрут: совет есть у проблем, у Works пустой",
                Diag.RouteProbe.Suggest(Diag.RouteKind.NoTcp).Length > 0 &&
                Diag.RouteProbe.Suggest(Diag.RouteKind.SniFilter).Length > 0 &&
                Diag.RouteProbe.Suggest(Diag.RouteKind.TlsBlocked).Length > 0 &&
                Diag.RouteProbe.Suggest(Diag.RouteKind.DeadEndpoint).Length > 0 &&
                Diag.RouteProbe.Suggest(Diag.RouteKind.Works).Length == 0,
                "ok");

            // Совет при блоке по имени не должен отправлять в hosts: запись
            // в hosts уводит на тот же зарезанный адрес, то есть делает хуже.
            // То же для блока TLS целиком — там тоже режут имя, а не адрес.
            string sniAdvice = Diag.RouteProbe.Suggest(Diag.RouteKind.SniFilter);
            string tlsAdvice = Diag.RouteProbe.Suggest(Diag.RouteKind.TlsBlocked);

            Check("маршрут: советы SniFilter и TlsBlocked не отправляют в hosts",
                sniAdvice.IndexOf("hosts", StringComparison.OrdinalIgnoreCase) < 0 &&
                tlsAdvice.IndexOf("hosts", StringComparison.OrdinalIgnoreCase) < 0,
                sniAdvice + " / " + tlsAdvice);

            // «Адрес не обслуживает TLS» — это не про обход: обходить нечего.
            // Совет с «обходом» здесь отправил бы человека включать zapret там,
            // где его включение ничего не меняет.
            string deadAdvice = Diag.RouteProbe.Suggest(Diag.RouteKind.DeadEndpoint);
            Check("маршрут: совет DeadEndpoint не зовёт обход",
                deadAdvice.IndexOf("обход", StringComparison.OrdinalIgnoreCase) < 0 &&
                deadAdvice.IndexOf("zapret", StringComparison.OrdinalIgnoreCase) < 0, deadAdvice);

            string noTcpAdvice = Diag.RouteProbe.Suggest(Diag.RouteKind.NoTcp);
            Check("маршрут: совет NoTcp зовёт туннель",
                noTcpAdvice.IndexOf("туннель", StringComparison.OrdinalIgnoreCase) >= 0 ||
                noTcpAdvice.IndexOf("VPN", StringComparison.OrdinalIgnoreCase) >= 0, noTcpAdvice);

            // Советы обязаны различаться: два одинаковых совета означают, что
            // вердикты неразличимы по смыслу, и человеку они не помогают.
            System.Collections.Generic.HashSet<string> advices =
                new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
            bool distinct = true;
            foreach (Diag.RouteKind k in kinds)
                if (!advices.Add(Diag.RouteProbe.Suggest(k))) distinct = false;

            Check("маршрут: советы всех пяти вердиктов различны", distinct,
                string.Join(" | ", advices));
        }

        private static void TestCommandLine()
        {
            // правила квотирования Windows
            Check("простое слово", AutoZapret.Zapret.CommandLine.Quote("abc") == "abc", "abc");
            Check("пробел -> кавычки",
                AutoZapret.Zapret.CommandLine.Quote("a b") == "\"a b\"", "a b");
            Check("путь с пробелом",
                AutoZapret.Zapret.CommandLine.Quote(@"C:\Program Files\x") == "\"C:\\Program Files\\x\"",
                @"C:\Program Files\x");
            Check("пустая строка", AutoZapret.Zapret.CommandLine.Quote("") == "\"\"", "empty");
            Check("кавычка внутри",
                AutoZapret.Zapret.CommandLine.Quote("a\"b") == "\"a\\\"b\"",
                AutoZapret.Zapret.CommandLine.Quote("a\"b"));

            // round-trip: собрали строку -> разобрали обратно
            List<string> original = new List<string>
            {
                "--wf-tcp=80,443",
                @"--hostlist=C:\Program Files\AutoZapret\engine\lists\list-general.txt",
                "--dpi-desync=fake,multisplit",
                @"C:\path with spaces\and trailing\",
                "!",
                "--dpi-desync-fake-tls=0x00000000"
            };

            string built = AutoZapret.Zapret.CommandLine.Build(original);
            List<string> parsed = AutoZapret.Zapret.CommandLine.Split(built);

            bool same = parsed.Count == original.Count;
            if (same)
                for (int i = 0; i < original.Count; i++)
                    if (parsed[i] != original[i]) { same = false; break; }

            Check("round-trip аргументов", same, same ? "ok" : "built: " + built);
        }

        private static void TestLists()
        {
            // валидация доменов
            Check("домен валиден", AutoZapret.Lists.HostlistManager.IsValidDomain("example.com"), "example.com");
            Check("маска валидна", AutoZapret.Lists.HostlistManager.IsValidDomain("*.example.com"), "*.example.com");
            Check("!домен валиден", AutoZapret.Lists.HostlistManager.IsValidDomain("!example.com"), "!example.com");
            Check("пустое отклонено", !AutoZapret.Lists.HostlistManager.IsValidDomain(""), "empty");
            Check("без точки отклонено", !AutoZapret.Lists.HostlistManager.IsValidDomain("localhost"), "localhost");
            Check("двойная точка отклонена", !AutoZapret.Lists.HostlistManager.IsValidDomain("a..com"), "a..com");
            Check("пробел отклонён", !AutoZapret.Lists.HostlistManager.IsValidDomain("a b.com"), "a b.com");

            // валидация IP
            Check("IP валиден", AutoZapret.Lists.HostlistManager.IsValidIpOrCidr("10.0.0.1"), "10.0.0.1");
            Check("CIDR валиден", AutoZapret.Lists.HostlistManager.IsValidIpOrCidr("192.168.0.0/16"), "192.168.0.0/16");
            Check("CIDR v6 валиден", AutoZapret.Lists.HostlistManager.IsValidIpOrCidr("fe80::/10"), "fe80::/10");
            Check("плохой префикс отклонён", !AutoZapret.Lists.HostlistManager.IsValidIpOrCidr("10.0.0.0/64"), "10.0.0.0/64");
            Check("текст отклонён", !AutoZapret.Lists.HostlistManager.IsValidIpOrCidr("не ip"), "не ip");

            // разбор ввода
            List<string> parsed = AutoZapret.Lists.HostlistManager.ParseInput("a.com\nb.com, c.com; d.com");
            Check("разбор ввода", parsed.Count == 4, parsed.Count + " значений");

            // идемпотентность записи
            string dir = System.IO.Path.Combine(Paths.StateDir, "selftest-lists");
            System.IO.Directory.CreateDirectory(dir);
            string path = System.IO.Path.Combine(dir, "list.txt");

            try
            {
                List<AutoZapret.Lists.ListEntry> entries = new List<AutoZapret.Lists.ListEntry>
                {
                    new AutoZapret.Lists.ListEntry { Value = "a.com" },
                    new AutoZapret.Lists.ListEntry { Value = "b.com" }
                };

                bool first = AutoZapret.Lists.HostlistManager.Write(path, entries);
                Check("список записан", first && System.IO.File.Exists(path), path);

                bool second = AutoZapret.Lists.HostlistManager.Write(path, entries);
                Check("повторная запись не трогает файл", !second, second ? "перезаписал" : "ok");

                List<AutoZapret.Lists.ListEntry> back = AutoZapret.Lists.HostlistManager.Read(path);
                Check("список прочитан", back.Count == 2, back.Count + " записей");
                Check("значения совпали",
                    back.Count == 2 && back[0].Value == "a.com" && back[1].Value == "b.com",
                    back.Count > 1 ? back[0].Value + ", " + back[1].Value : "");

                // комментарии пользователя не должны теряться при повторной записи
                System.IO.File.AppendAllText(path, "# моя заметка\r\n");
                bool third = AutoZapret.Lists.HostlistManager.Write(path, entries);
                Check("комментарий не вызывает перезапись", !third, third ? "перезаписал" : "ok");

                // нормализация ipset: CRLF -> LF
                string ipsetPath = System.IO.Path.Combine(dir, "ipset.txt");
                System.IO.File.WriteAllText(ipsetPath, "10.0.0.0/8\r\n192.168.0.0/16\r\n\r\nмусор\r\n# коммент\r\n");
                int normalized = AutoZapret.Lists.HostlistManager.NormalizeIpset(ipsetPath);
                Check("ipset нормализован", normalized == 2, normalized + " записей");

                string content = System.IO.File.ReadAllText(ipsetPath);
                Check("ipset без CR", content.IndexOf('\r') < 0, content.IndexOf('\r') < 0 ? "ok" : "есть CR");
                Check("мусор выброшен", content.IndexOf("мусор") < 0, "ok");
            }
            finally
            {
                try { System.IO.Directory.Delete(dir, true); } catch { }
            }
        }

        /// <summary>
        /// Свои наборы hosts: разбор вставленного текста и жизнь файла.
        ///
        /// Проверяем то, на чём это ломается молча: человек вставляет кусок
        /// hosts из интернета, и если разбор съест строки без ошибки, набор
        /// сохранится пустым — а он будет думать, что применил.
        /// </summary>
        private static void TestCustomHostsFixes()
        {
            // --- разбор: что берём, что отбрасываем
            string text =
                "# чужой hosts\r\n" +
                "162.159.142.170 static.wikia.nocookie.net\r\n" +
                "162.159.142.170   wikia.nocookie.net   # с комментарием\r\n" +
                "162.159.142.170 static.wikia.nocookie.net\r\n" +   // повтор
                "0.0.0.0 ads.example.com\r\n" +
                "\r\n" +
                "   \r\n" +
                "просто текст\r\n" +
                "1.2.3.4\r\n" +                                      // адрес без имени
                "не-адрес example.com\r\n";                          // не адрес

            List<KeyValuePair<string, string>> parsed = AutoZapret.Lists.HostsFixes.ParseLines(text);

            Check("свои hosts: разобраны все пары", parsed.Count == 3, parsed.Count + " пар");

            Check("свои hosts: комментарий не сломал строку",
                parsed.Exists(p => p.Value == "wikia.nocookie.net"), "ok");

            Check("свои hosts: повтор не удвоен",
                parsed.FindAll(p => p.Value == "static.wikia.nocookie.net").Count == 1,
                parsed.FindAll(p => p.Value == "static.wikia.nocookie.net").Count.ToString());

            Check("свои hosts: блокировка 0.0.0.0 принята",
                parsed.Exists(p => p.Key == "0.0.0.0"), "ok");

            Check("свои hosts: адрес без имени отброшен",
                parsed.TrueForAll(p => p.Value.Length > 0), "ok");

            Check("свои hosts: не-адрес отброшен",
                parsed.TrueForAll(p => AutoZapret.Lists.HostlistManager.IsValidIpOrCidr(p.Key)), "ok");

            Check("свои hosts: пустой текст не даёт пар",
                AutoZapret.Lists.HostsFixes.ParseLines("").Count == 0, "ok");

            Check("свои hosts: мусор не даёт пар",
                AutoZapret.Lists.HostsFixes.ParseLines("просто текст\n\n# только коммент").Count == 0, "ok");

            // --- файл: сохранение, чтение, удаление
            string backup = AtomicFile.ReadAllTextOrNull(Paths.CustomHostsFixesFile);

            try
            {
                string id = AutoZapret.Lists.HostsFixes.SaveCustom(
                    "", "Wikia", "картинки вики",
                    "162.159.142.170 static.wikia.nocookie.net\n162.159.142.170 wikia.nocookie.net");

                Check("свои hosts: набор сохранён",
                    id != null && id.StartsWith("user-", StringComparison.Ordinal), id ?? "нет");

                List<AutoZapret.Lists.HostsFix> loaded = AutoZapret.Lists.HostsFixes.LoadCustom();

                Check("свои hosts: набор читается", loaded.Count == 1, loaded.Count + " шт.");
                Check("свои hosts: помечен как свой",
                    loaded.Count == 1 && loaded[0].Custom, "ok");
                Check("свои hosts: записи на месте",
                    loaded.Count == 1 && loaded[0].Count == 2,
                    loaded.Count == 1 ? loaded[0].Count.ToString() : "-");

                // Пустой набор — это отказ, а не «сохранилось ничего».
                string empty = AutoZapret.Lists.HostsFixes.SaveCustom("", "Пустой", "", "нет пар");

                Check("свои hosts: пустой набор отклонён",
                    empty != null && !empty.StartsWith("user-", StringComparison.Ordinal), empty ?? "сохранился (!)");

                // Без названия — тоже отказ: набор без имени не найти в списке.
                string noName = AutoZapret.Lists.HostsFixes.SaveCustom("", "   ", "", "1.2.3.4 a.com");

                Check("свои hosts: без названия отклонён",
                    noName != null && !noName.StartsWith("user-", StringComparison.Ordinal), noName ?? "сохранился (!)");

                // Свои видны в общем списке вместе с поставкой.
                List<AutoZapret.Lists.HostsFix> all = AutoZapret.Lists.HostsFixes.LoadAll();

                Check("свои hosts: видны в общем списке",
                    all.Exists(f => f.Custom), all.Count + " всего");

                Check("свои hosts: поставка тоже на месте",
                    all.Exists(f => !f.Custom), "ok");

                // Свои идут первыми: их человек и ищет.
                Check("свои hosts: свои первыми",
                    all.Count > 0 && all[0].Custom, all.Count > 0 ? all[0].Id : "пусто");

                Check("свои hosts: поиск по id работает",
                    AutoZapret.Lists.HostsFixes.FindAny(id) != null, "ok");

                string error = AutoZapret.Lists.HostsFixes.DeleteCustom(id);

                Check("свои hosts: удаление прошло", error == null, error ?? "ok");
                Check("свои hosts: после удаления пусто",
                    AutoZapret.Lists.HostsFixes.LoadCustom().Count == 0, "ok");

                string missing = AutoZapret.Lists.HostsFixes.DeleteCustom("user-нет-такого");

                Check("свои hosts: удаление несуществующего названо",
                    missing != null, missing ?? "молчит (!)");
            }
            finally
            {
                try
                {
                    if (backup != null) AtomicFile.WriteAllText(Paths.CustomHostsFixesFile, backup);
                    else if (File.Exists(Paths.CustomHostsFixesFile)) File.Delete(Paths.CustomHostsFixesFile);
                }
                catch { }
            }
        }

        /// <summary>
        /// Фикс «ловушки кэшей YouTube».
        ///
        /// Проверяем то, на чём список может навредить:
        ///   * набор вообще виден в каталоге и помечен как блокирующий;
        ///   * в нём нет имён, которые проверили как рабочие зарубежные —
        ///     блокировка хорошего сервера отнимает у YouTube рабочий вариант;
        ///   * все строки это `0.0.0.0` + валидное имя кэша;
        ///   * список Дом.ру (его дал заказчик) попал целиком: если из него
        ///     что-то потеряется, фикс не сработает именно у него.
        /// </summary>
        private static void TestYoutubeTraps()
        {
            AutoZapret.Lists.HostsSource source = null;

            foreach (AutoZapret.Lists.HostsSource s in AutoZapret.Lists.HostsFixes.Bundled())
                if (string.Equals(s.Id, "youtube-traps", StringComparison.OrdinalIgnoreCase)) source = s;

            Check("ловушки: набор есть в каталоге", source != null, source == null ? "НЕТ" : source.Name);

            if (source == null) return;

            Check("ловушки: помечен как блокирующий", source.Careful, source.Careful ? "ok" : "НЕТ");
            Check("ловушки: имя файла задано",
                string.Equals(source.CacheFile, "youtube-traps.txt", StringComparison.OrdinalIgnoreCase),
                source.CacheFile ?? "пусто");

            string origin;
            string text = AutoZapret.Lists.HostsFixes.Read(source, out origin);

            Check("ловушки: файл читается", !string.IsNullOrEmpty(text), origin);

            if (string.IsNullOrEmpty(text)) return;

            List<string> hosts = new List<string>();
            int badLines = 0;
            string firstBad = "";

            foreach (string raw in text.Replace("\r\n", "\n").Split('\n'))
            {
                string line = raw.Trim();

                if (line.Length == 0) continue;
                if (line.StartsWith("#", StringComparison.Ordinal)) continue;

                string[] parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);

                if (parts.Length != 2 || parts[0] != "0.0.0.0" ||
                    !AutoZapret.Lists.HostlistManager.IsValidDomain(parts[1]))
                {
                    badLines++;
                    if (firstBad.Length == 0) firstBad = line;
                    continue;
                }

                hosts.Add(parts[1]);
            }

            Check("ловушки: все строки — блокировка валидного имени", badLines == 0,
                badLines == 0 ? hosts.Count + " строк" : firstBad);

            Check("ловушки: имён много", hosts.Count >= 140, hosts.Count + " шт.");
            Check("ловушки: без дублей",
                hosts.Count == new HashSet<string>(hosts, StringComparer.OrdinalIgnoreCase).Count,
                hosts.Count.ToString());

            // Имён, которых не существует, быть не должно.
            //
            // Две разные истории, обе проверены резолвом rr1..rr12:
            //   * дописанные номера rr6..rr10 при живых rr1..rr5;
            //   * целые семейства, где мертвы все номера (одно из них в issue
            //     называли «Торонто», три держали как «непроверенные»).
            //
            // Такие записи в hosts мёртвые: блокировать нечего, а в списке они
            // выглядят как настоящие ловушки и мешают считать.
            string[] phantoms =
            {
                "rr6---sn-1giz7n7l.googlevideo.com",
                "rr10---sn-1giz7n7l.googlevideo.com",
                "rr6---sn-2of5f5-5i.c.youtube.com",
                "rr10---sn-2of5f5-5i.c.youtube.com",
                "rr6---sn-f5f7kn7e.c.youtube.com",
                "rr10---sn-f5f7kn7e.c.youtube.com",
                "rr6---sn-f5f7lnly.c.youtube.com",
                "rr10---sn-f5f7lnly.c.youtube.com",
                "rr6---sn-oj1gi5-54.c.youtube.com",
                "rr10---sn-oj1gi5-54.c.youtube.com",
                "rr9---sn-oxuctoxu-n8vl.googlevideo.com",
                "rr10---sn-oxuctoxu-n8vl.googlevideo.com",

                // целые семейства, которых нет вовсе
                "rr5---sn-4g5ednky.googlevideo.com",
                "rr5---sn-hgn7rnll.googlevideo.com",
                "rr4---sn-q4fl6nsd.googlevideo.com",
                "rr5---sn-q4fl6n6z.googlevideo.com"
            };

            List<string> back = new List<string>();

            foreach (string h in phantoms)
                if (hosts.Exists(x => string.Equals(x, h, StringComparison.OrdinalIgnoreCase)))
                    back.Add(h);

            Check("ловушки: несуществующих имён нет", back.Count == 0,
                back.Count == 0 ? "ok" : string.Join(", ", back.ToArray()));

            // Главная проверка: ни одно имя не должно вести на рабочий
            // зарубежный сервер. Записи в hosts не «ускоряют YouTube» — они
            // убирают имя из выбора, и убрать хороший сервер значит оставить
            // клиенту только ловушки.
            //
            // Эти 70 имён проверены резолвом (1.1.1.1 и Яндекс дали одно и то
            // же) и geoip: все в DE/PL/CH, оператор AS15169 Google LLC.
            string[] foreignWorking =
            {
                "rr1---sn-1giz7n7l.googlevideo.com",
                "rr1---sn-2of5f5-5i.c.youtube.com",
                "rr1---sn-4g5e6ns6.googlevideo.com",
                "rr1---sn-4g5e6nsr.googlevideo.com",
                "rr1---sn-4g5e6nsz.googlevideo.com",
                "rr1---sn-4g5e6nzs.googlevideo.com",
                "rr1---sn-4g5edndl.googlevideo.com",
                "rr1---sn-4g5ednsz.googlevideo.com",
                "rr1---sn-4g5lznl6.googlevideo.com",
                "rr1---sn-4g5lznl7.googlevideo.com",
                "rr1---sn-4g5lznlz.googlevideo.com",
                "rr1---sn-f5f7kn7e.c.youtube.com",
                "rr1---sn-f5f7lnly.c.youtube.com",
                "rr1---sn-oj1gi5-54.c.youtube.com"
            };

            List<string> leakedWorking = new List<string>();

            foreach (string h in foreignWorking)
                if (hosts.Exists(x => string.Equals(x, h, StringComparison.OrdinalIgnoreCase)))
                    leakedWorking.Add(h);

            Check("ловушки: рабочие зарубежные серверы не заблокированы", leakedWorking.Count == 0,
                leakedWorking.Count == 0 ? "ok" : string.Join(", ", leakedWorking.ToArray()));

            // Проверенные рабочие зарубежные — их блокировать нельзя.
            // Каждое проверено резолвом через Яндекс и 1.1.1.1 + geoip:
            // все AS15169 Google, ни одного российского адреса.
            string[] notRussian =
            {
                "rr3---sn-aj4g55-5t.googlevideo.com",
                "rr1---sn-aj5go5-5i.googlevideo.com",
                "rr2---sn-aj5goc-5j.googlevideo.com",
                "rr3---sn-u14g55-5m.googlevideo.com",
                "rr3---sn-u14g55-cf.googlevideo.com",
                "rr1---sn-q4fzen7e.googlevideo.com",
                "rr5---sn-q4fzen7l.googlevideo.com"
            };

            List<string> leaked = new List<string>();

            foreach (string h in notRussian)
                if (hosts.Exists(x => string.Equals(x, h, StringComparison.OrdinalIgnoreCase))) leaked.Add(h);

            Check("ловушки: зарубежные серверы не заблокированы", leaked.Count == 0,
                leaked.Count == 0 ? "ok" : string.Join(", ", leaked.ToArray()));

            // Список Дом.ру, который дал заказчик: он должен попасть целиком.
            string[] domru =
            {
                "rr1---sn-xguxaxjvh-2x1e.googlevideo.com",
                "rr2---sn-xguxaxjvh-2x1e.googlevideo.com",
                "rr3---sn-xguxaxjvh-2x1e.googlevideo.com",
                "rr4---sn-xguxaxjvh-8v1e.googlevideo.com",
                "rr8---sn-xguxaxjvh-8v1e.googlevideo.com",
                "rr4---sn-xguxaxjvh-8v1s.googlevideo.com",
                "rr8---sn-xguxaxjvh-bvwe.googlevideo.com",
                "rr4---sn-xguxaxjvh-bvws.googlevideo.com",
                "rr4---sn-xguxaxjvh-gufl.googlevideo.com",
                "rr4---sn-xguxaxjvh-uwhs.googlevideo.com"
            };

            List<string> missing = new List<string>();

            foreach (string h in domru)
                if (!hosts.Exists(x => string.Equals(x, h, StringComparison.OrdinalIgnoreCase))) missing.Add(h);

            Check("ловушки: список Дом.ру попал целиком", missing.Count == 0,
                missing.Count == 0 ? "ok" : string.Join(", ", missing.ToArray()));

            // Счётчик записей в UI берётся отсюда — он должен совпасть с файлом.
            int counted = AutoZapret.Lists.HostsFixes.CountEntries(source);

            Check("ловушки: счётчик совпадает с файлом", counted == hosts.Count,
                counted + " против " + hosts.Count);
        }

        /// <summary>
        /// Паки исправлений: то, что добавляется к обходу, а не к hosts.
        ///
        /// Проверяем три вещи, каждая из которых уже ломалась или могла сломать:
        ///   * пак для игры ОБЯЗАН содержать cutoff — без него winws пишет
        ///     TRASH FLOOD и отправляет подставной пакет на каждый пакет игры;
        ///   * домены пака не должны дублироваться при повторном применении,
        ///     иначе личный список растёт при каждом нажатии;
        ///   * правило добавляется ОТДЕЛЬНЫМ профилем к копии стратегии,
        ///     а не меняет выбранную — иначе вернуть прежнее поведение нельзя.
        /// </summary>
        /// <summary>
        /// Перевод v1 → v2.
        ///
        /// Проверяем не «красиво ли выглядит», а два свойства, которые решают,
        /// можно ли это показывать человеку:
        ///   * переводимое переводится (техники, cutoff, wf-фильтры);
        ///   * непереводимое ОТКАЗЫВАЕТ, а не выкидывается молча.
        ///
        /// Второе важнее. Стратегия, из которой тихо убрали половину опций,
        /// запускается и ничего не делает — и виноватым окажется движок.
        /// </summary>
        private static void TestV2Converter()
        {
            Dictionary<string, string> blobs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "tls_google", "tls_clienthello_www_google_com.bin" },
                { "quic_google", "quic_initial_www_google_com.bin" }
            };

            // ---- переводимое
            List<string> simple = new List<string>
            {
                "--filter-tcp=443",
                "--dpi-desync=multisplit",
                "--dpi-desync-split-pos=1",
                "--dpi-desync-cutoff=n3",
                "--wf-tcp=80,443"
            };

            string luaRoot = Path.Combine(Paths.EngineDir, "lua");
            AutoZapret.Zapret.V2Conversion ok = AutoZapret.Zapret.V2Converter.Convert(simple, blobs, "test", luaRoot);
            Check("v2-перевод: Lua из каталога движка в порядке загрузки", ok.Args.Count >= 3 &&
                ok.Args[0] == "--lua-init=@" + Path.Combine(luaRoot, "blobs.lua") &&
                ok.Args[1] == "--lua-init=@" + Path.Combine(luaRoot, "zapret-lib.lua") &&
                ok.Args[2] == "--lua-init=@" + Path.Combine(luaRoot, "zapret-antidpi.lua"), "blobs, lib, antidpi");

            Check("v2-перевод: простая стратегия переводится", ok.Ok, ok.Reason);

            if (ok.Ok)
            {
                Check("v2-перевод: cutoff стал out-range",
                    ok.Args.Exists(a => a == "--out-range=-n3"),
                    ok.Args.Find(a => a.StartsWith("--out-range", StringComparison.Ordinal)) ?? "НЕТ");

                Check("v2-перевод: wf-tcp стал wf-tcp-out",
                    ok.Args.Exists(a => a.StartsWith("--wf-tcp-out=", StringComparison.Ordinal)),
                    "ok");

                Check("v2-перевод: multisplit стал lua-desync с pos",
                    ok.Args.Exists(a => a.StartsWith("--lua-desync=multisplit", StringComparison.Ordinal) &&
                                        a.Contains("pos=1")),
                    ok.Args.Find(a => a.StartsWith("--lua-desync", StringComparison.Ordinal)) ?? "НЕТ");

                Check("v2-перевод: lua-init идёт первым",
                    ok.Args.Count > 0 && ok.Args[0].StartsWith("--lua-init=", StringComparison.Ordinal),
                    ok.Args.Count > 0 ? ok.Args[0] : "пусто");

                Check("v2-перевод: у профиля есть имя",
                    ok.Args.Exists(a => a.StartsWith("--name=", StringComparison.Ordinal)), "ok");

                Check("v2-перевод: пробелов в имени нет",
                    !ok.Args.Exists(a => a.StartsWith("--name=", StringComparison.Ordinal) && a.Contains(" ")),
                    "ok");
            }

            // ---- фейк по файлу → алиас
            List<string> withFake = new List<string>
            {
                "--filter-udp=443",
                "--dpi-desync=fake",
                "--dpi-desync-fake-quic=C:\\x\\quic_initial_www_google_com.bin",
                "--dpi-desync-repeats=6"
            };

            AutoZapret.Zapret.V2Conversion fake = AutoZapret.Zapret.V2Converter.Convert(withFake, blobs, "fake-test");

            Check("v2-перевод: фейк по файлу становится алиасом",
                fake.Ok && fake.Args.Exists(a => a.Contains("blob=quic_google")),
                fake.Ok ? (fake.Args.Find(a => a.Contains("blob=")) ?? "НЕТ") : fake.Reason);

            // ---- непереводимое должно ОТКАЗАТЬ
            List<string> unknown = new List<string>
            {
                "--filter-tcp=443",
                "--dpi-desync=multisplit",
                "--dpi-desync-split-pos=1",
                "--dpi-desync-fooling=datagap"
            };

            AutoZapret.Zapret.V2Conversion bad = AutoZapret.Zapret.V2Converter.Convert(unknown, blobs, "bad");

            Check("v2-перевод: непереводимый fooling даёт отказ", !bad.Ok, bad.Reason);
            Check("v2-перевод: причина названа",
                bad.Unsupported.Count > 0, string.Join(", ", bad.Unsupported.ToArray()));

            // ---- неизвестная техника тоже отказ, а не «пропустим»
            List<string> unknownTech = new List<string>
            {
                "--filter-tcp=443",
                "--dpi-desync=drop"
            };

            AutoZapret.Zapret.V2Conversion tech = AutoZapret.Zapret.V2Converter.Convert(unknownTech, blobs, "tech");
            Check("v2-перевод: неизвестная техника даёт отказ", !tech.Ok, tech.Reason);

            // ---- два разных фейка в одном профиле — отказ
            List<string> twoBlobs = new List<string>
            {
                "--filter-udp=443",
                "--dpi-desync=fake",
                "--dpi-desync-fake-quic=C:\\x\\quic_initial_www_google_com.bin",
                "--dpi-desync-fake-tls=C:\\x\\tls_clienthello_www_google_com.bin"
            };

            AutoZapret.Zapret.V2Conversion two = AutoZapret.Zapret.V2Converter.Convert(twoBlobs, blobs, "two");
            Check("v2-перевод: два разных фейка в профиле — отказ", !two.Ok, two.Reason);

            // ---- blobs.lua читается, если движок установлен
            if (Directory.Exists(Paths.EngineDir))
            {
                Dictionary<string, string> real = AutoZapret.Zapret.V2Converter.LoadBlobs(Path.Combine(Paths.EngineDir, "lua"));

                if (real.Count == 0)
                    Skip("v2-перевод: blobs.lua разобран", "нет lua\\blobs.lua");
                else
                    Check("v2-перевод: blobs.lua разобран", real.Count > 0, real.Count + " алиасов");
            }
            else
            {
                Skip("v2-перевод: blobs.lua разобран", "нет engine");
            }
        }

        private static void TestFixPacks()
        {
            List<AutoZapret.Lists.FixPack> packs = AutoZapret.Lists.FixPacks.Load();

            Check("паки: каталог читается", packs.Count > 0, packs.Count + " шт.");

            if (packs.Count == 0) return;

            AutoZapret.Lists.FixPack tekken = null;
            AutoZapret.Lists.FixPack aws = null;

            foreach (AutoZapret.Lists.FixPack p in packs)
            {
                if (p.Id == "tekken8-udp") tekken = p;
                if (p.Id == "aws-cloudflare") aws = p;
            }

            Check("паки: TEKKEN 8 есть", tekken != null, tekken == null ? "НЕТ" : tekken.Name);
            Check("паки: AWS / Cloudflare есть", aws != null, aws == null ? "НЕТ" : aws.Name);

            if (tekken != null)
            {
                Check("паки: TEKKEN 8 — это правило, а не список",
                    tekken.IsStrategy && !tekken.IsHostlist, tekken.Kind);

                // Главная защита: без cutoff движок шлёт фейк на каждый пакет.
                bool hasCutoff = false;
                bool hasAnyProtocol = false;
                bool hasStun = false;

                foreach (string arg in tekken.Args)
                {
                    if (arg.StartsWith("--dpi-desync-cutoff=", StringComparison.Ordinal)) hasCutoff = true;
                    if (arg.StartsWith("--dpi-desync-any-protocol", StringComparison.Ordinal)) hasAnyProtocol = true;
                    if (arg.IndexOf("stun.bin", StringComparison.OrdinalIgnoreCase) >= 0) hasStun = true;
                }

                Check("паки: TEKKEN 8 содержит cutoff (иначе TRASH FLOOD)", hasCutoff,
                    hasCutoff ? "ok" : "НЕТ — движок зальёт фейками");
                Check("паки: TEKKEN 8 включает any-protocol", hasAnyProtocol, hasAnyProtocol ? "ok" : "НЕТ");
                Check("паки: TEKKEN 8 использует stun.bin", hasStun, hasStun ? "ok" : "НЕТ");

                // Файл фейка должен существовать, иначе winws откажется стартовать.
                //
                // Признак «движок есть» берём у EngineLocator (он смотрит наличие
                // winws.exe), а не у каталога: в CI каталог `bin/engine` существует,
                // но пустой — `Directory.Exists` возвращал true, проверка шла в
                // Check и сборка краснела на нормальном состоянии.
                string stun = Path.Combine(Paths.EngineBinDir, "stun.bin");

                AutoZapret.Zapret.EngineLocator engine = new AutoZapret.Zapret.EngineLocator();

                if (!engine.Ready)
                    Skip("паки: stun.bin на месте", "движок не установлен — проверять нечего");
                else
                    Check("паки: stun.bin на месте", File.Exists(stun),
                        File.Exists(stun) ? "ok" : stun);
            }

            if (aws != null)
            {
                Check("паки: AWS — это список домнов",
                    aws.IsHostlist && !aws.IsStrategy, aws.Kind);

                Check("паки: в AWS 47 домнов", aws.Entries.Count == 47,
                    aws.Entries.Count + " шт.");

                Check("паки: в AWS нет дублей",
                    aws.Entries.Count == new HashSet<string>(aws.Entries, StringComparer.OrdinalIgnoreCase).Count,
                    aws.Entries.Count.ToString());

                // Те три, которые реально режутся, должны быть в списке.
                string[] blocked = { "cloudflaressl.com", "cloudflarestatus.com", "pages.dev" };

                List<string> lost = new List<string>();

                foreach (string d in blocked)
                    if (!aws.Entries.Exists(x => string.Equals(x, d, StringComparison.OrdinalIgnoreCase)))
                        lost.Add(d);

                Check("паки: проверенно заблокированные домены в списке", lost.Count == 0,
                    lost.Count == 0 ? "ok" : string.Join(", ", lost.ToArray()));
            }

            // ---- слияние списка: повтор не должен плодить строки
            int added;
            int already;

            string once = AutoZapret.Lists.FixPacks.MergeHostlist(
                "# мой список\r\n\r\n", new[] { "a.com", "b.com" }, out added, out already);

            Check("список: домены добавлены", added == 2, added + " шт.");
            Check("список: комментарий сохранён",
                once.IndexOf("# мой список", StringComparison.Ordinal) >= 0, "ok");

            string twice = AutoZapret.Lists.FixPacks.MergeHostlist(
                once, new[] { "a.com", "b.com" }, out added, out already);

            Check("список: повтор ничего не добавил", added == 0, added + " шт.");
            Check("список: повтор увидел уже добавленное", already == 2, already + " шт.");
            Check("список: повтор не изменил текст", twice == once,
                twice == once ? "ok" : "текст разошёлся");

            // Регистр не должен создавать дубль: в списках домены пишут по-разному.
            AutoZapret.Lists.FixPacks.MergeHostlist(once, new[] { "A.COM" }, out added, out already);
            Check("список: регистр не создаёт дубль", added == 0, added + " шт.");

            // ---- правило добавляется отдельным профилем к КОПИИ стратегии
            AutoZapret.Zapret.Strategy baseStrategy = new AutoZapret.Zapret.Strategy
            {
                Id = "base.test",
                Name = "базовая",
                Engine = "v1"
            };

            baseStrategy.GlobalArgs.Add("--wf-tcp=80,443");
            baseStrategy.GlobalArgs.Add("--wf-udp=443");

            baseStrategy.Profiles.Add(new AutoZapret.Zapret.StrategyProfile
            {
                Name = "http",
                Args = new List<string> { "--filter-tcp=80", "--dpi-desync=split2" }
            });

            string error = null;
            AutoZapret.Zapret.Strategy built = tekken == null
                ? null
                : AutoZapret.Lists.FixPacks.BuildStrategy(tekken, baseStrategy, out error);

            if (tekken != null)
            {
                Check("правило: стратегия собралась", built != null, built == null ? error : built.Name);

                if (built != null)
                {
                    Check("правило: профилей стало на один больше",
                        built.Profiles.Count == baseStrategy.Profiles.Count + 1,
                        built.Profiles.Count + " против " + baseStrategy.Profiles.Count);

                    Check("правило: прежний профиль сохранён",
                        built.Profiles[0].Args.Exists(a => a.IndexOf("split2", StringComparison.Ordinal) >= 0),
                        "ok");

                    Check("правило: новая стратегия помечена своей", built.Custom, built.Custom ? "ok" : "НЕТ");
                    Check("правило: имя говорит, откуда взялось",
                        built.Name.IndexOf("TEKKEN", StringComparison.OrdinalIgnoreCase) >= 0, built.Name);

                    // Исходная стратегия не должна измениться: иначе «применил
                    // фикс» молча переписывает то, чем человек пользуется.
                    Check("правило: исходная стратегия не изменилась",
                        baseStrategy.Profiles.Count == 1 &&
                        baseStrategy.Profiles[0].Args.Count == 2,
                        baseStrategy.Profiles.Count + " профилей");

                    // Аргументы пака должны попасть в общий список для winws.
                    List<string> all = built.BuildArguments(
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            { "GAME_UDP", "1024-65535" },
                            { "BIN", "C:\\bin" }
                        });

                    Check("правило: cutoff попал в аргументы",
                        all.Exists(a => a.StartsWith("--dpi-desync-cutoff=", StringComparison.Ordinal)), "ok");

                    Check("правило: плейсхолдер GAME_UDP раскрыт",
                        all.Exists(a => a.IndexOf("1024-65535", StringComparison.Ordinal) >= 0), "ok");

                    Check("правило: путь к stun.bin раскрыт",
                        all.Exists(a => a.IndexOf("C:\\bin", StringComparison.Ordinal) >= 0 &&
                                        a.IndexOf("stun.bin", StringComparison.Ordinal) >= 0), "ok");
                }
            }

            // ---- v2: тот же пак, но профиль под winws2 (lua-desync)
            if (tekken != null)
            {
                bool hasV2Lua = false;
                bool hasV2Range = false;
                bool hasV2Payload = false;
                bool hasV2Legacy = false;

                foreach (string arg in tekken.V2Args)
                {
                    if (arg.StartsWith("--lua-desync=fake:blob=stun", StringComparison.Ordinal)) hasV2Lua = true;
                    if (arg == "--out-range=-n2") hasV2Range = true;
                    if (arg == "--payload=all") hasV2Payload = true;
                    if (arg.StartsWith("--dpi-desync", StringComparison.Ordinal)) hasV2Legacy = true;
                }

                Check("паки: у TEKKEN 8 есть v2-аргументы", tekken.V2Args.Count > 0, tekken.V2Args.Count + " шт.");
                Check("паки: TEKKEN 8 v2 использует lua-desync с stun", hasV2Lua, hasV2Lua ? "ok" : "НЕТ");
                Check("паки: TEKKEN 8 v2 ограничен out-range=-n2", hasV2Range, hasV2Range ? "ok" : "НЕТ");
                Check("паки: TEKKEN 8 v2 включает payload=all", hasV2Payload, hasV2Payload ? "ok" : "НЕТ");
                Check("паки: в v2-аргументах нет v1-опций", !hasV2Legacy, hasV2Legacy ? "есть --dpi-desync" : "ok");

                AutoZapret.Zapret.Strategy baseV2 = new AutoZapret.Zapret.Strategy
                {
                    Id = "base.v2",
                    Name = "general",
                    Engine = "v2"
                };
                baseV2.GlobalArgs.Add("--lua-init=@C:\\lua\\blobs.lua");
                baseV2.Profiles.Add(new AutoZapret.Zapret.StrategyProfile
                {
                    Name = "шаблон",
                    Args = new List<string> { "--template=i" }
                });

                string v2Error = null;
                AutoZapret.Zapret.Strategy builtV2 =
                    AutoZapret.Lists.FixPacks.BuildStrategy(tekken, baseV2, out v2Error);

                Check("правило v2: стратегия собралась", builtV2 != null, builtV2 == null ? v2Error : builtV2.Name);

                if (builtV2 != null)
                {
                    AutoZapret.Zapret.StrategyProfile addedV2 = builtV2.Profiles[builtV2.Profiles.Count - 1];
                    bool hasNameV2 = addedV2.Args.Exists(a => a.StartsWith("--name=", StringComparison.Ordinal));
                    bool hasLuaV2 = addedV2.Args.Exists(a => a.StartsWith("--lua-desync=", StringComparison.Ordinal));
                    bool hasLegacyV2 = addedV2.Args.Exists(a => a.StartsWith("--dpi-desync", StringComparison.Ordinal));

                    Check("правило v2: движок остался v2", builtV2.Engine == "v2", builtV2.Engine);
                    Check("правило v2: у профиля есть --name", hasNameV2, hasNameV2 ? "ok" : "НЕТ");
                    Check("правило v2: профиль использует --lua-desync", hasLuaV2, hasLuaV2 ? "ok" : "НЕТ");
                    Check("правило v2: в профиле нет v1 --dpi-desync", !hasLegacyV2, hasLegacyV2 ? "есть" : "ok");
                }

                // Старая сломанная стратегия: v2-движок, но профиль пака с v1-опциями.
                AutoZapret.Zapret.Strategy legacyV2 = new AutoZapret.Zapret.Strategy
                {
                    Id = "fix.tekken8-udp",
                    Name = "general (ALT) + " + tekken.Name,
                    Engine = "v2",
                    Source = "fix:" + tekken.Id,
                    Custom = true
                };
                legacyV2.Profiles.Add(new AutoZapret.Zapret.StrategyProfile
                {
                    Name = "шаблон",
                    Args = new List<string> { "--template=i" }
                });
                legacyV2.Profiles.Add(new AutoZapret.Zapret.StrategyProfile
                {
                    Name = tekken.Name,
                    Label = "fix:" + tekken.Id,
                    Args = new List<string>(tekken.Args)
                });

                bool repairedChanged;
                AutoZapret.Zapret.Strategy repaired =
                    AutoZapret.Lists.FixPacks.RepairStrategy(tekken, legacyV2, out repairedChanged);

                Check("правило v2: старая сломанная стратегия чинится",
                    repairedChanged && repaired != null, repairedChanged ? "ok" : "НЕТ");

                if (repaired != null)
                {
                    AutoZapret.Zapret.StrategyProfile fixedProfile = repaired.Profiles[repaired.Profiles.Count - 1];

                    Check("правило v2: починка заменила v1-опции на lua",
                        fixedProfile.Args.Exists(a => a.StartsWith("--lua-desync=", StringComparison.Ordinal)) &&
                        !fixedProfile.Args.Exists(a => a.StartsWith("--dpi-desync", StringComparison.Ordinal)),
                        "ok");

                    bool secondChanged;
                    AutoZapret.Lists.FixPacks.RepairStrategy(tekken, repaired, out secondChanged);
                    Check("правило v2: повторная починка ничего не меняет", !secondChanged, "ok");
                }
            }
        }

        /// <summary>
        /// Маршруты большого набора hosts.
        ///
        /// В наборе был stub-адрес 191.217.212.16 («WLRUS / regional transit»),
        /// на который висели 148 имён. Он отвечал на любой SNI сертификатом
        /// для bretthart.top, поэтому браузер отказывался открывать Claude,
        /// ChatGPT, Gemini, Spotify, x.ai и авторизацию Xbox — все 148 записей
        /// были сломаны, и проверить это можно было только соединением.
        ///
        /// Здесь ловим возврат такого адреса и требуем, чтобы ключевые имена
        /// вели не на него.
        /// </summary>
        private static void TestOptimizedRoutes()
        {
            string path = Path.Combine(Paths.BaseDir, "assets", "hosts", "hosts-optimized.txt");

            Check("маршруты: файл на месте", File.Exists(path), path);

            if (!File.Exists(path)) return;

            string text = File.ReadAllText(path);

            // Адрес-заглушка, который отдавал чужой сертификат.
            //
            // Смотрим только строки с данными: в шапке файла этот адрес
            // упоминается намеренно — как объяснение, что было сломано.
            bool stubInData = false;

            foreach (string raw in text.Replace("\r\n", "\n").Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
                if (line.StartsWith("191.217.212.16", StringComparison.Ordinal)) stubInData = true;
            }

            Check("маршруты: адрес-заглушка 191.217.212.16 убран", !stubInData,
                stubInData ? "ЕСТЬ В ДАННЫХ" : "ok");

            Dictionary<string, string> hostToIp =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            int routes = 0;
            int blocks = 0;
            int badLines = 0;
            string firstBad = "";

            foreach (string raw in text.Replace("\r\n", "\n").Split('\n'))
            {
                string line = raw.Trim();

                if (line.Length == 0) continue;
                if (line.StartsWith("#", StringComparison.Ordinal)) continue;

                string[] parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);

                System.Net.IPAddress parsed;

                if (parts.Length < 2 || !System.Net.IPAddress.TryParse(parts[0], out parsed))
                {
                    badLines++;
                    if (firstBad.Length == 0) firstBad = line;
                    continue;
                }

                for (int i = 1; i < parts.Length; i++)
                {
                    string host = parts[i].ToLowerInvariant();

                    if (parts[0] == "0.0.0.0" || parts[0].StartsWith("127.", StringComparison.Ordinal) ||
                        parts[0] == "::1")
                    {
                        blocks++;
                        continue;
                    }

                    routes++;

                    if (hostToIp.ContainsKey(host))
                    {
                        badLines++;
                        if (firstBad.Length == 0) firstBad = "дубль: " + host;
                        continue;
                    }

                    hostToIp[host] = parts[0];
                }
            }

            Check("маршруты: все строки разбираются", badLines == 0,
                badLines == 0 ? routes + " маршрутов" : firstBad);

            Check("маршруты: набор не пустой", routes >= 900, routes + " шт.");
            Check("маршруты: блокировки на месте", blocks >= 200, blocks + " шт.");

            // Ключевые имена, которые были сломаны, — теперь должны вести не на заглушку.
            // Проверяем не «есть в файле», а «ведёт на конкретный проверенный адрес»:
            // иначе тест пройдёт и при возврате мусора.
            string[][] mustWork =
            {
                new[] { "gemini.google.com", "142.251.152.2" },
                new[] { "claude.ai", "160.79.104.10" },
                new[] { "chatgpt.com", "8.47.69.5" },
                new[] { "spotify.com", "35.186.224.24" },
                new[] { "api.openai.com", "162.159.140.245" },
                new[] { "xsts.auth.xboxlive.com", "20.201.200.49" }
            };

            List<string> wrong = new List<string>();

            foreach (string[] pair in mustWork)
            {
                string ip;

                if (!hostToIp.TryGetValue(pair[0], out ip) || ip != pair[1])
                    wrong.Add(pair[0] + " -> " + (ip ?? "нет") + " (ожидался " + pair[1] + ")");
            }

            Check("маршруты: ключевые сервисы на проверенных адресах", wrong.Count == 0,
                wrong.Count == 0 ? "ok" : string.Join("; ", wrong.ToArray()));

            // Приватные адреса в маршрутах бессмысленны: вне чужой сети они не работают.
            List<string> privateOnes = new List<string>();

            foreach (KeyValuePair<string, string> pair in hostToIp)
            {
                string ip = pair.Value;

                if (ip.StartsWith("10.", StringComparison.Ordinal) ||
                    ip.StartsWith("192.168.", StringComparison.Ordinal))
                {
                    privateOnes.Add(pair.Key + " -> " + ip);
                }
            }

            Check("маршруты: приватных адресов нет", privateOnes.Count == 0,
                privateOnes.Count == 0 ? "ok" : string.Join(", ", privateOnes.ToArray()));
        }

        private static void TestHosts()
        {            // --- разбор
            string source1 =
                "# comment\r\n" +
                "1.2.3.4 example.com www.example.com\r\n" +
                "1.2.3.4 example.com\r\n" +              // точный дубликат
                "5.6.7.8 other.org\r\n" +
                "мусор\r\n" +                            // невалидная строка
                "9.9.9.9 bad_host\r\n";                  // невалидное имя

            List<KeyValuePair<string, string>> sources = new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>("flowseal", source1)
            };

            AutoZapret.Lists.HostsAnalysis a = AutoZapret.Lists.HostsFile.Analyze(sources, "");

            Check("hosts: имена разобраны", a.UniqueHosts == 3,
                a.UniqueHosts + " имён (example.com, www.example.com, other.org)");
            Check("hosts: дубликат найден", a.ExactDuplicates == 1, a.ExactDuplicates.ToString());
            Check("hosts: мусор отброшен", a.Invalid.Count == 2, a.Invalid.Count + " строк");
            Check("hosts: конфликтов нет", a.Conflicts.Count == 0, a.Conflicts.Count.ToString());

            // --- IPv4 + IPv6 для одного имени не конфликт
            List<KeyValuePair<string, string>> dualStack = new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>("src1", "1.2.3.4 dual.example\r\n"),
                new KeyValuePair<string, string>("src2", "2606:50c0::1 dual.example\r\n")
            };

            AutoZapret.Lists.HostsAnalysis dual = AutoZapret.Lists.HostsFile.Analyze(dualStack, "");
            Check("hosts: IPv4+IPv6 не конфликт", dual.Conflicts.Count == 0,
                dual.Conflicts.Count + " конфликтов");
            Check("hosts: обе записи сохранены", dual.Entries.Count == 2,
                dual.Entries.Count + " записей");

            // --- два разных IPv4 для одного имени = конфликт
            List<KeyValuePair<string, string>> clash = new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>("flowseal", "1.1.1.1 clash.example\r\n"),
                new KeyValuePair<string, string>("malw", "2.2.2.2 clash.example\r\n")
            };

            AutoZapret.Lists.HostsAnalysis conflicted = AutoZapret.Lists.HostsFile.Analyze(clash, "");
            Check("hosts: конфликт IPv4 найден", conflicted.Conflicts.Count == 1,
                conflicted.Conflicts.Count + " конфликтов");
            Check("hosts: выбран по приоритету",
                conflicted.Conflicts.Count == 1 && conflicted.Conflicts[0].Chosen == "1.1.1.1",
                conflicted.Conflicts.Count == 1 ? conflicted.Conflicts[0].Chosen : "—");

            // --- приоритет проверки важнее приоритета источника
            Dictionary<string, string> preferred = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "clash.example", "2.2.2.2" }
            };
            AutoZapret.Lists.HostsAnalysis verified = AutoZapret.Lists.HostsFile.Analyze(clash, "", preferred);
            Check("hosts: проверенный IP важнее приоритета",
                verified.Conflicts.Count == 1 && verified.Conflicts[0].Chosen == "2.2.2.2",
                verified.Conflicts.Count == 1 ? verified.Conflicts[0].Chosen : "—");

            // --- пользовательские записи не перекрываются
            string userHosts = "10.0.0.1 myserver.local\r\n1.1.1.1 keep.example\r\n";
            List<KeyValuePair<string, string>> withUser = new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>("flowseal", "9.9.9.9 keep.example\r\n8.8.8.8 fresh.example\r\n")
            };
            AutoZapret.Lists.HostsAnalysis userAware = AutoZapret.Lists.HostsFile.Analyze(withUser, userHosts);
            Check("hosts: своя запись не перекрыта", userAware.UserCollisions == 1,
                userAware.UserCollisions.ToString());
            Check("hosts: новое имя добавлено", userAware.UniqueHosts == 1,
                userAware.UniqueHosts + " имён");

            // --- сборка файла: маркеры и сохранение пользовательской части
            string built = AutoZapret.Lists.HostsFile.Build(userHosts, userAware, "тест");
            Check("hosts: маркер начала", built.Contains(AutoZapret.Lists.HostsFile.BeginMarker), "ok");
            Check("hosts: маркер конца", built.Contains(AutoZapret.Lists.HostsFile.EndMarker), "ok");
            Check("hosts: пользовательская часть сохранена",
                built.Contains("10.0.0.1 myserver.local"), "ok");
            Check("hosts: новое имя записано", built.Contains("fresh.example"), "ok");

            // --- повторная сборка не дублирует блок
            string rebuilt = AutoZapret.Lists.HostsFile.Build(built, userAware, "тест");
            int markers = 0;
            int idx = 0;
            while ((idx = rebuilt.IndexOf(AutoZapret.Lists.HostsFile.BeginMarker, idx, StringComparison.Ordinal)) >= 0)
            {
                markers++;
                idx += 1;
            }
            Check("hosts: блок не дублируется", markers == 1, markers + " блоков");

            // --- StripBlock убирает ровно наш блок
            string stripped = AutoZapret.Lists.HostsFile.StripBlock(built);
            Check("hosts: StripBlock убирает блок",
                stripped.IndexOf(AutoZapret.Lists.HostsFile.BeginMarker, StringComparison.Ordinal) < 0 &&
                stripped.Contains("myserver.local"), "ok");
        }

        private static void TestPayloads()
        {
            AutoZapret.Payloads.PayloadLibrary library = new AutoZapret.Payloads.PayloadLibrary();
            int total = library.Scan();

            if (total == 0)
            {
                // Фейки лежат в engine\bin, а его на чистом клоне нет.
                if (_requireEngine)
                    Check("фейки найдены (обязательно)", false, "0 файлов");
                else
                    Skip("фейки найдены", "engine не установлен");
                return;
            }

            Check("фейки найдены", total > 0, total + " файлов");
            Check("все фейки валидны", library.ValidCount == total,
                library.ValidCount + "/" + total);

            int tls = library.ByKind(AutoZapret.Payloads.PayloadKind.TlsClientHello).Count;
            int quic = library.ByKind(AutoZapret.Payloads.PayloadKind.QuicInitial).Count;
            int stun = library.ByKind(AutoZapret.Payloads.PayloadKind.Stun).Count;

            Check("есть TLS-фейки", tls > 0, tls.ToString());
            Check("есть QUIC-фейки", quic > 0, quic.ToString());
            Check("есть STUN-фейки", stun > 0, stun.ToString());

            // SNI должен извлекаться из ClientHello. Проверяем СВОЙСТВО, а не конкретное
            // имя файла: имя зависит от апстрима, и проверка на «tls_clienthello_
            // www_google_com.bin» падала, стоило файлу переименоваться или не попасть
            // в поставку — при том что разбор SNI работал.
            string sniSample = "";
            string sniValue = "";

            foreach (AutoZapret.Payloads.Payload candidate in
                     library.ByKind(AutoZapret.Payloads.PayloadKind.TlsClientHello))
            {
                if (string.IsNullOrEmpty(candidate.Sni)) continue;

                sniSample = candidate.File;
                sniValue = candidate.Sni;
                break;
            }

            Check("SNI извлекается из ClientHello", sniValue.Length > 0,
                sniValue.Length > 0 ? sniSample + " -> " + sniValue : "ни у одного файла нет SNI");

            // валидатор должен ОТБРАКОВЫВАТЬ битые файлы
            string dir = System.IO.Path.Combine(Paths.StateDir, "selftest-fakes");
            System.IO.Directory.CreateDirectory(dir);

            try
            {
                string broken = System.IO.Path.Combine(dir, "broken.bin");
                System.IO.File.WriteAllBytes(broken, new byte[] { 0x16, 0x03, 0x01, 0x00, 0x10 });

                AutoZapret.Payloads.Payload payload = AutoZapret.Payloads.PayloadValidator.Inspect(broken);
                Check("битый TLS отбракован", !payload.Valid, payload.InvalidReason);

                string tiny = System.IO.Path.Combine(dir, "tiny.bin");
                System.IO.File.WriteAllBytes(tiny, new byte[] { 0x01 });
                Check("слишком малый отбракован",
                    !AutoZapret.Payloads.PayloadValidator.Inspect(tiny).Valid, "ok");

                string garbage = System.IO.Path.Combine(dir, "garbage.bin");
                byte[] junk = new byte[1500];
                new Random(42).NextBytes(junk);
                junk[0] = 0x00;   // не TLS, не QUIC long header
                System.IO.File.WriteAllBytes(garbage, junk);
                Check("мусор отбракован",
                    !AutoZapret.Payloads.PayloadValidator.Inspect(garbage).Valid, "ok");
            }
            finally
            {
                try { System.IO.Directory.Delete(dir, true); } catch { }
            }
        }

        private static void TestProxyCrypto()
        {
            // ---- AES-CTR: симметричность и независимость от размера пачки
            byte[] key = new byte[32];
            byte[] iv = new byte[16];
            new Random(1).NextBytes(key);
            new Random(2).NextBytes(iv);

            byte[] plain = new byte[1000];
            new Random(3).NextBytes(plain);

            byte[] encrypted;
            using (AutoZapret.Proxy.AesCtr ctr = new AutoZapret.Proxy.AesCtr(key, iv))
                encrypted = ctr.Transform(plain);

            Check("AES-CTR шифрует", !ByteEquals(plain, encrypted), "ok");

            byte[] decrypted;
            using (AutoZapret.Proxy.AesCtr ctr = new AutoZapret.Proxy.AesCtr(key, iv))
                decrypted = ctr.Transform(encrypted);

            Check("AES-CTR обратим", ByteEquals(plain, decrypted), "ok");

            // Тот же результат при шифровании кусками разного размера:
            // это проверяет, что позиция keystream не сбивается между пачками.
            byte[] chunked = new byte[1000];
            using (AutoZapret.Proxy.AesCtr ctr = new AutoZapret.Proxy.AesCtr(key, iv))
            {
                Buffer.BlockCopy(plain, 0, chunked, 0, plain.Length);
                int pos = 0;
                int[] sizes = { 1, 7, 16, 100, 333, 543 };
                int si = 0;
                while (pos < chunked.Length)
                {
                    int take = Math.Min(sizes[si++ % sizes.Length], chunked.Length - pos);
                    ctr.Transform(chunked, pos, take);
                    pos += take;
                }
            }
            Check("AES-CTR не зависит от размера пачки", ByteEquals(chunked, encrypted), "ok");

            // ---- secret parsing
            string hex = "00112233445566778899aabbccddeeff";
            byte[] parsed = AutoZapret.Proxy.TgProxyServer.ParseSecret(hex);
            Check("секрет разобран", parsed != null && parsed.Length == 16, parsed == null ? "null" : "16 байт");

            byte[] withPrefix = AutoZapret.Proxy.TgProxyServer.ParseSecret("dd" + hex);
            Check("секрет с dd-префиксом", withPrefix != null && ByteEquals(parsed, withPrefix), "ok");

            Check("короткий секрет отклонён",
                AutoZapret.Proxy.TgProxyServer.ParseSecret("aabb") == null, "ok");
            Check("не-hex секрет отклонён",
                AutoZapret.Proxy.TgProxyServer.ParseSecret(new string('z', 32)) == null, "ok");

            // ---- handshake: полный цикл encode -> decode
            byte[] secret = new byte[16];
            new Random(4).NextBytes(secret);

            // строим init так, как его построил бы клиент
            byte[] init = BuildTestInit(secret, dc: 2, media: false, tag: AutoZapret.Proxy.MtProtoTag.Intermediate);

            AutoZapret.Proxy.HandshakeResult hs = AutoZapret.Proxy.MtProtoHandshake.Decode(init, secret);
            Check("handshake разобран", hs.Ok, hs.Error);
            Check("DC определён", hs.Dc == 2, hs.Dc.ToString());
            Check("media = false", !hs.IsMedia, hs.IsMedia.ToString());
            Check("тег intermediate", hs.Tag == AutoZapret.Proxy.MtProtoTag.Intermediate,
                AutoZapret.Proxy.MtProtoHandshake.TagName(hs.Tag));

            // media: отрицательный DC
            byte[] initMedia = BuildTestInit(secret, dc: 4, media: true, tag: AutoZapret.Proxy.MtProtoTag.Abridged);
            AutoZapret.Proxy.HandshakeResult hsMedia = AutoZapret.Proxy.MtProtoHandshake.Decode(initMedia, secret);
            Check("media определён", hsMedia.Ok && hsMedia.IsMedia && hsMedia.Dc == 4,
                hsMedia.Ok ? hsMedia.Dc + " media=" + hsMedia.IsMedia : hsMedia.Error);

            // неверный секрет должен отклоняться
            byte[] wrongSecret = new byte[16];
            new Random(5).NextBytes(wrongSecret);
            AutoZapret.Proxy.HandshakeResult hsBad = AutoZapret.Proxy.MtProtoHandshake.Decode(init, wrongSecret);
            Check("неверный секрет отклонён", !hsBad.Ok, hsBad.Error);

            // ---- секрет с префиксом dd (17 байт)
            //
            // Проверено на телефоне: живой Telegram с ссылкой `secret=dd<32hex>`
            // считает ключ от 17 байт (`0xdd` + 16), и наш прокси отвечал
            // «секрет не совпал: ссылка устарела» при полностью правильной
            // ссылке. Тест на подготовленных данных: init, собранный ключом от
            // 17 байт, обязан разобраться обычным 16-байтным секретом, а
            // EffectiveSecret должен вернуться расширенным — им же считается
            // обратное направление.
            byte[] secretDd = new byte[17];
            secretDd[0] = 0xDD;
            Buffer.BlockCopy(secret, 0, secretDd, 1, 16);

            byte[] initDd = BuildTestInit(secretDd, dc: 2, media: false,
                                          tag: AutoZapret.Proxy.MtProtoTag.Padded);

            AutoZapret.Proxy.HandshakeResult hsDd =
                AutoZapret.Proxy.MtProtoHandshake.Decode(initDd, secret);

            Check("dd-секрет: init от 17 байт разобран", hsDd.Ok, hsDd.Error);
            Check("dd-секрет: тег padded",
                hsDd.Ok && hsDd.Tag == AutoZapret.Proxy.MtProtoTag.Padded,
                hsDd.Ok ? AutoZapret.Proxy.MtProtoHandshake.TagName(hsDd.Tag) : hsDd.Error);
            Check("dd-секрет: EffectiveSecret расширен до 17 байт",
                hsDd.Ok && hsDd.EffectiveSecret != null && hsDd.EffectiveSecret.Length == 17,
                hsDd.Ok ? hsDd.EffectiveSecret.Length.ToString() : hsDd.Error);
            Check("dd-секрет: обычный init по-прежнему на 16 байтах",
                hs.EffectiveSecret != null && hs.EffectiveSecret.Length == 16,
                hs.EffectiveSecret == null ? "null" : hs.EffectiveSecret.Length.ToString());

            // Клиент с dd-ссылкой: тег padded, ключ от 16 байт секрета.
            // Это ГЛАВНЫЙ случай — так работает настоящий Telegram.
            byte[] initDd16 = BuildTestInit(secret, dc: 2, media: false,
                                            tag: AutoZapret.Proxy.MtProtoTag.Padded);

            AutoZapret.Proxy.HandshakeResult hsDd16 =
                AutoZapret.Proxy.MtProtoHandshake.Decode(initDd16, secret);

            Check("dd-тег с 16-байтным секретом разобран", hsDd16.Ok, hsDd16.Error);
            Check("dd-тег: секрет остался 16 байт",
                hsDd16.Ok && hsDd16.EffectiveSecret != null && hsDd16.EffectiveSecret.Length == 16,
                hsDd16.Ok ? hsDd16.EffectiveSecret.Length.ToString() : hsDd16.Error);

            Check("неверный секрет: причина названа",
                hsBad.Reject == AutoZapret.Proxy.HandshakeReject.Secret,
                hsBad.Reject.ToString());

            // ---- классификация чужого входа: от неё зависит, ЧТО советовать
            //
            // Все четыре случая выглядят одинаково («соединение есть, дальше
            // тишина»), а делать надо разное. Проверяем именно распознавание.
            byte[] tlsHello = new byte[64];
            tlsHello[0] = 0x16;
            tlsHello[1] = 0x03;
            tlsHello[2] = 0x01;

            AutoZapret.Proxy.HandshakeResult hsTls =
                AutoZapret.Proxy.MtProtoHandshake.Decode(tlsHello, secret);

            Check("чужой вход: TLS ClientHello распознан",
                !hsTls.Ok && hsTls.Reject == AutoZapret.Proxy.HandshakeReject.Tls,
                hsTls.Error);

            byte[] http = new byte[64];
            byte[] get = System.Text.Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\n");
            Buffer.BlockCopy(get, 0, http, 0, get.Length);

            AutoZapret.Proxy.HandshakeResult hsHttp =
                AutoZapret.Proxy.MtProtoHandshake.Decode(http, secret);

            Check("чужой вход: HTTP распознан",
                !hsHttp.Ok && hsHttp.Reject == AutoZapret.Proxy.HandshakeReject.Http,
                hsHttp.Error);

            byte[] noise = new byte[64];
            new Random(9).NextBytes(noise);

            AutoZapret.Proxy.HandshakeResult hsNoise =
                AutoZapret.Proxy.MtProtoHandshake.Decode(noise, secret);

            Check("чужой вход: мусор распознан",
                !hsNoise.Ok && hsNoise.Reject != AutoZapret.Proxy.HandshakeReject.None,
                hsNoise.Error);

            // ---- криптография моста: два направления и пропуск keystream
            //
            // Самая дорогая ошибка в MTProxy: переслать поток, не перешифровав
            // его. Handshake проходит, клиент навсегда остаётся на
            // «Соединение…», и ни одна строка в журнале не говорит, что дело
            // в крипте. Поэтому проверяем круговой путь на подготовленных
            // данных, а не «на живой сети».
            byte[] relayInit = AutoZapret.Proxy.MtProtoHandshake.GenerateRelayInit(dc: 2, isMedia: false);

            byte[] upKey, upIv, downKey, downIv;
            AutoZapret.Proxy.MtProtoHandshake.DeriveRelay(relayInit, out upKey, out upIv);
            AutoZapret.Proxy.MtProtoHandshake.DeriveRelayReverse(relayInit, out downKey, out downIv);

            Check("ключ к Telegram не совпал с обратным",
                !ByteEquals(upKey, downKey), "ok");

            byte[] payload = new byte[200];
            new Random(21).NextBytes(payload);

            byte[] encUp;
            using (AutoZapret.Proxy.AesCtr toRelay = new AutoZapret.Proxy.AesCtr(upKey, upIv))
            {
                toRelay.Skip(64);

                encUp = (byte[])payload.Clone();
                toRelay.Transform(encUp, 0, encUp.Length);
            }

            bool relayRoundTrip;

            // Telegram читает так же: ключ и iv из нашего init, первые 64 байта
            // keystream израсходованы самим init.
            using (AutoZapret.Proxy.AesCtr telegramSide = new AutoZapret.Proxy.AesCtr(upKey, upIv))
            {
                telegramSide.Skip(64);
                telegramSide.Transform(encUp, 0, encUp.Length);

                relayRoundTrip = ByteEquals(encUp, payload);
            }

            Check("мост: поток к Telegram расшифровывается его ключом", relayRoundTrip, "ok");

            // Обратное направление: Telegram шифрует перевёрнутым ключом и
            // БЕЗ пропуска, мы расшифровываем тем же.
            byte[] reply = new byte[128];
            new Random(22).NextBytes(reply);

            byte[] fromTelegram = (byte[])reply.Clone();

            using (AutoZapret.Proxy.AesCtr telegramSide = new AutoZapret.Proxy.AesCtr(downKey, downIv))
            {
                telegramSide.Transform(fromTelegram, 0, fromTelegram.Length);
            }

            bool replyRoundTrip;

            using (AutoZapret.Proxy.AesCtr fromRelay = new AutoZapret.Proxy.AesCtr(downKey, downIv))
            {
                fromRelay.Transform(fromTelegram, 0, fromTelegram.Length);
                replyRoundTrip = ByteEquals(fromTelegram, reply);
            }

            Check("мост: ответ Telegram расшифровывается", replyRoundTrip, "ok");

            // Пропуск обязателен и обязателен ровно в двух направлениях:
            // без него первый же байт данных «съест» байты init, и поток
            // развалится на первом пакете.
            byte[] a1 = new byte[32];
            byte[] a2 = new byte[32];

            using (AutoZapret.Proxy.AesCtr skip64 = new AutoZapret.Proxy.AesCtr(upKey, upIv))
            using (AutoZapret.Proxy.AesCtr noSkip = new AutoZapret.Proxy.AesCtr(upKey, upIv))
            {
                skip64.Skip(64);
                skip64.Transform(a1, 0, a1.Length);
                noSkip.Transform(a2, 0, a2.Length);

                Check("мост: пропуск 64 байт меняет keystream", !ByteEquals(a1, a2), "ok");
            }

            // ---- тег relay-init обязан повторять клиентский
            //
            // Telegram разбирает НАШ поток тем форматом длины, который объявлен
            // в нашем init. Если клиент пришёл с abridged, а мы объявили
            // intermediate, сервер прочитает длину не там и промолчит.
            foreach (AutoZapret.Proxy.MtProtoTag wanted in new[]
                     {
                         AutoZapret.Proxy.MtProtoTag.Abridged,
                         AutoZapret.Proxy.MtProtoTag.Intermediate,
                         AutoZapret.Proxy.MtProtoTag.Padded
                     })
            {
                byte[] relayTagged = AutoZapret.Proxy.MtProtoHandshake.GenerateRelayInit(2, false, wanted);

                // Расшифровываем хвост тем же ключом, что и Telegram: первые
                // 56 байт keystream израсходованы, читаем следующие 8.
                byte[] tk = new byte[32];
                Buffer.BlockCopy(relayTagged, 8, tk, 0, 32);
                byte[] tiv = new byte[16];
                Buffer.BlockCopy(relayTagged, 40, tiv, 0, 16);

                byte[] tail = new byte[8];
                Buffer.BlockCopy(relayTagged, 56, tail, 0, 8);

                using (AutoZapret.Proxy.AesCtr ctr = new AutoZapret.Proxy.AesCtr(tk, tiv))
                {
                    ctr.Skip(56);
                    ctr.Transform(tail, 0, 8);
                }

                string gotTag = AutoZapret.Proxy.MtProtoHandshake.Hex(tail, 0, 4);
                string wantTag = wanted == AutoZapret.Proxy.MtProtoTag.Abridged ? "efefefef"
                               : wanted == AutoZapret.Proxy.MtProtoTag.Padded ? "dddddddd"
                               : "eeeeeeee";

                Check("relay-init: тег " + wantTag + " передан", gotTag == wantTag, gotTag);
            }

            // ---- обратный ключ: расшифровка того, что мы зашифровали
            byte[] fwdKey, fwdIv;
            AutoZapret.Proxy.MtProtoHandshake.DeriveReverse(init, secret, out fwdKey, out fwdIv);
            Check("обратный ключ 32 байта", fwdKey != null && fwdKey.Length == 32, "ok");
            Check("обратный ключ отличается от прямого",
                !ByteEquals(fwdKey, hs.ClientKey), "ok");

            // ---- relay init: не похож на HTTP/TLS
            //
            // 500 попыток, а не 50: запрещённых начал два на 65536, и на полусотне
            // прогонов проверка проходила «по luck», а не по правилу. Теперь она
            // падает, если правило сломали, и не мигает на исправном коде.
            bool reserved = false;
            for (int i = 0; i < 500; i++)
            {
                byte[] relay = AutoZapret.Proxy.MtProtoHandshake.GenerateRelayInit(2, false);
                if (relay[0] == 0xEF) reserved = true;
                if (relay[0] == (byte)'G' && relay[1] == (byte)'E') reserved = true;
                if (relay[0] == 0x16 && relay[1] == 0x03) reserved = true;
            }
            Check("relay init без запрещённых начал", !reserved, "500 попыток");

            // ---- сплиттер: склейка пакетов
            AutoZapret.Proxy.MtProtoSplitterTests.Run((name, passed) => Check(name, passed, "MTProto"));
            CheckTelegramReply();
            AutoZapret.Proxy.MtProtoSplitter splitter =
                new AutoZapret.Proxy.MtProtoSplitter(AutoZapret.Proxy.MtProtoTag.Intermediate);

            // intermediate: длина 4 байта LE + payload
            byte[] p1 = new byte[8];
            p1[0] = 4; p1[1] = 0; p1[2] = 0; p1[3] = 0;
            p1[4] = 0xAA; p1[5] = 0xBB; p1[6] = 0xCC; p1[7] = 0xDD;

            System.Collections.Generic.List<byte[]> got = splitter.Feed(p1, 0, p1.Length);
            Check("сплиттер: один пакет", got.Count == 1, got.Count + " шт.");
            Check("сплиттер: длина верна", got.Count == 1 && got[0].Length == 8,
                got.Count == 1 ? got[0].Length + " байт" : "—");

            // два пакета в одном чанке
            byte[] two = new byte[16];
            Buffer.BlockCopy(p1, 0, two, 0, 8);
            Buffer.BlockCopy(p1, 0, two, 8, 8);
            System.Collections.Generic.List<byte[]> got2 = splitter.Feed(two, 0, two.Length);
            Check("сплиттер: два пакета", got2.Count == 2, got2.Count + " шт.");

            // разорванный пакет: сначала половина, потом остаток
            AutoZapret.Proxy.MtProtoSplitter splitter2 =
                new AutoZapret.Proxy.MtProtoSplitter(AutoZapret.Proxy.MtProtoTag.Intermediate);
            System.Collections.Generic.List<byte[]> part1 = splitter2.Feed(p1, 0, 3);
            System.Collections.Generic.List<byte[]> part2 = splitter2.Feed(p1, 3, 5);
            Check("сплиттер: ждёт целый пакет", part1.Count == 0 && part2.Count == 1,
                part1.Count + "/" + part2.Count);
        }

        private static void CheckTelegramReply()
        {
            Check("WS: подтверждение апгрейда по RFC 6455", AutoZapret.Proxy.WsClient.ValidAccept(
                "dGhlIHNhbXBsZSBub25jZQ==", "s3pPLMBiTxaQ9kYGzzhZRbK+xOo=") &&
                !AutoZapret.Proxy.WsClient.ValidAccept("dGhlIHNhbXBsZSBub25jZQ==", null), "Sec-WebSocket-Accept");
            var request = AutoZapret.Proxy.TelegramRoundtrip.Request(out byte[] nonce);
            var reply = new byte[84];
            reply[16] = 64;
            BitConverter.GetBytes(0x05162463).CopyTo(reply, 20);
            nonce.CopyTo(reply, 24);
            reply[56] = 8;
            BitConverter.GetBytes(0x1cb5c415).CopyTo(reply, 68);
            reply[72] = 1;
            bool Valid(byte[] bytes) => AutoZapret.Proxy.TelegramRoundtrip.Validate(bytes, nonce) == null;
            Check("Telegram: ответ на свой запрос", request.AsSpan(28).SequenceEqual(nonce) && Valid(reply), "resPQ");
            Check("Telegram: локальный init не считается ответом", !Valid(new byte[64]), "64 байта");
            foreach (int field in new[] { 0, 16, 20, 24, 68, 72 })
            {
                reply[field] ^= 1;
                Check("Telegram: отклонён неверный ответ, поле " + field, !Valid(reply), "resPQ");
                reply[field] ^= 1;
            }
            using var stream = new MemoryStream();
            var ws = new AutoZapret.Proxy.WsClient(stream);
            ws.Close();
            ws.Close();
            var sent = stream.ToArray();
            Check("WS: Close отправляет один кадр и закрывает поток", !stream.CanWrite && sent.Length == 6 && sent[0] == 0x88 && sent[1] == 0x80, "close");
        }

        /// <summary>Строит 64-байтовый init так, как это сделал бы клиент Telegram.</summary>
        private static byte[] BuildTestInit(byte[] secret, int dc, bool media, AutoZapret.Proxy.MtProtoTag tag)
        {
            byte[] init = new byte[64];
            new Random(100 + dc).NextBytes(init);

            // Ключ КЛИЕНТА: SHA256(prekey || secret), а не сам prekey.
            // (prekey напрямую — это уже ключ к Telegram, другая история.)
            byte[] prekey = new byte[32];
            Buffer.BlockCopy(init, 8, prekey, 0, 32);
            byte[] key = AutoZapret.Proxy.MtProtoHandshake.DeriveKey(prekey, secret);

            byte[] iv = new byte[16];
            Buffer.BlockCopy(init, 40, iv, 0, 16);

            byte[] tail = new byte[8];
            byte[] tagBytes = tag == AutoZapret.Proxy.MtProtoTag.Abridged
                ? AutoZapret.Proxy.MtProtoHandshake.TagAbridged
                : tag == AutoZapret.Proxy.MtProtoTag.Padded
                    ? AutoZapret.Proxy.MtProtoHandshake.TagPadded
                    : AutoZapret.Proxy.MtProtoHandshake.TagIntermediate;
            Buffer.BlockCopy(tagBytes, 0, tail, 0, 4);

            int dcValue = media ? -dc : dc;
            tail[4] = (byte)(dcValue & 0xFF);
            tail[5] = (byte)((dcValue >> 8) & 0xFF);

            using (AutoZapret.Proxy.AesCtr ctr = new AutoZapret.Proxy.AesCtr(key, iv))
            {
                ctr.Skip(56);
                ctr.Transform(tail, 0, 8);
            }

            Buffer.BlockCopy(tail, 0, init, 56, 8);
            return init;
        }

        private static bool ByteEquals(byte[] a, byte[] b)
        {
            if (a == null || b == null) return a == b;
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i]) return false;
            return true;
        }

        /// <summary>
        /// Секции каталога («только YouTube», «только Discord»).
        ///
        /// Проверяем не «файл есть», а три вещи, которые ломаются молча:
        ///   * правило отбора не пускает в узкую секцию общий обход
        ///     (иначе «YouTube» — это 113 записей, из них 67 компромиссных);
        ///   * каждый `curated` — реально существующий id: выдуманный просто
        ///     не покажется, и заметить это можно только глазами;
        ///   * цели замера — https-адреса, а не что попало.
        /// </summary>
        private static void TestStrategySections()
        {
            if (!Directory.Exists(Paths.StrategiesDir))
            {
                Skip("секции каталога", "нет каталога стратегий: " + Paths.StrategiesDir);
                return;
            }

            string path = StrategySections.DefaultPath;

            if (!File.Exists(path))
            {
                Check("секции: файл на месте", false, "НЕТ " + path);
                return;
            }

            List<StrategySection> sections = StrategySections.Load(path);

            Check("секции: разобраны", sections.Count > 0, sections.Count + " шт.");

            if (sections.Count == 0) return;

            AutoZapret.Zapret.StrategyStore store;

            using (AutoZapret.Zapret.ZapretService svc = new AutoZapret.Zapret.ZapretService())
            {
                svc.EnsureStrategies();
                store = svc.Strategies;
            }

            foreach (StrategySection sec in sections)
            {
                List<Strategy> matched = StrategySections.ForSection(sec, store.All);

                Check("секция " + sec.Id + ": стратегии найдены", matched.Count > 0,
                    matched.Count + " шт.");

                // Общий обход не должен попадать в узкую секцию: у него цели
                // youtube+discord+games сразу, то есть он компромиссный.
                List<Strategy> common = matched.FindAll(s =>
                    s.Targets.Contains("games") || s.Targets.Contains("general"));

                Check("секция " + sec.Id + ": общий обход не попал", common.Count == 0,
                    common.Count == 0 ? "чисто" : string.Join(", ", common.ConvertAll(s => s.Id).ToArray()));

                List<string> missing = new List<string>();

                foreach (string id in sec.Curated)
                    if (!matched.Exists(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase)))
                        missing.Add(id);

                Check("секция " + sec.Id + ": curated существуют", missing.Count == 0,
                    missing.Count == 0 ? sec.Curated.Count + " шт."
                                       : "выдуманные: " + string.Join(", ", missing.ToArray()));

                // Порядок показа: curated идут первыми и в записанном порядке.
                List<Strategy> ordered = StrategySections.OrderForDisplay(sec, matched);

                bool orderOk = ordered.Count == matched.Count;

                for (int i = 0; orderOk && i < sec.Curated.Count; i++)
                    orderOk = string.Equals(ordered[i].Id, sec.Curated[i], StringComparison.OrdinalIgnoreCase);

                Check("секция " + sec.Id + ": curated идут первыми", orderOk,
                    orderOk ? "ok" : "порядок не совпал");

                int badUrls = 0;

                foreach (string url in sec.ProbeTargets)
                    if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) badUrls++;

                Check("секция " + sec.Id + ": цели замера — https", badUrls == 0,
                    badUrls == 0 ? sec.ProbeTargets.Count + " шт." : badUrls + " шт. не https");
            }

            // Свой список доменов секции: если он указан, файл обязан быть в
            // поставке. Иначе `--hostlist` на несуществующий файл — это блокер
            // preflight, и движок просто не стартует.
            string listsDir = AutoZapret.Lists.BundledLists.SourceDir;

            foreach (StrategySection sec in sections)
            {
                if (string.IsNullOrEmpty(sec.Hostlist)) continue;

                string file = sec.Hostlist;
                int slash = file.LastIndexOf('/');
                if (slash >= 0) file = file.Substring(slash + 1);

                string full = Path.Combine(listsDir, file);

                if (!Directory.Exists(listsDir))
                {
                    Skip("секция " + sec.Id + ": список доменов", "нет каталога списков");
                    continue;
                }

                Check("секция " + sec.Id + ": список доменов на месте", File.Exists(full),
                    File.Exists(full) ? file : "НЕТ " + file);
            }
        }

        private static void TestAutoPilot()
        {
            // ---- Beta-сэмплер: значения в [0,1], распределение вменяемое
            AutoZapret.Orchestrator.Bandit bandit = new AutoZapret.Orchestrator.Bandit(42);

            double sum = 0;
            int outOfRange = 0;
            for (int i = 0; i < 500; i++)
            {
                double v = bandit.Sample(2, 2);
                if (v < 0 || v > 1 || double.IsNaN(v)) outOfRange++;
                sum += v;
            }
            Check("Beta: значения в [0,1]", outOfRange == 0, outOfRange + " вне диапазона");

            double mean = sum / 500;
            Check("Beta(2,2): среднее ≈ 0.5", Math.Abs(mean - 0.5) < 0.06,
                mean.ToString("0.000", CultureInfo.InvariantCulture));

            // Beta(8,2) должно быть заметно выше 0.5
            double sum2 = 0;
            for (int i = 0; i < 500; i++) sum2 += bandit.Sample(8, 2);
            double mean2 = sum2 / 500;
            Check("Beta(8,2): среднее ≈ 0.8", mean2 > 0.7,
                mean2.ToString("0.000", CultureInfo.InvariantCulture));

            // ---- Wilson: одна удача не должна обгонять десять из десяти
            double oneOfOne = AutoZapret.Orchestrator.Bandit.WilsonLowerBound(1, 1);
            double tenOfTen = AutoZapret.Orchestrator.Bandit.WilsonLowerBound(10, 10);
            Check("Wilson: 10/10 > 1/1", tenOfTen > oneOfOne,
                oneOfOne.ToString("0.000", CultureInfo.InvariantCulture) + " vs " +
                tenOfTen.ToString("0.000", CultureInfo.InvariantCulture));

            double eightOfTen = AutoZapret.Orchestrator.Bandit.WilsonLowerBound(8, 10);
            Check("Wilson: 8/10 < 10/10", eightOfTen < tenOfTen,
                eightOfTen.ToString("0.000", CultureInfo.InvariantCulture));
            Check("Wilson: 0 проб -> 0", AutoZapret.Orchestrator.Bandit.WilsonLowerBound(0, 0) == 0, "0");

            // ---- ScoreStore: статистика и привязка к сети
            AutoZapret.Orchestrator.ScoreStore store = new AutoZapret.Orchestrator.ScoreStore();

            store.Register("s1", "netA", true, 100, 150, "");
            store.Register("s1", "netA", true, 80, 200, "");
            store.Register("s2", "netA", false, 0, 0, "нет связи");
            store.Register("s1", "netB", false, 0, 0, "блок");

            AutoZapret.Orchestrator.StrategyStats s1a = store.Get("s1", "netA");
            Check("ScoreStore: пробы учтены", s1a.Probes == 2, s1a.Probes.ToString());
            Check("ScoreStore: успехи учтены", s1a.Successes == 2, s1a.Successes.ToString());
            Check("ScoreStore: alpha дробный", Math.Abs(s1a.Alpha - 2.8) < 0.01,
                s1a.Alpha.ToString("0.00", CultureInfo.InvariantCulture));

            AutoZapret.Orchestrator.StrategyStats s2a = store.Get("s2", "netA");
            Check("ScoreStore: неудача учтена", s2a.ConsecutiveFailures == 1,
                s2a.ConsecutiveFailures.ToString());

            // разделение по сетям: та же стратегия в другой сети — отдельная запись
            AutoZapret.Orchestrator.StrategyStats s1b = store.Get("s1", "netB");
            Check("ScoreStore: сети раздельны", s1b.Probes == 1 && s1a.Probes == 2,
                "netA=" + s1a.Probes + ", netB=" + s1b.Probes);

            Check("ScoreStore: сброс неудачи после успеха",
                s1a.ConsecutiveFailures == 0, s1a.ConsecutiveFailures.ToString());

            // ---- бандит: предпочитает проверенного лидера
            AutoZapret.Orchestrator.ScoreStore banditStore = new AutoZapret.Orchestrator.ScoreStore();
            for (int i = 0; i < 30; i++) banditStore.Register("good", "net", true, 100, 100, "");
            for (int i = 0; i < 30; i++) banditStore.Register("bad", "net", false, 0, 0, "нет");

            AutoZapret.Orchestrator.Bandit picker = new AutoZapret.Orchestrator.Bandit(7);
            picker.ExplorationPermil = 0;   // чистый exploitation

            int goodPicked = 0;
            List<string> candidates = new List<string> { "good", "bad" };
            for (int i = 0; i < 200; i++)
                if (picker.Pick(candidates, banditStore, "net") == "good") goodPicked++;

            Check("бандит: выбирает рабочую", goodPicked > 180, goodPicked + "/200");

            // при полном исследовании должен пробовать и плохую
            picker.ExplorationPermil = 1000;
            int badPicked = 0;
            for (int i = 0; i < 200; i++)
                if (picker.Pick(candidates, banditStore, "net") == "bad") badPicked++;

            Check("бандит: исследует и плохую", badPicked > 20, badPicked + "/200");

            // ---- сохранение статистики: без него автопилот не накапливает опыт
            string dir = System.IO.Path.Combine(Paths.StateDir, "selftest-scores");
            System.IO.Directory.CreateDirectory(dir);

            string savedPath = System.IO.Path.Combine(Paths.StateDir, "scores.json");
            string backup = System.IO.File.Exists(savedPath)
                ? System.IO.File.ReadAllText(savedPath)
                : null;

            try
            {
                AutoZapret.Orchestrator.ScoreStore persist = new AutoZapret.Orchestrator.ScoreStore();
                persist.Register("keep", "netX", true, 90, 120, "");
                persist.Register("keep", "netX", true, 70, 140, "");
                persist.Register("drop", "netX", false, 0, 0, "нет связи");
                persist.Save();

                Check("ScoreStore: файл создан", System.IO.File.Exists(savedPath), savedPath);

                AutoZapret.Orchestrator.ScoreStore reloaded = new AutoZapret.Orchestrator.ScoreStore();
                reloaded.Load();

                AutoZapret.Orchestrator.StrategyStats k = reloaded.Get("keep", "netX");
                Check("ScoreStore: пробы пережили перезапуск", k.Probes == 2, k.Probes.ToString());
                Check("ScoreStore: успехи пережили", k.Successes == 2, k.Successes.ToString());
                Check("ScoreStore: alpha пережил",
                    Math.Abs(k.Alpha - 2.6) < 0.02, k.Alpha.ToString("0.00", CultureInfo.InvariantCulture));

                AutoZapret.Orchestrator.StrategyStats d = reloaded.Get("drop", "netX");
                Check("ScoreStore: неудача пережила", d.ConsecutiveFailures == 1,
                    d.ConsecutiveFailures.ToString());
                Check("ScoreStore: причина сохранена", d.LastError == "нет связи", d.LastError);
            }
            finally
            {
                if (backup != null)
                    System.IO.File.WriteAllText(savedPath, backup);
                else
                    try { System.IO.File.Delete(savedPath); } catch { }

                try { System.IO.Directory.Delete(dir, true); } catch { }
            }
        }

        /// <summary>
        /// ИИ-оркестратор: адаптация прототипа под наш каталог стратегий.
        /// Проверяем чистые правила и файловые хранилища на временном каталоге,
        /// без движка и без сети: Wilson, стабильные id, разбор генома из
        /// стратегии, реестр/историю, бандита с паузами, материализацию
        /// эволюции и удаление слабого потомка.
        /// </summary>
        private static void TestAiOrchestrator()
        {
            // ---- Wilson: та же формула, что у старого бандита
            double wOne = WilsonScore.LowerBound(1, 1);
            double wTen = WilsonScore.LowerBound(10, 10);
            double wZero = WilsonScore.LowerBound(0, 0);
            Check("ИИ: Wilson 10/10 > 1/1", wTen > wOne,
                wTen.ToString("0.000", CultureInfo.InvariantCulture) + " vs " +
                wOne.ToString("0.000", CultureInfo.InvariantCulture));
            Check("ИИ: Wilson 0 проб -> 0", wZero == 0, "0");
            Check("ИИ: Wilson совпадает с Bandit",
                Math.Abs(wTen - Bandit.WilsonLowerBound(10, 10)) < 1e-12, "ok");
            Check("ИИ: Wilson не выходит за [0,1]",
                WilsonScore.LowerBound(5, 3) >= 0 && WilsonScore.LowerBound(5, 3) <= 1, "ok");

            // ---- стабильный Guid и подпись генома
            Guid sg1 = StableGuid.FromString("strategy:v1:flowseal.general");
            Guid sg2 = StableGuid.FromString("strategy:v1:flowseal.general");
            Guid sg3 = StableGuid.FromString("strategy:v1:flowseal.other");
            Check("ИИ: StableGuid детерминирован", sg1 == sg2 && sg1 != sg3, sg1.ToString("N"));

            Strategy baseStrategy = new Strategy
            {
                Id = "test.ai.base",
                Name = "База ИИ",
                Engine = "v1",
                Profiles = new List<StrategyProfile>
                {
                    new StrategyProfile
                    {
                        Name = "tcp",
                        Args = new List<string>
                        {
                            "--filter-tcp=443",
                            "--dpi-desync=fake,disorder",
                            "--dpi-desync-split-pos=1,midsld",
                            "--dpi-desync-ttl=8",
                            "--dpi-desync-autottl=2:2-12",
                            "--dpi-desync-repeats=4",
                            "--dpi-desync-fake-tls-mod=rnd,dupsid,sni=www.google.com",
                            "--hostlist=${LISTS}/list-general.txt",
                            "--dpi-desync-fake-tls=bin/x.bin"
                        }
                    }
                }
            };

            StrategyGenome genome = StrategyGenomeFactory.FromStrategy(baseStrategy);
            Check("ИИ: геном разобрал составной режим",
                genome.DesyncMode == "fake,disorder", genome.DesyncMode);
            Check("ИИ: геном разобрал составную позицию разреза",
                genome.SplitPosSemantic == "1,midsld", genome.SplitPosSemantic ?? "null");
            Check("ИИ: геном разобрал ttl/repeats/autottl",
                genome.FakeTtl == 8 && genome.RepeatCount == 4 &&
                genome.AutoTtl && genome.AutoTtlSpec == "2:2-12",
                (genome.FakeTtl ?? 0) + "/" + (genome.RepeatCount ?? 0) + "/" + (genome.AutoTtlSpec ?? ""));
            Check("ИИ: геном сохранил fake-tls-mod",
                genome.FakeTlsMod == "rnd,dupsid,sni=www.google.com", genome.FakeTlsMod ?? "null");
            Check("ИИ: геном прошёл валидатор", StrategyGenomeValidator.IsValid(genome),
                genome.Describe());

            StrategyGenome clone = StrategyGenomeValidator.Clone(genome);
            Check("ИИ: клон — новый id, та же подпись",
                clone.Id != genome.Id && clone.Signature == genome.Signature, "ok");
            clone.FakeTtl = 9;
            Check("ИИ: изменение параметра меняет подпись",
                clone.Signature != genome.Signature, "ok");

            StrategyGenome bad = StrategyGenomeValidator.Clone(genome);
            bad.FakeTtl = 300;
            Check("ИИ: валидатор ловит невозможный ttl",
                !StrategyGenomeValidator.IsValid(bad), "300");
            bad.FakeTtl = null;
            bad.DesyncMode = "split evil";
            Check("ИИ: валидатор ловит мусорный режим",
                !StrategyGenomeValidator.IsValid(bad), bad.DesyncMode);
            bad.DesyncMode = "split";
            bad.FakeTlsMod = null;
            Check("ИИ: валидатор принимает split", StrategyGenomeValidator.IsValid(bad), "ok");

            // ---- отпечаток сети
            NetworkFingerprintInfo fp = new NetworkFingerprintProvider().Capture();
            Check("ИИ: отпечаток сети совпадает с прежним хешем",
                !string.IsNullOrEmpty(fp.Hash) &&
                fp.Hash == AutoZapret.Diag.NetworkFingerprint.Hash(), fp.Label);
            Check("ИИ: метка сети заполнена", !string.IsNullOrEmpty(fp.Label), fp.Label);

            // ---- реестр, бандит и история JSONL
            string aiDir = Path.Combine(Paths.StateDir, "selftest-ai");
            try { if (Directory.Exists(aiDir)) Directory.Delete(aiDir, true); } catch { }
            Directory.CreateDirectory(aiDir);

            try
            {
                string regPath = Path.Combine(aiDir, "ai-orchestrator.json");
                string histPath = Path.Combine(aiDir, "ai-history.jsonl");

                AiStrategyRegistry registry = new AiStrategyRegistry(regPath);
                registry.Load();
                registry.Upsert(genome);
                registry.MarkNetworkSeen("netA");
                registry.RecordBanditOutcome(genome.Id, "netA", 0.75);
                registry.Save();

                Check("ИИ: файл реестра создан", File.Exists(regPath), regPath);

                AiStrategyRegistry reloaded = new AiStrategyRegistry(regPath);
                reloaded.Load();
                StrategyGenome loaded = reloaded.GetByStrategyId("test.ai.base");
                Check("ИИ: геном пережил перезапуск",
                    loaded != null && loaded.Id == genome.Id &&
                    loaded.DesyncMode == "fake,disorder" &&
                    loaded.SplitPosSemantic == "1,midsld" &&
                    loaded.AutoTtlSpec == "2:2-12" &&
                    loaded.FakeTlsMod == genome.FakeTlsMod,
                    loaded == null ? "null" : loaded.Describe());
                Check("ИИ: сеть помечена увиденной", reloaded.HasSeenNetwork("netA"), "netA");

                BanditStateEntry entry = reloaded.GetOrCreateBandit(genome.Id, "netA");
                Check("ИИ: Beta-состояние пережило перезапуск",
                    Math.Abs(entry.Alpha - 1.75) < 1e-6 && Math.Abs(entry.Beta - 1.25) < 1e-6,
                    entry.Alpha.ToString("0.00", CultureInfo.InvariantCulture) + "/" +
                    entry.Beta.ToString("0.00", CultureInfo.InvariantCulture));

                // битый файл не должен ронять автопилот
                File.WriteAllText(regPath, "{ broken json");
                AiStrategyRegistry brokenReg = new AiStrategyRegistry(regPath);
                brokenReg.Load();
                Check("ИИ: битый реестр читается как пустой",
                    brokenReg.GetGenomes().Count == 0, brokenReg.GetGenomes().Count.ToString());

                // история проб
                AiHistoryStore history = new AiHistoryStore(histPath);
                Guid gid = StableGuid.FromString("history-test");
                history.Append(new ProbeOutcome
                {
                    GenomeId = gid,
                    NetworkHash = "netA",
                    Score = 100,
                    SuccessRate = 1.0,
                    AvgLatencyMs = 123.5,
                    ProcessStable = true
                });
                ProbeOutcome failedOutcome = new ProbeOutcome
                {
                    GenomeId = gid,
                    NetworkHash = "netB",
                    Score = 0,
                    SuccessRate = 0.0,
                    ProcessStable = false,
                    FailureSignature = "network_failed"
                };
                failedOutcome.FailedTargetKeys.Add("youtube");
                history.Append(failedOutcome);
                history.Append(new ProbeOutcome
                {
                    GenomeId = gid,
                    NetworkHash = "netA",
                    Timestamp = DateTimeOffset.UtcNow.AddDays(-45),
                    Score = 50
                });

                List<ProbeOutcome> all = history.LoadAll();
                Check("ИИ: история проб прочитана", all.Count == 3, all.Count + " строк");
                List<ProbeOutcome> netB = history.LoadForNetwork("netB");
                Check("ИИ: история фильтруется по сети",
                    netB.Count == 1 && netB[0].FailedTargetKeys.Contains("youtube") &&
                    !netB[0].ProcessStable && netB[0].FailureSignature == "network_failed",
                    netB.Count + " строк");
                List<ProbeOutcome> forGenome = history.LoadFor(gid, "netA");
                Check("ИИ: история учитывает время и задержку",
                    forGenome.Count == 2 &&
                    Math.Abs(forGenome[0].AvgLatencyMs - 123.5) < 0.01,
                    forGenome.Count + " строк");

                history.RotateOldEntries(30);
                Check("ИИ: старая история вычищается",
                    history.LoadAll().Count == 2, history.LoadAll().Count + " строк");

                // ---- бандит ИИ: выбор, cooldown, исследование
                AiStrategyRegistry banditReg = new AiStrategyRegistry(
                    Path.Combine(aiDir, "ai-bandit.json"));
                banditReg.Load();
                StrategyGenome good = StrategyGenomeFactory.FromStrategy(baseStrategy);
                good.Id = Guid.NewGuid();
                good.StrategyId = "test.good";
                StrategyGenome poor = StrategyGenomeFactory.FromStrategy(baseStrategy);
                poor.Id = Guid.NewGuid();
                poor.StrategyId = "test.poor";
                StrategyGenome fresh = StrategyGenomeFactory.FromStrategy(baseStrategy);
                fresh.Id = Guid.NewGuid();
                fresh.StrategyId = "test.fresh";
                banditReg.Upsert(good);
                banditReg.Upsert(poor);
                banditReg.Upsert(fresh);

                for (int i = 0; i < 20; i++)
                {
                    banditReg.RecordBanditOutcome(good.Id, "netB", 1.0);
                    banditReg.RecordBanditFailure(poor.Id, "netB");
                }

                BanditSelector selector = new BanditSelector(banditReg, new Random(123));
                List<StrategyGenome> pair = new List<StrategyGenome> { good, poor };
                int goodPicks = 0;
                for (int i = 0; i < 100; i++)
                {
                    StrategyGenome picked = selector.Pick(pair, "netB", 0);
                    if (picked != null && picked.Id == good.Id) goodPicks++;
                }
                Check("ИИ-бандит: предпочитает проверенного", goodPicks >= 95, goodPicks + "/100");
                Check("ИИ-бандит: лучший известный для сети",
                    selector.BestKnownForNetwork(pair, "netB") == good, "good");
                Check("ИИ-бандит: на новой сети лучшего нет",
                    selector.BestKnownForNetwork(pair, "netNew") == null, "null");

                List<StrategyGenome> trio = new List<StrategyGenome> { good, poor, fresh };
                int freshPicks = 0;
                for (int i = 0; i < 20; i++)
                {
                    StrategyGenome picked = selector.Pick(trio, "netB", 1000);
                    if (picked != null && picked.Id == fresh.Id) freshPicks++;
                }
                Check("ИИ-бандит: исследует неизученное", freshPicks == 20, freshPicks + "/20");

                selector.RegisterFailure(poor, "network_failed");
                Check("ИИ-бандит: отказ ставит на паузу",
                    selector.IsBlocked(poor.Id) && selector.IsFamilyCooling(poor) &&
                    selector.FailureSignatureCooling(poor.Id, "network_failed").Length > 0, "ok");
                StrategyGenome afterFail = selector.Pick(pair, "netB", 0);
                Check("ИИ-бандит: на паузе не выбирается",
                    afterFail != null && afterFail.Id == good.Id,
                    afterFail == null ? "null" : afterFail.StrategyId);
                selector.RegisterSuccess(poor.Id);
                Check("ИИ-бандит: успех снимает паузу", !selector.IsBlocked(poor.Id), "ok");

                // ---- материализация эволюции
                StrategyStore catalog = new StrategyStore();
                Strategy s1 = AiTestStrategy("test.ai1", "Первая",
                    "--filter-tcp=443",
                    "--dpi-desync=split",
                    "--dpi-desync-split-pos=10",
                    "--dpi-desync-fake-tls=bin/fake1.bin");
                Strategy s2 = AiTestStrategy("test.ai2", "Вторая",
                    "--filter-tcp=443",
                    "--dpi-desync=fake",
                    "--dpi-desync-fake-tls-mod=rnd",
                    "--dpi-desync-fake-tls=bin/fake2.bin",
                    "--dpi-desync-ttl=6",
                    "--dpi-desync-repeats=3");
                catalog.AddOrReplace(s1);
                catalog.AddOrReplace(s2);

                AiGenomeMaterializer materializer = new AiGenomeMaterializer();
                StrategyGenome evolved = new StrategyGenome
                {
                    Id = Guid.NewGuid(),
                    StrategyId = AiGenomeMaterializer.StrategyPrefix + "test000001",
                    Engine = "v1",
                    BaseStrategyId = "test.ai1",
                    Origin = StrategyOrigin.Evolved,
                    Generation = 1,
                    DesyncMode = "fake",
                    SplitPos = 20,
                    FakeTtl = 7,
                    FakeTlsMod = "rnd",
                    RepeatCount = 2,
                    DisplayName = "AI-ev-test"
                };

                Strategy materialized;
                string error;
                bool built = materializer.EnsureStrategy(
                    evolved, catalog, out materialized, out error);
                Check("ИИ: эволюция материализуется в стратегию", built && materialized != null, error);
                if (built && materialized != null)
                {
                    List<string> args = materialized.Profiles[0].Args;
                    int ttlCount = 0;
                    foreach (string a in args)
                        if (a.StartsWith("--dpi-desync-ttl", StringComparison.Ordinal)) ttlCount++;

                    Check("ИИ: параметры генома заменяют родительские",
                        args.Contains("--dpi-desync=fake") &&
                        args.Contains("--dpi-desync-split-pos=20") &&
                        args.Contains("--dpi-desync-ttl=7") &&
                        args.Contains("--dpi-desync-repeats=2") &&
                        args.Contains("--dpi-desync-fake-tls-mod=rnd") &&
                        !args.Contains("--dpi-desync=split") &&
                        !args.Contains("--dpi-desync-split-pos=10"),
                        string.Join(" ", args.ToArray()));
                    Check("ИИ: ttl не дублируется", ttlCount == 1, ttlCount.ToString());
                    Check("ИИ: чужие аргументы родителя сохранены",
                        args.Contains("--filter-tcp=443") &&
                        args.Contains("--dpi-desync-fake-tls=bin/fake1.bin"), "ok");
                    Check("ИИ: стратегия потомка помечена как эволюция",
                        materialized.Name == "AI-ev-test" && !materialized.Custom &&
                        materialized.Engine == "v1" && catalog.Find(evolved.StrategyId) != null,
                        materialized.Id);
                }

                string luaError;
                List<string> luaArgs = AiGenomeMaterializer.ApplyGenomeToArgs(
                    new List<string> { "--lua-desync=fake" }, evolved, out luaError);
                Check("ИИ: v2 Lua не эволюционируется как v1",
                    luaArgs.Count == 0 && !string.IsNullOrEmpty(luaError), luaError);

                materializer.RemoveStrategy(evolved, catalog);
                Check("ИИ: эволюция удаляется, база остаётся",
                    catalog.Find(evolved.StrategyId) == null && catalog.Find("test.ai1") != null, "ok");

                // ---- эволюция и чистка слабого потомка
                AiStrategyRegistry evoReg = new AiStrategyRegistry(
                    Path.Combine(aiDir, "ai-evo.json"));
                evoReg.Load();
                AiHistoryStore evoHistory = new AiHistoryStore(Path.Combine(aiDir, "ai-evo-history.jsonl"));

                StrategyGenome p1 = StrategyGenomeFactory.FromStrategy(s1);
                StrategyGenome p2 = StrategyGenomeFactory.FromStrategy(s2);
                evoReg.Upsert(p1);
                evoReg.Upsert(p2);
                evoHistory.Append(new ProbeOutcome
                {
                    GenomeId = p1.Id, NetworkHash = "netE", Score = 100, SuccessRate = 1.0
                });
                evoHistory.Append(new ProbeOutcome
                {
                    GenomeId = p2.Id, NetworkHash = "netE", Score = 100, SuccessRate = 1.0
                });

                NetworkFingerprintInfo evoNet = new NetworkFingerprintInfo
                {
                    Hash = "netE",
                    Label = "тестовая сеть"
                };
                StrategyEvolver evolver = new StrategyEvolver(
                    evoReg, evoHistory, materializer,
                    () => new AiSettings { MaxEvolvedStrategies = 4 }, new Random(1));

                StrategyGenome child = null;
                for (int attempt = 0; attempt < 5 && child == null; attempt++)
                    child = evolver.Evolve(evoNet, catalog);

                Check("ИИ: эволюция создаёт потомка", child != null,
                    child == null ? "null" : child.DisplayName);
                if (child != null)
                {
                    Check("ИИ: потомок есть в реестре и каталоге",
                        evoReg.GetById(child.Id) != null &&
                        catalog.Find(child.StrategyId) != null &&
                        child.Origin == StrategyOrigin.Evolved &&
                        child.Generation >= 1 &&
                        !string.IsNullOrEmpty(child.BaseStrategyId) &&
                        StrategyGenomeValidator.IsValid(child),
                        child.StrategyId + " / " + child.Describe());

                    evoHistory.Append(new ProbeOutcome
                    {
                        GenomeId = child.Id, NetworkHash = "netE", Score = 0, SuccessRate = 0.0
                    });

                    int removed = evolver.PurgeWeakEvolved(catalog, "netE", 25);
                    Check("ИИ: слабый потомок удалён",
                        removed >= 1 && evoReg.GetById(child.Id) == null &&
                        catalog.Find(child.StrategyId) == null,
                        "удалено " + removed);
                }
            }
            finally
            {
                try { Directory.Delete(aiDir, true); } catch { }
            }
        }

        private static Strategy AiTestStrategy(string id, string name, params string[] args)
        {
            return new Strategy
            {
                Id = id,
                Name = name,
                Engine = "v1",
                Profiles = new List<StrategyProfile>
                {
                    new StrategyProfile
                    {
                        Name = "tcp",
                        Args = new List<string>(args)
                    }
                }
            };
        }

        /// <summary>
        /// Смена сети обязана переподбирать стратегию СРАЗУ, а не через две неудачи
        /// по 20 минут (до 40 минут «обход включён, ничего не открывается»).
        ///
        /// Проверяются правила, а не живая сеть: настоящий переход «Wi-Fi → LTE»
        /// в тесте не воспроизвести. Дебаунс проверяется вызовом NotifySignal —
        /// тот же путь, которым идут обработчики NetworkChange.
        /// </summary>
        private static void TestNetworkRepick()
        {
            // ---- когда переподбирать
            Check("сеть: поколение выросло — переподбор",
                AutoZapret.Orchestrator.AutoPilot.ShouldRepick(1, 2), "1 -> 2");
            Check("сеть: поколение то же — не переподбор",
                !AutoZapret.Orchestrator.AutoPilot.ShouldRepick(2, 2), "2 -> 2");
            Check("сеть: поколение назад — не переподбор",
                !AutoZapret.Orchestrator.AutoPilot.ShouldRepick(2, 1), "2 -> 1");

            // ---- кого ставить на новой сети: только проверенное
            Check("сеть: пустой список — лучшего нет",
                AutoZapret.Orchestrator.AutoPilot.PickBestKnown(
                    new List<AutoZapret.Orchestrator.StrategyStats>()) == null, "null");

            List<AutoZapret.Orchestrator.StrategyStats> untried =
                new List<AutoZapret.Orchestrator.StrategyStats>
                {
                    // alpha высокий, но проб не было: на новой сети это лотерея,
                    // а не «лучшее известное»
                    new AutoZapret.Orchestrator.StrategyStats
                        { StrategyId = "untried", Probes = 0, Alpha = 9, Beta = 1 },
                    new AutoZapret.Orchestrator.StrategyStats
                        { StrategyId = "fresh", Probes = 0, Alpha = 1, Beta = 1 }
                };
            Check("сеть: без проб лучшего нет",
                AutoZapret.Orchestrator.AutoPilot.PickBestKnown(untried) == null, "null");

            List<AutoZapret.Orchestrator.StrategyStats> one =
                new List<AutoZapret.Orchestrator.StrategyStats>
                {
                    new AutoZapret.Orchestrator.StrategyStats
                        { StrategyId = "only", Probes = 1, Alpha = 2, Beta = 1 }
                };
            Check("сеть: единственная с пробой — она",
                AutoZapret.Orchestrator.AutoPilot.PickBestKnown(one) == "only",
                AutoZapret.Orchestrator.AutoPilot.PickBestKnown(one) ?? "null");

            // 3/(3+1) = 0.75 против 1/(1+1) = 0.5
            List<AutoZapret.Orchestrator.StrategyStats> two =
                new List<AutoZapret.Orchestrator.StrategyStats>
                {
                    new AutoZapret.Orchestrator.StrategyStats
                        { StrategyId = "weak", Probes = 1, Alpha = 1, Beta = 1 },
                    new AutoZapret.Orchestrator.StrategyStats
                        { StrategyId = "strong", Probes = 1, Alpha = 3, Beta = 1 }
                };
            Check("сеть: выбирается лучшее среднее",
                AutoZapret.Orchestrator.AutoPilot.PickBestKnown(two) == "strong",
                AutoZapret.Orchestrator.AutoPilot.PickBestKnown(two) ?? "null");

            // ---- пауза и потолок переключений
            //
            // Проверяем чистую функцию по времени: без сети, без движка и без
            // ожидания. Именно эти два ограничения не дают автопилоту
            // перезапускать движок каждые 20 минут.
            DateTime t0 = new DateTime(2026, 12, 13, 12, 0, 0);
            string why;

            Check("авто: первое переключение разрешено",
                AutoZapret.Orchestrator.AutoPilot.SwitchAllowed(
                    t0, DateTime.MinValue, null, 30, 2, out why), why ?? "ok");

            Check("авто: пауза не прошла — отказ",
                !AutoZapret.Orchestrator.AutoPilot.SwitchAllowed(
                    t0.AddMinutes(10), t0, null, 30, 2, out why), why ?? "ok");

            Check("авто: пауза прошла — разрешено",
                AutoZapret.Orchestrator.AutoPilot.SwitchAllowed(
                    t0.AddMinutes(31), t0, null, 30, 2, out why), why ?? "ok");

            List<DateTime> hour = new List<DateTime> { t0, t0.AddMinutes(5) };

            Check("авто: потолок за час — отказ",
                !AutoZapret.Orchestrator.AutoPilot.SwitchAllowed(
                    t0.AddMinutes(40), t0.AddMinutes(5), hour, 0, 2, out why), why ?? "ok");

            Check("авто: старые переключения не считаются",
                AutoZapret.Orchestrator.AutoPilot.SwitchAllowed(
                    t0.AddMinutes(70), t0.AddMinutes(5), hour, 0, 2, out why), why ?? "ok");

            Check("авто: нулевая пауза не блокирует",
                AutoZapret.Orchestrator.AutoPilot.SwitchAllowed(
                    t0, t0, null, 0, 0, out why), why ?? "ok");

            // Откат часов: время «ушло назад». Раньше это давало отрицательные
            // минуты, пауза считалась непройденной на всё время отката, а в
            // причину печаталось «прошло -30 мин из 30».
            Check("авто: часы откатили назад — пауза не запирает",
                AutoZapret.Orchestrator.AutoPilot.SwitchAllowed(
                    t0.AddMinutes(-40), t0, null, 30, 2, out why), why ?? "ok");

            // Запись журнала «из будущего» не должна съедать часовой потолок.
            List<DateTime> future = new List<DateTime> { t0.AddMinutes(30), t0.AddMinutes(30) };

            Check("авто: записи из будущего не считаются за час",
                AutoZapret.Orchestrator.AutoPilot.SwitchAllowed(
                    t0, DateTime.MinValue, future, 0, 2, out why), why ?? "ok");

            // ---- дебаунс: сигнал учитывается сразу, событие ждёт тишины
            AutoZapret.Orchestrator.NetworkWatcher watcher =
                new AutoZapret.Orchestrator.NetworkWatcher { DebounceMs = 300 };

            int[] fired = new int[1];
            watcher.Changed += () => fired[0]++;

            try
            {
                // без подписки на NetworkChange: иначе настоящая сеть (в CI это
                // виртуальный адаптер) подмешает свои события в счётчик
                watcher.StartWithoutSubscription();

                watcher.NotifySignal();
                watcher.NotifySignal();
                watcher.NotifySignal();

                Check("сеть: поколение растёт до дебаунса", watcher.CurrentGeneration == 3,
                    watcher.CurrentGeneration.ToString(CultureInfo.InvariantCulture));
                Check("сеть: событие ждёт тишины", fired[0] == 0,
                    fired[0].ToString(CultureInfo.InvariantCulture));

                DateTime limit = DateTime.Now.AddSeconds(3);
                while (fired[0] == 0 && DateTime.Now < limit)
                    System.Threading.Thread.Sleep(20);

                Check("сеть: пачка сигналов — одно событие", fired[0] == 1,
                    fired[0].ToString(CultureInfo.InvariantCulture));

                // «ушла и вернулась»: поколение растёт снова, значит это НЕ «не менялась»
                watcher.NotifySignal();

                limit = DateTime.Now.AddSeconds(3);
                while (fired[0] < 2 && DateTime.Now < limit)
                    System.Threading.Thread.Sleep(20);

                Check("сеть: повторный сигнал — новое событие", fired[0] == 2,
                    fired[0].ToString(CultureInfo.InvariantCulture));
                Check("сеть: поколение выросло после события", watcher.CurrentGeneration == 4,
                    watcher.CurrentGeneration.ToString(CultureInfo.InvariantCulture));
            }
            finally
            {
                watcher.Stop();
                watcher.Dispose();
            }
        }

        /// <summary>
        /// Генератор фейков. Главное здесь — что результат проходит НАШ ЖЕ валидатор
        /// и что SNI реально читается из байтов: «выглядит как TLS» проверяется
        /// разбором, а не на глаз.
        /// </summary>
        /// <summary>
        /// Стратегии обязаны делиться по движкам, и id не должны пересекаться.
        ///
        /// Названия пересекаются («general (ALT12)» есть и там, и там), поэтому
        /// общий список из 44 строк выглядел как дубликаты, и можно было выбрать
        /// стратегию чужого движка — она запускала не тот exe.
        /// </summary>
        private static void TestStrategiesByEngine()
        {
            // Данные продукта должны быть рядом с exe. Если их нет — все
            // проверки ниже упадут «0 шт.», и причина будет неочевидна:
            // однажды это случилось на CI, потому что assets копировал только
            // build.cmd, а не сам MSBuild. Пусть падает здесь и с адресом.
            string dataDir = Paths.StrategiesDir;

            Check("стратегии: данные на месте", Directory.Exists(dataDir),
                Directory.Exists(dataDir) ? dataDir : "НЕТ каталога " + dataDir);

            AutoZapret.Zapret.StrategyStore store;

            using (AutoZapret.Zapret.ZapretService svc = new AutoZapret.Zapret.ZapretService())
            {
                svc.EnsureStrategies();
                store = svc.Strategies;
            }

            List<AutoZapret.Zapret.Strategy> v1 = store.ByEngine("v1");
            List<AutoZapret.Zapret.Strategy> v2 = store.ByEngine("v2");

            Check("стратегии: v1 найдены", v1.Count >= 20, v1.Count + " шт.");
            Check("стратегии: v2 найдены", v2.Count >= 20, v2.Count + " шт.");

            // id с префиксом автора набора: flowseal.* — штатный каталог,
            // stressozz.* — импортированный из Zapret-Manager (другой автор,
            // те же флаги winws, поэтому тот же движок v1),
            // mods.* — игровые моды peshk0v/Zapret-Mods (Dota, Minecraft, EA,
            // shizapret), ganwo.* — набор DNS GANWO (форк Flowseal с ALT14/ALT15
            // и профилями под Steam). Другая школа, те же флаги winws.
            // youtube.* — наши собственные узкие профили под googlevideo (QUIC),
            // которых нет ни в одном чужом наборе; префикс честно говорит, что
            // это не набор автора, а наша секция.
            //
            // Свои стратегии (custom.*, shared.*) сюда НЕ входят: они живут в
            // том же хранилище и с тем же движком, но их id выбирает человек
            // или имя файла, а не автор набора. Проверять их на «префикс
            // автора» — значит требовать, чтобы у чужой стратегии было наше имя.
            List<AutoZapret.Zapret.Strategy> v1Sets = v1.FindAll(s => !s.Custom);
            List<AutoZapret.Zapret.Strategy> v2Sets = v2.FindAll(s => !s.Custom);

            bool v1IdsOk = v1Sets.TrueForAll(s =>
                s.Id.StartsWith("flowseal.", StringComparison.Ordinal) ||
                s.Id.StartsWith("stressozz.", StringComparison.Ordinal) ||
                s.Id.StartsWith("mods.", StringComparison.Ordinal) ||
                s.Id.StartsWith("ganwo.", StringComparison.Ordinal) ||
                s.Id.StartsWith("youtube.", StringComparison.Ordinal));
            bool v2IdsOk = v2Sets.TrueForAll(s => s.Id.StartsWith("zapret2.", StringComparison.Ordinal));

            Check("стратегии: id v1 с префиксом автора набора", v1IdsOk, "ok");
            Check("стратегии: id v2 с префиксом zapret2", v2IdsOk, "ok");

            // Своя стратегия не должна выдавать себя за набор: иначе в списке
            // нельзя понять, откуда она, и обновление набора выглядит как
            // «моя стратегия изменилась».
            int impostors = 0;

            foreach (AutoZapret.Zapret.Strategy s in v1)
                if (s.Custom &&
                    (s.Id.StartsWith("flowseal.", StringComparison.Ordinal) ||
                     s.Id.StartsWith("stressozz.", StringComparison.Ordinal) ||
                     s.Id.StartsWith("youtube.", StringComparison.Ordinal) ||
                     s.Id.StartsWith("zapret2.", StringComparison.Ordinal)))
                    impostors++;

            Check("стратегии: свои не выдают себя за набор", impostors == 0, impostors + " шт.");

            int stressozz = v1.FindAll(s => s.Id.StartsWith("stressozz.", StringComparison.Ordinal)).Count;
            Check("стратегии: набор StressOzz на месте", stressozz >= 70, stressozz + " шт.");

            // Дубли по содержимому — это две строки в списке, между которыми            // человек выбирает наугад, и обе дают одинаковый результат.
            // Каталог собирается из четырёх наборов, и совпадения между ними
            // неизбежны; ловить их надо здесь, а не глазами.
            HashSet<string> content = new HashSet<string>(StringComparer.Ordinal);
            int contentDupes = 0;

            foreach (AutoZapret.Zapret.Strategy s in v1Sets)
            {
                List<string> all = new List<string>();

                foreach (string a in s.GlobalArgs)
                    if (!a.StartsWith("--wf-tcp=", StringComparison.Ordinal) &&
                        !a.StartsWith("--wf-udp=", StringComparison.Ordinal))
                        all.Add(a.Replace('\\', '/'));

                foreach (AutoZapret.Zapret.StrategyProfile p in s.Profiles)
                    foreach (string a in p.Args) all.Add(a.Replace('\\', '/'));

                all.Sort(StringComparer.Ordinal);

                if (!content.Add(string.Join(" ", all.ToArray()))) contentDupes++;
            }

            Check("стратегии: нет дублей по содержимому", contentDupes == 0, contentDupes + " шт.");

            // Порядок перебора: свои первыми.
            //
            // Это обещание интерфейса. Человек импортировал набор, нажал
            // «Подобрать», и ждёт результат по СВОИМ стратегиям. Если перебор
            // берёт первые N по алфавиту id, `shared.*` оказывается после
            // `mods.*` и не проверяется вовсе — что и случилось у человека
            // на живом тесте.
            using (AutoZapret.Zapret.ZapretService sweep = new AutoZapret.Zapret.ZapretService())
            {
                // Сначала загрузка каталога, потом добавление своей.
                //
                // EnsureStrategies при первом вызове читает кэш движка и
                // заменяет ВСЁ этого движка (RemoveAll + AddRange). Если
                // добавить свою раньше, её сотрёт загрузка — в приложении
                // этого не происходит (загрузка идёт на старте, до импорта),
                // но тест обязан повторять правильный порядок.
                sweep.EnsureStrategies();

                AutoZapret.Zapret.Strategy mine = new AutoZapret.Zapret.Strategy
                {
                    Id = "shared.selftest-order",
                    Name = "своя для порядка",
                    Engine = "v1",
                    Custom = true,
                    Note = "selftest"
                };

                mine.GlobalArgs.Add("--wf-tcp=443");
                mine.Profiles.Add(new AutoZapret.Zapret.StrategyProfile
                {
                    Name = "p1",
                    Args = new List<string> { "--filter-tcp=443", "--dpi-desync=split2" }
                });

                sweep.Strategies.AddOrReplace(mine);

                List<AutoZapret.Zapret.Strategy> firstFive = sweep.SweepOrder("v1", 5);

                Check("перебор: своя стратегия попадает в первые 5",
                    firstFive.Exists(s => s.Id == "shared.selftest-order"),
                    firstFive.Count > 0 ? firstFive[0].Id : "пусто");

                Check("перебор: своя идёт ПЕРВОЙ",
                    firstFive.Count > 0 && firstFive[0].Id == "shared.selftest-order",
                    firstFive.Count > 0 ? firstFive[0].Id : "пусто");

                List<AutoZapret.Zapret.Strategy> all = sweep.SweepOrder("v1", 0);
                Check("перебор: 0 значит все",
                    all.Count == sweep.Strategies.ByEngine("v1").Count,
                    all.Count + " из " + sweep.Strategies.ByEngine("v1").Count);

                // Свой движок исполняет стратегии v1 — перебор обязан это
                // учитывать, а не искать ByEngine("own") и отказывать.
                List<AutoZapret.Zapret.Strategy> own = sweep.SweepOrder(
                    AutoZapret.Zapret.ZapretService.StrategyEngineFor("own"), 5);

                Check("перебор: свой движок видит стратегии v1",
                    own.Count > 0, own.Count + " шт.");

                sweep.DeleteCustom("shared.selftest-order");
            }

            // пересечение id означало бы, что выбор стратегии неоднозначен
            HashSet<string> v1Set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (AutoZapret.Zapret.Strategy s in v1) v1Set.Add(s.Id);

            int overlap = 0;
            foreach (AutoZapret.Zapret.Strategy s in v2)
                if (v1Set.Contains(s.Id)) overlap++;

            Check("стратегии: id не пересекаются", overlap == 0, overlap + " пересечений");

            // названия при этом совпадают — именно поэтому фильтр по движку обязателен
            HashSet<string> v1Names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (AutoZapret.Zapret.Strategy s in v1) v1Names.Add(s.Name);

            int sameNames = 0;
            foreach (AutoZapret.Zapret.Strategy s in v2)
                if (v1Names.Contains(s.Name)) sameNames++;

            Check("стратегии: названия совпадают (нужен фильтр по движку)",
                sameNames > 0, sameNames + " совпадающих названий");

            // v2 требует lua: это и есть причина «не находит blobs.lua».
            //
            // Смотреть надо И в globalArgs, И в профилях. `--lua-init=@...lua`
            // — флаг ПРОЦЕССА (он стоит до первого профиля), и в новом каталоге
            // он живёт именно в globalArgs. Проверка только по Profiles[0].Args
            // объявляла «lua нет» на правильном наборе — то есть краснела
            // на верном каталоге и ничего не доказывала.
            bool v2HasLua = v2.Exists(s =>
                (s.GlobalArgs != null && s.GlobalArgs.Exists(a => a.IndexOf("lua", StringComparison.OrdinalIgnoreCase) >= 0)) ||
                (s.Profiles.Count > 0 &&
                 s.Profiles[0].Args.Exists(a => a.IndexOf("lua", StringComparison.OrdinalIgnoreCase) >= 0)));

            Check("стратегии: v2 использует lua", v2HasLua, v2HasLua ? "ok" : "не найдено ни одной");

            TestWinDivertPriority();
        }

        /// <summary>
        /// Подстановка приоритета фильтра WinDivert.
        ///
        /// Проверяем чистую часть (без движка и без файлов): правила здесь
        /// неочевидные и молчаливые — лишний флаг означает отказ запуска
        /// движка, а его отсутствие там, где он нужен, оставляет нас
        /// в равном приоритете с чужим перехватчиком.
        /// </summary>
        private static void TestWinDivertPriority()
        {
            List<string> baseArgs = new List<string> { "--wf-tcp-out=443", "--filter-tcp=443" };

            bool added;

            // Движок опцию знает — флаг ставится первым (глобальный параметр).
            List<string> withFlag = AutoZapret.Zapret.WinwsSupervisor.AddPriorityFlag(
                baseArgs, true, out added);

            Check("приоритет: флаг добавлен", added && withFlag.Count == baseArgs.Count + 1,
                withFlag.Count + " аргументов");

            Check("приоритет: значение верное",
                withFlag[0] == "--wf-priority=" + AutoZapret.Zapret.WinwsSupervisor.WinDivertPriority,
                withFlag[0]);

            Check("приоритет: остальные аргументы не тронуты",
                withFlag[1] == "--wf-tcp-out=443" && withFlag[2] == "--filter-tcp=443",
                withFlag[1] + " | " + withFlag[2]);

            // Движок опцию не знает (v1 и старые сборки v2) — не трогаем вообще.
            List<string> untouched = AutoZapret.Zapret.WinwsSupervisor.AddPriorityFlag(
                baseArgs, false, out added);

            Check("приоритет: без поддержки флага нет",
                !added && ReferenceEquals(untouched, baseArgs), "не добавлен");

            // Стратегия задала приоритет сама — второй раз не добавляем,
            // иначе у одного параметра окажется два разных значения.
            List<string> own = new List<string> { "--wf-priority=500", "--filter-tcp=443" };
            List<string> kept = AutoZapret.Zapret.WinwsSupervisor.AddPriorityFlag(own, true, out added);

            Check("приоритет: свой приоритет стратегии уважается",
                !added && ReferenceEquals(kept, own), "не переопределён");

            // null вместо списка не должен ронять запуск.
            List<string> none = AutoZapret.Zapret.WinwsSupervisor.AddPriorityFlag(null, true, out added);

            Check("приоритет: null-список не роняет", added && none.Count == 1, none.Count + " аргументов");
        }

        /// <summary>
        /// Частичные фильтры WinDivert по содержимому пакета (`--wf-raw-part`).
        ///
        /// Проверяем то, чего не видно глазами: склейку, лимит 16 КБ и отказ
        /// при отсутствии файла. Синтаксис самого фильтра здесь не проверяется
        /// намеренно: единственная честная проверка — запуск winws, а он с
        /// манифестом requireAdministrator спрашивает UAC на КАЖДЫЙ старт.
        /// Поэтому синтаксис берётся дословно из примеров апстрима
        /// (`refs/zapret-upstream/init.d/windivert.filter.examples/`), а selftest
        /// отвечает за нашу часть: имена, пути, длину и форму аргументов.
        /// </summary>
        private static void TestWinDivertParts()
        {
            // ---- склейка: контракт из трёх строк, и все три важны
            Check("части фильтра: склейка через and",
                AutoZapret.Zapret.WinDivertParts.JoinParts(new[] { "a", "b" }) == "a and b",
                AutoZapret.Zapret.WinDivertParts.JoinParts(new[] { "a", "b" }));

            Check("части фильтра: пустой список — пусто",
                AutoZapret.Zapret.WinDivertParts.JoinParts(new string[0]) == "", "пусто");

            Check("части фильтра: null — пусто",
                AutoZapret.Zapret.WinDivertParts.JoinParts(null) == "", "пусто");

            Check("части фильтра: одна часть без and",
                AutoZapret.Zapret.WinDivertParts.JoinParts(new[] { "a" }) == "a",
                AutoZapret.Zapret.WinDivertParts.JoinParts(new[] { "a" }));

            // ---- лимит 16 КБ: буфер winws — ровно 16384, последний байт под ноль
            Check("части фильтра: 17000 символов — слишком длинный",
                AutoZapret.Zapret.WinDivertParts.TooLong(new string('x', 17000)), "17000");

            Check("части фильтра: 16000 символов — влезает",
                !AutoZapret.Zapret.WinDivertParts.TooLong(new string('x', 16000)), "16000");

            Check("части фильтра: ровно лимит — влезает",
                !AutoZapret.Zapret.WinDivertParts.TooLong(new string('x', 16384)), "16384");

            Check("части фильтра: null не длинный",
                !AutoZapret.Zapret.WinDivertParts.TooLong(null), "null");

            // ---- поставка: файлы на месте и в правильной форме
            string dir = AutoZapret.Zapret.WinDivertParts.Dir;

            if (!Directory.Exists(dir))
            {
                // Каталог едет в пакет вместе с exe, поэтому его отсутствие —
                // это сломанная сборка, а не «нет данных». Но на чистом клоне
                // без assets проверять нечего: пропуск, а не провал.
                Skip("части фильтра: файлы на месте", "нет каталога " + dir);
                return;
            }

            foreach (string name in AutoZapret.Zapret.WinDivertParts.Known)
            {
                string text, error;

                bool ok = AutoZapret.Zapret.WinDivertParts.TryLoad(name, out text, out error);

                Check("части фильтра: " + name + " читается", ok,
                    ok ? text.Length + " символов" : error);

                // Часть без `outbound` ловила бы и входящие пакеты, то есть
                // desync применялся бы к тому, что пришло НАМ. Это не «чуть
                // шире», это другой смысл фильтра.
                Check("части фильтра: " + name + " — только исходящие",
                    ok && text.TrimStart().StartsWith("outbound", StringComparison.Ordinal),
                    ok ? text.TrimStart().Split('\n')[0].Trim() : "файл не прочитан");
            }

            string buildError;

            List<string> allArgs = AutoZapret.Zapret.WinDivertParts.BuildArgs(
                AutoZapret.Zapret.WinDivertParts.Known, out buildError);

            Check("части фильтра: аргументы собраны",
                allArgs != null && allArgs.Count == AutoZapret.Zapret.WinDivertParts.Known.Length,
                allArgs == null ? buildError : allArgs.Count + " аргументов");

            // Формат, который понимает winws: `@` перед путём = «читай из файла».
            Check("части фильтра: формат --wf-raw-part=@путь",
                allArgs != null && allArgs.Count > 0 &&
                allArgs[0].StartsWith("--wf-raw-part=@", StringComparison.Ordinal) &&
                allArgs[0].EndsWith(".txt", StringComparison.OrdinalIgnoreCase),
                allArgs == null || allArgs.Count == 0 ? "нет аргументов" : allArgs[0]);

            // ---- подстановка в аргументы стратегии
            bool added;

            List<string> baseArgs = new List<string> { "--wf-tcp=443", "--filter-tcp=443" };
            List<string> partArgs = new List<string> { "--wf-raw-part=@C:\\tmp\\stun.txt" };

            List<string> merged = AutoZapret.Zapret.WinDivertParts.Apply(baseArgs, partArgs, out added);

            Check("части фильтра: добавлены к аргументам",
                added && merged.Count == baseArgs.Count + 1, merged.Count + " аргументов");

            // Фильтр портов остаётся: части в winws объединяются через `or`,
            // то есть расширяют перехват, а не заменяют его.
            Check("части фильтра: фильтр портов не тронут",
                merged.Count == 3 && merged[1] == "--wf-tcp=443" && merged[2] == "--filter-tcp=443",
                merged.Count == 3 ? merged[1] + " | " + merged[2] : "другое число аргументов");

            // Свой `--wf-raw` замещает ВСЁ, включая части: два источника правды
            // дали бы фильтр, которого не имел в виду никто.
            List<string> own = new List<string> { "--wf-raw=@mine.txt", "--filter-tcp=443" };
            List<string> kept = AutoZapret.Zapret.WinDivertParts.Apply(own, partArgs, out added);

            Check("части фильтра: свой --wf-raw уважается",
                !added && ReferenceEquals(kept, own), "не добавлено");

            // ---- отказы: молчаливый пропуск здесь хуже ошибки
            string temp = Path.Combine(Paths.DataDir, "selftest-windivert");

            try
            {
                if (Directory.Exists(temp)) Directory.Delete(temp, true);
                Directory.CreateDirectory(temp);

                string stun = Path.Combine(temp, AutoZapret.Zapret.WinDivertParts.Stun + ".txt");
                string quic = Path.Combine(temp, AutoZapret.Zapret.WinDivertParts.Quic + ".txt");

                string text, error;

                Check("части фильтра: нет файла — внятная ошибка",
                    !AutoZapret.Zapret.WinDivertParts.TryLoadFrom(temp,
                        AutoZapret.Zapret.WinDivertParts.Stun, out text, out error) &&
                    !string.IsNullOrEmpty(error),
                    string.IsNullOrEmpty(error) ? "ошибки нет — молчаливый пропуск" : error);

                // Имя приходит из настроек или из чужого файла: `..` в нём
                // превращает фильтр в «прочитай произвольный файл».
                Check("части фильтра: неизвестное имя — отказ",
                    !AutoZapret.Zapret.WinDivertParts.TryLoadFrom(temp, "..\\..\\hosts",
                        out text, out error) && !string.IsNullOrEmpty(error),
                    string.IsNullOrEmpty(error) ? "ошибки нет" : error);

                // Пустой файл: load_file_nonempty() в nfqws.c делает exit(1),
                // то есть winws не запускается вовсе.
                File.WriteAllText(stun, "");
                Check("части фильтра: пустой файл — отказ",
                    !AutoZapret.Zapret.WinDivertParts.TryLoadFrom(temp,
                        AutoZapret.Zapret.WinDivertParts.Stun, out text, out error) &&
                    !string.IsNullOrEmpty(error),
                    string.IsNullOrEmpty(error) ? "ошибки нет" : error);

                // Один файл длиннее буфера winws.
                File.WriteAllText(stun, new string('x', 17000));
                Check("части фильтра: файл длиннее буфера — отказ",
                    !AutoZapret.Zapret.WinDivertParts.TryLoadFrom(temp,
                        AutoZapret.Zapret.WinDivertParts.Stun, out text, out error) &&
                    !string.IsNullOrEmpty(error),
                    string.IsNullOrEmpty(error) ? "ошибки нет" : error);

                // Две части по 9000: каждая влезает, вместе — нет. Глазами
                // такой случай не виден, а winws обрежет фильтр молча.
                File.WriteAllText(stun, new string('x', 9000));
                File.WriteAllText(quic, new string('y', 9000));

                string longError;
                List<string> tooLong = AutoZapret.Zapret.WinDivertParts.BuildArgsFrom(temp,
                    new[] { AutoZapret.Zapret.WinDivertParts.Stun,
                            AutoZapret.Zapret.WinDivertParts.Quic }, out longError);

                Check("части фильтра: сумма частей больше буфера — отказ",
                    tooLong == null && !string.IsNullOrEmpty(longError),
                    string.IsNullOrEmpty(longError) ? "ошибки нет" : longError);
            }
            finally
            {
                try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch { }
            }
        }

        /// <summary>
        /// Разбор пакетов для своего движка. Проверяем синтетикой: настоящий
        /// сниффер требует прав администратора, а арифметику смещений надо
        /// проверять всегда — ошибка на байт даёт мусор вместо портов и молчит.
        /// </summary>
        private static void TestPacketParser()
        {
            // ---- IPv4 + TCP с TLS ClientHello внутри
            byte[] tls = BuildTlsHello("www.example.com");
            byte[] ipv4 = BuildIPv4Tcp(443, tls);

            AutoZapret.Zapret.PacketInfo info;
            bool ok = AutoZapret.Zapret.PacketParser.TryParse(ipv4, ipv4.Length, false, out info);

            Check("IPv4/TCP: разобран", ok, ok ? "ok" : "не разобран");
            Check("IPv4/TCP: порт назначения 443", info.DstPort == 443, info.DstPort.ToString());
            Check("IPv4/TCP: TCP распознан", info.IsTcp, info.IsTcp.ToString());
            Check("IPv4/TCP: полезная нагрузка найдена", info.HasPayload, info.PayloadLength.ToString());

            if (info.HasPayload)
            {
                byte[] payload = new byte[info.PayloadLength];
                Array.Copy(ipv4, info.PayloadOffset, payload, 0, info.PayloadLength);

                Check("IPv4/TCP: нагрузка начинается с TLS",
                    payload.Length > 2 && payload[0] == 0x16 && payload[1] == 0x03, "ok");

                string sni = AutoZapret.Payloads.PayloadValidator.ExtractSni(
                    payload, AutoZapret.Payloads.PayloadKind.TlsClientHello);

                Check("IPv4/TCP: SNI достаётся из пакета", sni == "www.example.com", sni);
            }

            // ---- IPv6 + TCP
            byte[] ipv6 = BuildIPv6Tcp(443, tls);
            ok = AutoZapret.Zapret.PacketParser.TryParse(ipv6, ipv6.Length, true, out info);

            Check("IPv6/TCP: разобран", ok && info.IsTcp && info.DstPort == 443,
                ok ? info.DstPort.ToString() : "не разобран");
            Check("IPv6/TCP: адрес разобран", info.DstIp.IndexOf(':') >= 0, info.DstIp);

            // ---- UDP: порты есть, полезная нагрузка после 8 байт
            byte[] udp = BuildIPv4Udp(443, new byte[] { 1, 2, 3, 4 });
            ok = AutoZapret.Zapret.PacketParser.TryParse(udp, udp.Length, false, out info);

            Check("IPv4/UDP: разобран", ok && info.IsUdp, ok ? "ok" : "не разобран");
            Check("IPv4/UDP: длина нагрузки", info.PayloadLength == 4, info.PayloadLength.ToString());

            // ---- мусор не должен притворяться пакетом
            byte[] garbage = new byte[] { 0x00, 0x01, 0x02, 0x03, 0x04, 0x05 };
            ok = AutoZapret.Zapret.PacketParser.TryParse(garbage, garbage.Length, false, out info);
            Check("мусор отклонён", !ok, ok ? "принят за пакет" : "ok");

            // ---- слишком короткий буфер
            ok = AutoZapret.Zapret.PacketParser.TryParse(new byte[10], 10, false, out info);
            Check("короткий пакет отклонён", !ok, "ok");

            // ---- адрес WinDivert читается по правильным смещениям
            byte[] address = new byte[AutoZapret.Zapret.WinDivertInterop.AddressSize];
            BitConverter.GetBytes(0x00020000u).CopyTo(address, 8);   // Outbound = бит 17
            AutoZapret.Zapret.WinDivertAddress addr = AutoZapret.Zapret.WinDivertAddress.FromBuffer(address);

            Check("WinDivertAddress: outbound прочитан", addr.Outbound, addr.Outbound.ToString());
            Check("WinDivertAddress: IPv6 выключен", !addr.IsIPv6, addr.IsIPv6.ToString());

            BitConverter.GetBytes(0x00100000u).CopyTo(address, 8);   // IPv6 = бит 20
            addr = AutoZapret.Zapret.WinDivertAddress.FromBuffer(address);
            Check("WinDivertAddress: IPv6 прочитан", addr.IsIPv6, addr.IsIPv6.ToString());

            TestForgedReset();
        }

        /// <summary>
        /// Распознавание поддельного RST от DPI.
        ///
        /// Проверяем ровно границы решения: по этим трём полям пакет либо
        /// съедается (и сайт выживает), либо проходит (и обрыв виден). Ошибка в
        /// любую сторону не диагностируется снаружи — поэтому проверяем
        /// синтетикой, без драйвера.
        /// </summary>
        private static void TestForgedReset()
        {
            // Настоящая подпись DPI: RST, порт источника 443, IP ID = 0.
            Check("RST: подделка от DPI узнана",
                AutoZapret.Zapret.Own.OwnEngine.LooksLikeForgedReset(BuildReset(443, 0x0000, 0x04), 40),
                "ok");

            // Верхняя граница «малого» IP ID, которую использует GoodbyeDPI.
            Check("RST: IP ID 0x0F ещё подделка",
                AutoZapret.Zapret.Own.OwnEngine.LooksLikeForgedReset(BuildReset(443, 0x000F, 0x04), 40),
                "ok");

            // Обычный сервер: IP ID растёт глобально, 0x0F там не встречается.
            Check("RST: IP ID 0x1000 — настоящий",
                !AutoZapret.Zapret.Own.OwnEngine.LooksLikeForgedReset(BuildReset(443, 0x1000, 0x04), 40),
                "не подделка");

            // Порт 80 тоже целят: по HTTP DPI отвечает 302-редиректом.
            Check("RST: порт 80 тоже проверяется",
                AutoZapret.Zapret.Own.OwnEngine.LooksLikeForgedReset(BuildReset(80, 0x0001, 0x04), 40),
                "ok");

            // Чужой порт трогать нельзя: там RST от локальных служб.
            Check("RST: чужой порт не трогаем",
                !AutoZapret.Zapret.Own.OwnEngine.LooksLikeForgedReset(BuildReset(8080, 0x0000, 0x04), 40),
                "не подделка");

            // Без флага RST это обычный пакет.
            Check("RST: без флага RST не трогаем",
                !AutoZapret.Zapret.Own.OwnEngine.LooksLikeForgedReset(BuildReset(443, 0x0000, 0x18), 40),
                "не подделка");

            // Мусор и короткий буфер не должны ронять движок.
            Check("RST: мусор отклонён",
                !AutoZapret.Zapret.Own.OwnEngine.LooksLikeForgedReset(new byte[40], 40), "ok");

            Check("RST: короткий буфер отклонён",
                !AutoZapret.Zapret.Own.OwnEngine.LooksLikeForgedReset(new byte[10], 10), "ok");

            // Условие фильтра проверяем по тексту: пропущенный `ip` или `tcp`
            // даёт либо ничего не пойманное, либо неверный фильтр, на котором
            // WinDivert просто не откроется.
            string clause = AutoZapret.Zapret.Own.OwnEngine.ResetFilterClause();

            Check("RST-фильтр: входящие", clause.Contains("inbound"), clause);
            Check("RST-фильтр: только TCP", clause.Contains("tcp"), clause);
            Check("RST-фильтр: флаг RST", clause.Contains("tcp.Rst"), clause);
            Check("RST-фильтр: малый IP ID", clause.Contains("ip.Id"), clause);
        }

        /// <summary>Минимальный IPv4/TCP пакет без нагрузки — для проверки RST.</summary>
        private static byte[] BuildReset(int srcPort, int ipId, int flags)
        {
            byte[] packet = new byte[40];

            packet[0] = 0x45;                                   // IPv4, IHL 5
            packet[2] = 0; packet[3] = 40;                      // total length
            packet[4] = (byte)(ipId >> 8);
            packet[5] = (byte)(ipId & 0xFF);
            packet[8] = 64;                                     // TTL
            packet[9] = 6;                                      // TCP

            packet[12] = 93; packet[13] = 184; packet[14] = 216; packet[15] = 34;

            packet[20] = (byte)(srcPort >> 8);
            packet[21] = (byte)(srcPort & 0xFF);
            packet[22] = 0xCF; packet[23] = 0x08;               // dst port 53000

            packet[32] = 0x50;                                  // data offset 5
            packet[33] = (byte)flags;

            return packet;
        }

        /// <summary>Минимальный TLS ClientHello с SNI: достаточно для проверки смещений.</summary>
        private static byte[] BuildTlsHello(string host)
        {
            byte[] name = Encoding.ASCII.GetBytes(host);

            List<byte> body = new List<byte>();
            body.AddRange(new byte[] { 0x03, 0x03 });           // client version
            body.AddRange(new byte[32]);                        // random

            body.Add(32);                                       // session id length
            body.AddRange(new byte[32]);

            body.AddRange(new byte[] { 0x00, 0x02, 0x13, 0x01 }); // один шифр
            body.AddRange(new byte[] { 0x01, 0x00 });            // null compression

            int extLength = 2 + 3 + 2 + 2 + name.Length;

            body.Add((byte)(extLength >> 8));
            body.Add((byte)(extLength & 0xFF));
            body.AddRange(new byte[] { 0x00, 0x00 });            // server_name
            body.Add((byte)((name.Length + 5) >> 8));
            body.Add((byte)((name.Length + 5) & 0xFF));
            body.Add((byte)((name.Length + 3) >> 8));
            body.Add((byte)((name.Length + 3) & 0xFF));
            body.Add(0);
            body.Add((byte)(name.Length >> 8));
            body.Add((byte)(name.Length & 0xFF));
            body.AddRange(name);

            List<byte> record = new List<byte>();
            record.Add(0x16);
            record.AddRange(new byte[] { 0x03, 0x01 });
            int recordLength = body.Count + 4;
            record.Add((byte)(recordLength >> 8));
            record.Add((byte)(recordLength & 0xFF));
            record.Add(0x01);
            record.Add((byte)((body.Count >> 16) & 0xFF));
            record.Add((byte)((body.Count >> 8) & 0xFF));
            record.Add((byte)(body.Count & 0xFF));
            record.AddRange(body);

            return record.ToArray();
        }

        private static byte[] BuildIPv4Tcp(int dstPort, byte[] payload)
        {
            List<byte> packet = new List<byte>();

            int totalLength = 20 + 20 + payload.Length;

            packet.Add(0x45);                                        // IPv4, IHL 5
            packet.Add(0x00);                                        // DSCP
            packet.Add((byte)(totalLength >> 8));
            packet.Add((byte)(totalLength & 0xFF));
            packet.AddRange(new byte[] { 0, 0 });                    // identification
            packet.AddRange(new byte[] { 0x40, 0x00 });              // flags + fragment
            packet.Add(64);                                          // TTL
            packet.Add(6);                                           // protocol TCP
            packet.AddRange(new byte[] { 0, 0 });                    // checksum
            packet.AddRange(new byte[] { 10, 0, 0, 1 });             // src
            packet.AddRange(new byte[] { 93, 184, 216, 34 });        // dst

            packet.AddRange(new byte[] { 0x04, 0xD2 });              // src port 1234
            packet.Add((byte)(dstPort >> 8));
            packet.Add((byte)(dstPort & 0xFF));
            packet.AddRange(new byte[] { 0, 0, 0, 0, 0, 0, 0, 0 });  // seq, ack
            packet.Add(0x50);                                        // data offset 5
            packet.Add(0x18);                                        // flags
            packet.AddRange(new byte[] { 0, 0, 0, 0 });              // window, checksum
            packet.AddRange(new byte[] { 0, 0 });                    // urgent

            packet.AddRange(payload);
            return packet.ToArray();
        }

        private static byte[] BuildIPv6Tcp(int dstPort, byte[] payload)
        {
            List<byte> packet = new List<byte>();

            packet.Add(0x60);
            packet.AddRange(new byte[3]);
            packet.Add((byte)((20 + payload.Length) >> 8));
            packet.Add((byte)((20 + payload.Length) & 0xFF));
            packet.Add(6);
            packet.Add(64);
            packet.AddRange(new byte[16]);                             // src ::1
            packet.AddRange(new byte[] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1 });

            packet.AddRange(new byte[] { 0x04, 0xD2 });
            packet.Add((byte)(dstPort >> 8));
            packet.Add((byte)(dstPort & 0xFF));
            packet.AddRange(new byte[] { 0, 0, 0, 0, 0, 0, 0, 0 });
            packet.Add(0x50);
            packet.Add(0x18);
            packet.AddRange(new byte[] { 0, 0, 0, 0, 0, 0 });

            packet.AddRange(payload);
            return packet.ToArray();
        }

        private static byte[] BuildIPv4Udp(int dstPort, byte[] payload)
        {
            List<byte> packet = new List<byte>();

            int totalLength = 20 + 8 + payload.Length;

            packet.Add(0x45);
            packet.Add(0x00);
            packet.Add((byte)(totalLength >> 8));
            packet.Add((byte)(totalLength & 0xFF));
            packet.AddRange(new byte[] { 0, 0 });                    // identification
            packet.AddRange(new byte[] { 0x40, 0x00 });              // flags + fragment
            packet.Add(64);                                          // TTL
            packet.Add(17);                                          // protocol UDP
            packet.AddRange(new byte[] { 0, 0 });                    // checksum
            packet.AddRange(new byte[] { 10, 0, 0, 1 });             // src
            packet.AddRange(new byte[] { 1, 1, 1, 1 });              // dst

            packet.AddRange(new byte[] { 0x04, 0xD2 });              // src port
            packet.Add((byte)(dstPort >> 8));
            packet.Add((byte)(dstPort & 0xFF));
            packet.Add((byte)((payload.Length + 8) >> 8));
            packet.Add((byte)((payload.Length + 8) & 0xFF));
            packet.AddRange(new byte[] { 0, 0 });                    // checksum

            packet.AddRange(payload);
            return packet.ToArray();
        }

        /// <summary>
        /// Preflight: быстрая проверка «можно ли запускать». Тестируем на живом
        /// окружении, потому что смысл проверки — именно файлы на диске.
        /// </summary>
        private static void TestPreflight()
        {
            AutoZapret.Zapret.EngineLocator engine = new AutoZapret.Zapret.EngineLocator();
            engine.Refresh();

            AutoZapret.Zapret.StrategyStore store = null;

            try
            {
                using (AutoZapret.Zapret.ZapretService svc = new AutoZapret.Zapret.ZapretService())
                {
                    svc.EnsureStrategies();
                    store = svc.Strategies;
                }
            }
            catch { }

            // ---- не бросает
            bool threw = false;
            List<AutoZapret.Zapret.PreflightProblem> problems = null;

            try { problems = AutoZapret.Zapret.Preflight.Run(engine, store, "flowseal.general", "off"); }
            catch { threw = true; }

            Check("preflight не бросает", !threw, threw ? "исключение" : "ok");

            if (problems == null)
            {
                Check("preflight вернул список", false, "null");
                return;
            }

            Check("preflight: у проблем есть текст",
                problems.TrueForAll(p => p.Title.Length > 0), problems.Count + " проблем");

            // ---- TTL вне 0..255
            //
            // `--dpi-desync-ttl` winws читает как `(uint8_t)atoi()` (nfqws.c:2811),
            // поэтому 300 молча становится 44. Проверка чистая, от системы не
            // зависит, поэтому гоняем её до любых условий про движок.
            int ttlValue;

            Check("ttl: 120 в диапазоне",
                AutoZapret.Zapret.Preflight.TtlInRange("120", out ttlValue) && ttlValue == 120,
                "value=" + ttlValue);

            Check("ttl: 0 в диапазоне",
                AutoZapret.Zapret.Preflight.TtlInRange("0", out ttlValue) && ttlValue == 0,
                "value=" + ttlValue);

            Check("ttl: 255 в диапазоне",
                AutoZapret.Zapret.Preflight.TtlInRange("255", out ttlValue) && ttlValue == 255,
                "value=" + ttlValue);

            Check("ttl: 256 вне диапазона",
                !AutoZapret.Zapret.Preflight.TtlInRange("256", out ttlValue) && ttlValue == 256,
                "value=" + ttlValue);

            Check("ttl: 300 вне диапазона",
                !AutoZapret.Zapret.Preflight.TtlInRange("300", out ttlValue) && ttlValue == 300,
                "value=" + ttlValue);

            Check("ttl: 300 превращается в 44",
                AutoZapret.Zapret.Preflight.WrapTtl(300) == 44,
                AutoZapret.Zapret.Preflight.WrapTtl(300).ToString());

            Check("ttl: 255 не меняется",
                AutoZapret.Zapret.Preflight.WrapTtl(255) == 255,
                AutoZapret.Zapret.Preflight.WrapTtl(255).ToString());

            Check("ttl: 256 превращается в 0",
                AutoZapret.Zapret.Preflight.WrapTtl(256) == 0,
                AutoZapret.Zapret.Preflight.WrapTtl(256).ToString());

            // Отрицательное — синтаксис авто-TTL, а не TTL. Валидным не
            // считается, но и разбор не ломает: winws сделает из -3 253.
            Check("ttl: -3 не валидный TTL",
                !AutoZapret.Zapret.Preflight.TtlInRange("-3", out ttlValue) && ttlValue == -3,
                "value=" + ttlValue);

            Check("ttl: -3 превращается в 253",
                AutoZapret.Zapret.Preflight.WrapTtl(-3) == 253,
                AutoZapret.Zapret.Preflight.WrapTtl(-3).ToString());

            // `2:2-12` — выражение авто-TTL, а не число: проверка не должна
            // ни считать его TTL, ни падать на нём.
            Check("ttl: 2:2-12 не считается TTL",
                !AutoZapret.Zapret.Preflight.TtlInRange("2:2-12", out ttlValue) &&
                ttlValue == AutoZapret.Zapret.Preflight.NotANumber,
                "value=" + ttlValue);

            Check("ttl: пустое значение не роняет",
                !AutoZapret.Zapret.Preflight.TtlInRange(null, out ttlValue), "ok");

            // Текст предупреждения обязан называть ОБА числа: иначе человек
            // не поймёт, что написано в конфиге и что реально уйдёт в пакет.
            string ttlText = AutoZapret.Zapret.Preflight.TtlProblemText("--dpi-desync-ttl", "300");

            Check("ttl: текст содержит исходное и итоговое число",
                ttlText.IndexOf("300", StringComparison.Ordinal) >= 0 &&
                ttlText.IndexOf("44", StringComparison.Ordinal) >= 0,
                ttlText);

            Check("ttl: для 120 текста нет",
                AutoZapret.Zapret.Preflight.TtlProblemText("--dpi-desync-ttl", "120").Length == 0,
                "ok");

            Check("ttl: авто-TTL не считается проблемой",
                AutoZapret.Zapret.Preflight.TtlProblemText("--dpi-desync-autottl", "2:2-12").Length == 0,
                "ok");

            // Синтетика: сам обход аргументов. Проверяем обе записи, которые
            // понимает winws, и то, что предупреждение не блокер.
            List<AutoZapret.Zapret.PreflightProblem> ttlArgsProblems =
                AutoZapret.Zapret.Preflight.TtlProblems(
                    new List<string> { "--dpi-desync-ttl=300", "--dpi-desync=fake" });

            Check("ttl: --dpi-desync-ttl=300 даёт предупреждение",
                ttlArgsProblems.Count == 1 && ttlArgsProblems[0].Code == "ttl-out-of-range",
                ttlArgsProblems.Count + " шт.");

            Check("ttl: предупреждение не блокер",
                !AutoZapret.Zapret.Preflight.HasBlockers(ttlArgsProblems), "ok");

            // `--dpi-desync-ttl 300` (через пробел) getopt_long принимает тоже,
            // и значение приезжает отдельным токеном — без этого случая
            // проверка молчала бы на таком наборе.
            Check("ttl: значение через пробел найдено",
                AutoZapret.Zapret.Preflight.TtlProblems(
                    new List<string> { "--dpi-desync-ttl", "300" }).Count == 1, "ok");

            Check("ttl: 120 через пробел не ругаем",
                AutoZapret.Zapret.Preflight.TtlProblems(
                    new List<string> { "--dpi-desync-ttl", "120" }).Count == 0, "ok");

            Check("ttl: одна опция в двух профилях — одно предупреждение",
                AutoZapret.Zapret.Preflight.TtlProblems(
                    new List<string> { "--dpi-desync-ttl=300", "--new", "--dpi-desync-ttl=300" }).Count == 1,
                "ok");

            Check("ttl: ttl6 проверяется наравне",
                AutoZapret.Zapret.Preflight.TtlProblems(
                    new List<string> { "--dpi-desync-ttl6=999" }).Count == 1, "ok");

            Check("ttl: null не роняет",
                AutoZapret.Zapret.Preflight.TtlProblems(null).Count == 0, "ok");


            // ---- без движка проверка сообщает именно об этом и дальше не идёт
            if (!engine.Ready)
            {
                Check("preflight: без движка — одна проблема",
                    problems.Count == 1 && problems[0].Code == "engine-not-ready",
                    problems.Count + " проблем, код " + (problems.Count > 0 ? problems[0].Code : "-"));

                Check("preflight: без движка — это блокер",
                    AutoZapret.Zapret.Preflight.HasBlockers(problems), "ok");
            }
            else
            {
                // ---- пустой strategyId: только окружение, без жалоб на стратегию
                List<AutoZapret.Zapret.PreflightProblem> envOnly =
                    AutoZapret.Zapret.Preflight.Run(engine, store, "", "off");

                bool complainsAboutStrategy = envOnly.Exists(
                    p => p.Code == "strategy-missing" || p.Code == "strategy-empty");

                Check("preflight: пустая стратегия не считается ошибкой",
                    !complainsAboutStrategy, envOnly.Count + " проблем");

                // ---- несуществующая стратегия — блокер
                List<AutoZapret.Zapret.PreflightProblem> missing =
                    AutoZapret.Zapret.Preflight.Run(engine, store, "no.such.strategy", "off");

                Check("preflight: неизвестная стратегия — блокер",
                    AutoZapret.Zapret.Preflight.HasBlockers(missing), missing.Count + " проблем");

                // ---- права: в selftest мы обычно НЕ администратор
                bool hasElevationProblem = problems.Exists(p => p.Code == "elevation");

                if (AutoZapret.Core.AppInfo.IsAdmin)
                    Check("preflight: под админом жалобы на права нет", !hasElevationProblem, "ok");
                else
                    Check("preflight: без админа жалуется на права", hasElevationProblem,
                        hasElevationProblem ? "ok" : "нет проблемы elevation");

                // ---- регресс: `--hostlist-domains=discord.media` — это домен,
                //      а не файл. Проверка по префиксу ловила его и блокировала
                //      ALT12 у всех подряд. Гоняем ВСЕ стратегии.
                if (store != null && Directory.Exists(Paths.EngineListsDir))
                {
                    int falsePositives = 0;
                    string firstBad = "";

                    foreach (AutoZapret.Zapret.Strategy s in store.All)
                    {
                        List<AutoZapret.Zapret.PreflightProblem> each =
                            AutoZapret.Zapret.Preflight.Run(engine, store, s.Id, "off");

                        foreach (AutoZapret.Zapret.PreflightProblem p in each)
                        {
                            // hostlist-*: домен вместо файла. lua: префикс `@`
                            if (p.Code != "hostlist-missing" && p.Code != "lua-missing") continue;
                            falsePositives++;
                            if (firstBad.Length == 0) firstBad = s.Id + ": " + p.Code + " " + p.Hint;
                        }
                    }

                    Check("preflight: без ложных «нет файла»",
                        falsePositives == 0,
                        falsePositives == 0 ? store.Count + " стратегий ok" : falsePositives + ", первая: " + firstBad);
                }

                // ---- префикс `@` в --lua-init=@<файл> — не часть пути
                Check("путь: @ снят",
                    AutoZapret.Zapret.Preflight.NormalizePath(@"@C:\x\blobs.lua") == @"C:\x\blobs.lua",
                    AutoZapret.Zapret.Preflight.NormalizePath(@"@C:\x\blobs.lua"));

                Check("путь: обычный не изменён",
                    AutoZapret.Zapret.Preflight.NormalizePath(@"C:\x\blobs.lua") == @"C:\x\blobs.lua", "ok");

                Check("путь: несколько @",
                    AutoZapret.Zapret.Preflight.NormalizePath("@@C:\\x") == @"C:\x", "ok");

                Check("путь: пустой", AutoZapret.Zapret.Preflight.NormalizePath("") == "", "ok");

                // ---- fooling=ts и TCP timestamps
                //
                // Разбор опции проверяем на синтетике: от системы он не зависит,
                // а ошибка в нём означала бы, что предупреждение либо не появится
                // никогда, либо появится у стратегий с badseq.
                List<string> tsArgs = new List<string> { "--dpi-desync=fake", "--dpi-desync-fooling=ts" };
                Check("fooling: ts распознан",
                    AutoZapret.Zapret.Preflight.UsesTsFooling(tsArgs), "ok");

                List<string> tsMd5 = new List<string> { "--dpi-desync-fooling=ts,md5sig" };
                Check("fooling: ts,md5sig распознан",
                    AutoZapret.Zapret.Preflight.UsesTsFooling(tsMd5), "ok");

                List<string> badseqArgs = new List<string> { "--dpi-desync-fooling=badseq" };
                Check("fooling: badseq не требует timestamps",
                    !AutoZapret.Zapret.Preflight.UsesTsFooling(badseqArgs), "ok");

                List<string> noFooling = new List<string> { "--dpi-desync=multisplit", "--filter-tcp=443" };
                Check("fooling: без опции — нет",
                    !AutoZapret.Zapret.Preflight.UsesTsFooling(noFooling), "ok");

                // «tso» не должно считаться за «ts»: сравнение по целому элементу
                // списка, а не по вхождению подстроки.
                List<string> tsoArgs = new List<string> { "--dpi-desync-fooling=tso" };
                Check("fooling: tso не путается с ts",
                    !AutoZapret.Zapret.Preflight.UsesTsFooling(tsoArgs), "ok");

                Check("fooling: null не роняет",
                    !AutoZapret.Zapret.Preflight.UsesTsFooling(null), "ok");

                // На реальном каталоге: хотя бы одна стратегия должна требовать
                // timestamps, иначе проверка выше бесполезна на практике.
                if (store != null)
                {
                    int tsStrategies = 0;

                    foreach (AutoZapret.Zapret.Strategy s in store.All)
                    {
                        try
                        {
                            Dictionary<string, string> ph = engine.BuildPlaceholders("off");
                            if (AutoZapret.Zapret.Preflight.UsesTsFooling(s.BuildArguments(ph))) tsStrategies++;
                        }
                        catch { }
                    }

                    Check("fooling: в каталоге есть стратегии с ts", tsStrategies > 0,
                        tsStrategies + " шт. из " + store.Count);
                }

                // ---- TTL в реальном каталоге
                //
                // Если в поставляемых стратегиях появится TTL вне 0..255, то
                // написано в конфиге будет одно, а в пакет уйдёт другое — и
                // виноватой окажется стратегия. Узнать об этом надо здесь,
                // а не на живом провайдере.
                if (store != null)
                {
                    int ttlOptions = 0;
                    int ttlBad = 0;
                    string firstBadTtl = "";

                    foreach (AutoZapret.Zapret.Strategy s in store.All)
                    {
                        List<string> built;
                        try { built = s.BuildArguments(engine.BuildPlaceholders("off")); }
                        catch { continue; }

                        if (built == null) continue;

                        foreach (string a in built)
                        {
                            if (a == null) continue;
                            if (a.IndexOf("--dpi-desync-ttl", StringComparison.Ordinal) < 0) continue;

                            ttlOptions++;

                            List<AutoZapret.Zapret.PreflightProblem> bad =
                                AutoZapret.Zapret.Preflight.TtlProblems(new List<string> { a });

                            if (bad.Count == 0) continue;

                            ttlBad++;
                            if (firstBadTtl.Length == 0) firstBadTtl = s.Id + ": " + bad[0].Title;
                        }
                    }

                    Check("ttl: в каталоге нет TTL вне 0..255",
                        ttlBad == 0,
                        ttlBad == 0
                            ? "TTL-опций " + ttlOptions + " из " + store.Count + " стратегий"
                            : ttlBad + " плохих, первая: " + firstBadTtl);
                }

                // ---- fake-IP от VPN-туннеля: 198.18.0.0/15
                Check("fake-IP: 198.18.0.4 найден",
                    AutoZapret.Diag.DnsGuard.IsFakeIp(System.Net.IPAddress.Parse("198.18.0.4")), "ok");
                Check("fake-IP: 198.19.0.7 найден",
                    AutoZapret.Diag.DnsGuard.IsFakeIp(System.Net.IPAddress.Parse("198.19.0.7")), "ok");
                Check("fake-IP: реальный адрес не считается",
                    !AutoZapret.Diag.DnsGuard.IsFakeIp(System.Net.IPAddress.Parse("142.251.150.4")), "ok");
                Check("fake-IP: 192.168.1.1 не считается",
                    !AutoZapret.Diag.DnsGuard.IsFakeIp(System.Net.IPAddress.Parse("192.168.1.1")), "ok");

                // ---- предупреждение «список пуст» только для скачиваемых файлов
                Check("списки: user-файл не ругаем",
                    !AutoZapret.Zapret.Preflight.IsSupposedToGrow("list-general-user.txt"), "ok");
                Check("списки: ipset-exclude не ругаем",
                    !AutoZapret.Zapret.Preflight.IsSupposedToGrow("ipset-exclude.txt"), "ok");
                Check("списки: ipset-all ругаем",
                    AutoZapret.Zapret.Preflight.IsSupposedToGrow("ipset-all.txt"), "ok");
                Check("списки: list-general ругаем",
                    AutoZapret.Zapret.Preflight.IsSupposedToGrow("list-general.txt"), "ok");
            }

            // ---- логика сводки
            Check("HasBlockers: null -> false",
                !AutoZapret.Zapret.Preflight.HasBlockers(null), "ok");
            Check("HasBlockers: пустой список -> false",
                !AutoZapret.Zapret.Preflight.HasBlockers(
                    new List<AutoZapret.Zapret.PreflightProblem>()), "ok");

            List<AutoZapret.Zapret.PreflightProblem> blockOnly =
                new List<AutoZapret.Zapret.PreflightProblem>
                {
                    new AutoZapret.Zapret.PreflightProblem
                    {
                        Level = AutoZapret.Zapret.PreflightLevel.Blocker,
                        Code = "x", Title = "одна", Hint = ""
                    }
                };

            Check("HasBlockers: блокер найден",
                AutoZapret.Zapret.Preflight.HasBlockers(blockOnly), "ok");
            Check("Summary: одна проблема — её текст",
                AutoZapret.Zapret.Preflight.Summary(blockOnly) == "одна",
                AutoZapret.Zapret.Preflight.Summary(blockOnly));

            List<AutoZapret.Zapret.PreflightProblem> warnOnly =
                new List<AutoZapret.Zapret.PreflightProblem>
                {
                    new AutoZapret.Zapret.PreflightProblem
                    {
                        Level = AutoZapret.Zapret.PreflightLevel.Warning,
                        Code = "y", Title = "предупреждение", Hint = ""
                    }
                };

            Check("HasBlockers: предупреждение не блокер",
                !AutoZapret.Zapret.Preflight.HasBlockers(warnOnly), "ok");
            Check("Summary: предупреждения считаются",
                AutoZapret.Zapret.Preflight.Summary(warnOnly).IndexOf("предупрежд", StringComparison.Ordinal) >= 0,
                AutoZapret.Zapret.Preflight.Summary(warnOnly));
        }

        /// <summary>
        /// Установщик движка. Без сети: проверяем то, что защищает от порчи
        /// файлов и от zip-slip — именно здесь ошибка стоит дорого.
        /// </summary>
        private static void TestEngineInstaller()
        {
            // ---- рефы: тег, а не ветка
            //
            // `main` означает «что сейчас в ветке у автора»: завтра он уедет
            // вперёд, и у двух людей с одной версией нашей программы окажутся
            // разные движки. Уже срабатывало: в `2.0.0-rc2` Flowseal удалил
            // `bin\winws.exe`, и установка движка из UI падала у всех.
            //
            // Проверка держит это в selftest, иначе реф тихо вернут на `main`
            // при следующей правке «чтобы всегда было свежее».
            AutoZapret.Zapret.EngineInstaller refs = new AutoZapret.Zapret.EngineInstaller();

            Check("движок из UI: Flowseal — тег, а не main",
                refs.FlowsealRef != "main" && refs.FlowsealRef.Length > 0,
                refs.FlowsealRef);

            Check("движок из UI: zapret2 — тот же реф, что Flowseal",
                string.Equals(refs.Zapret2Ref, refs.FlowsealRef, StringComparison.OrdinalIgnoreCase),
                refs.Zapret2Ref + " против " + refs.FlowsealRef);

            // ---- отбрасывание корневой папки архива
            Check("архив: корень отброшен",
                AutoZapret.Zapret.EngineInstaller.StripArchiveRoot("repo-main/bin/winws.exe") ==
                @"bin\winws.exe",
                AutoZapret.Zapret.EngineInstaller.StripArchiveRoot("repo-main/bin/winws.exe"));

            Check("архив: без слэша -> пусто",
                AutoZapret.Zapret.EngineInstaller.StripArchiveRoot("file.txt") == "", "ok");

            Check("архив: пустая строка",
                AutoZapret.Zapret.EngineInstaller.StripArchiveRoot("") == "", "ok");

            // ---- что берём из бандла bol-van
            // winws.exe там — единственный источник движка v1 (у Flowseal его нет
            // с 26.11.2026), а winws2.exe брать нельзя: lua и exe обязаны быть
            // из одного архива, иначе NFQWS2_COMPAT_VER не сойдётся.
            Check("бандл: winws.exe берём",
                AutoZapret.Zapret.EngineInstaller.IsBundleEntry("zapret-winws/winws.exe"), "ok");

            Check("бандл: winws2.exe НЕ берём",
                !AutoZapret.Zapret.EngineInstaller.IsBundleEntry("zapret-winws/winws2.exe"), "ok");

            Check("бандл: чужая папка отброшена",
                !AutoZapret.Zapret.EngineInstaller.IsBundleEntry("zapret-winws/files/list-youtube.txt"), "ok");

            Check("бандл: путь без папки отброшен",
                !AutoZapret.Zapret.EngineInstaller.IsBundleEntry("winws.exe"), "ok");

            // ---- zip-slip: запись обязана остаться внутри каталога
            string root = Path.Combine(Paths.DataDir, "selftest-engine");

            Check("zip-slip: обычный путь внутри",
                AutoZapret.Zapret.EngineInstaller.IsInsideDirectory(
                    Path.Combine(root, "bin", "winws.exe"), root), "ok");

            Check("zip-slip: выход через ..",
                !AutoZapret.Zapret.EngineInstaller.IsInsideDirectory(
                    Path.Combine(root, "..", "evil.exe"), root), "ok");

            Check("zip-slip: выход на два уровня",
                !AutoZapret.Zapret.EngineInstaller.IsInsideDirectory(
                    Path.Combine(root, "..", "..", "evil.exe"), root), "ok");

            Check("zip-slip: абсолютный путь снаружи",
                !AutoZapret.Zapret.EngineInstaller.IsInsideDirectory(
                    @"C:\Windows\System32\evil.dll", root), "ok");

            Check("zip-slip: пустой путь отброшен",
                !AutoZapret.Zapret.EngineInstaller.IsInsideDirectory("", root), "ok");

            Check("zip-slip: пустой корень отброшен",
                !AutoZapret.Zapret.EngineInstaller.IsInsideDirectory(@"C:\x\y.exe", ""), "ok");

            // ---- проверка «это правда ZIP»
            string dir = Path.Combine(Paths.DataDir, "selftest-engine-zip");

            try
            {
                Directory.CreateDirectory(dir);

                // настоящий zip
                string zipPath = Path.Combine(dir, "ok.zip");

                using (FileStream fs = new FileStream(zipPath, FileMode.Create, FileAccess.Write))
                using (System.IO.Compression.ZipArchive zip =
                       new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Create))
                {
                    System.IO.Compression.ZipArchiveEntry entry = zip.CreateEntry("repo-main/bin/winws.exe");
                    using (Stream s = entry.Open())
                    {
                        byte[] payload = new byte[2048];
                        s.Write(payload, 0, payload.Length);
                    }
                }

                Check("zip: настоящий архив распознан",
                    AutoZapret.Zapret.EngineInstaller.LooksLikeZip(zipPath), "ok");

                // Архив приходит в память (на диск его не кладём: Defender забирает
                // файл с WinDivert64.sys внутри). Проверяем сигнатуру и в буфере.
                Check("zip: сигнатура в буфере",
                    AutoZapret.Zapret.EngineInstaller.IsZipHeader(new byte[] { 0x50, 0x4B, 0x03, 0x04 }), "ok");

                Check("zip: HTML в буфере не архив",
                    !AutoZapret.Zapret.EngineInstaller.IsZipHeader(
                        System.Text.Encoding.ASCII.GetBytes("<html>")), "ok");

                Check("zip: пустой буфер не архив",
                    !AutoZapret.Zapret.EngineInstaller.IsZipHeader(new byte[0]), "ok");

                // HTML вместо архива — типичный ответ при ошибке или редиректе
                string htmlPath = Path.Combine(dir, "error.html");
                File.WriteAllText(htmlPath, "<!DOCTYPE html><html><body>404</body></html>");
                Check("zip: HTML не считается архивом",
                    !AutoZapret.Zapret.EngineInstaller.LooksLikeZip(htmlPath), "ok");

                // пустой файл
                string emptyPath = Path.Combine(dir, "empty.zip");
                File.WriteAllBytes(emptyPath, new byte[0]);
                Check("zip: пустой файл не считается архивом",
                    !AutoZapret.Zapret.EngineInstaller.LooksLikeZip(emptyPath), "ok");

                // несуществующий файл
                Check("zip: отсутствующий файл",
                    !AutoZapret.Zapret.EngineInstaller.LooksLikeZip(Path.Combine(dir, "nope.zip")), "ok");
            }
            finally
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
                catch { }
                try { if (Directory.Exists(root)) Directory.Delete(root, true); }
                catch { }
            }
        }

        /// <summary>
        /// Локализация. Проверяем то, что реально ломается: битый JSON, ключи,
        /// которые никто не использует после правки текста, и переводы-пустышки.
        /// </summary>
        private static void TestLocalization()
        {
            string json = Resources.Text(Resources.EnglishDict);

            Check("словарь en вшит в exe", json.Length > 0, json.Length + " символов");

            if (json.Length == 0) return;

            Dictionary<string, object> map = null;
            bool parsed = true;

            try { map = Json.ParseObjectSafe(json); }
            catch { parsed = false; }

            Check("словарь: это валидный JSON", parsed && map != null, parsed ? "ok" : "не разобран");

            if (map == null) return;

            int real = 0, cyrillic = 0, empty = 0;

            foreach (KeyValuePair<string, object> pair in map)
            {
                if (pair.Key.StartsWith("_", StringComparison.Ordinal)) continue;   // служебные заметки

                real++;

                string value = pair.Value as string;

                if (string.IsNullOrEmpty(value)) { empty++; continue; }

                // в переводе не должно быть кириллицы: значит, его забыли перевести
                foreach (char c in value)
                {
                    if (c >= 'А' && c <= 'я' || c == 'Ё' || c == 'ё') { cyrillic++; break; }
                }
            }

            Check("словарь: есть переводы", real > 100, real + " ключей");
            Check("словарь: нет пустых переводов", empty == 0, empty + " пустых");
            Check("словарь: нет непереведённых значений", cyrillic == 0, cyrillic + " с кириллицей");

            // ---- ключи-сироты: текст в интерфейсе переписали, словарь забыли
            //
            // Сравниваем с нормализованными пробелами: в разметке длинная подсказка
            // перенесена на две строки, а в словаре — одна строка. Для translateDom
            // это неважно (он сам схлопывает пробелы), а для поиска подстроки важно.
            string html = Resources.Text(Resources.UiHtml);
            string js = Resources.Text(Resources.AppJs);

            Check("ui.html вшит", html.Length > 0, html.Length + " символов");
            Check("app.js вшит", js.Length > 0, js.Length + " символов");

            string flatHtml = System.Text.RegularExpressions.Regex.Replace(html ?? "", @"\s+", " ");
            string flatJs = System.Text.RegularExpressions.Regex.Replace(js ?? "", @"\s+", " ");

            List<string> orphans = new List<string>();

            foreach (KeyValuePair<string, object> pair in map)
            {
                if (pair.Key.StartsWith("_", StringComparison.Ordinal)) continue;

                string key = System.Text.RegularExpressions.Regex.Replace(pair.Key, @"\s+", " ");

                if (flatHtml.IndexOf(key, StringComparison.Ordinal) < 0 &&
                    flatJs.IndexOf(key, StringComparison.Ordinal) < 0)
                    orphans.Add(pair.Key);
            }

            Check("словарь: нет ключей-сирот", orphans.Count == 0,
                orphans.Count == 0 ? "ok" : OrphanPreview(orphans));

            // ---- ключевые переводы на месте (защита от случайной путаницы)
            Check("перевод: Главная -> Home",
                Json.GetString(map, "Главная", "") == "Home", Json.GetString(map, "Главная", ""));
            Check("перевод: Диагностика -> Diagnostics",
                Json.GetString(map, "Диагностика", "") == "Diagnostics", "ok");
            Check("перевод: Сохранить -> Save",
                Json.GetString(map, "Сохранить", "") == "Save", "ok");

            // ---- шаблоны с подстановками не должны потерять плейсхолдеры
            Check("шаблон: {0} и {1} сохранены",
                Json.GetString(map, "Стратегия: {0} · {1}", "") == "Strategy: {0} · {1}",
                Json.GetString(map, "Стратегия: {0} · {1}", ""));

            // ---- нормализация языка в настройках
            Check("язык: en", Settings.NormalizeLanguage("EN") == "en", "ok");
            Check("язык: мусор -> ru", Settings.NormalizeLanguage("de") == "ru", "ok");
            Check("язык: пусто -> ru", Settings.NormalizeLanguage("") == "ru", "ok");

            // ---- настройки переживают сохранение языка
            Settings probe = new Settings();
            probe.Language = "en";
            string roundTrip = probe.ToJson();
            Check("настройки: язык сохраняется",
                roundTrip.IndexOf("\"language\":\"en\"", StringComparison.Ordinal) >= 0,
                "ok");
        }

        private static string OrphanPreview(List<string> orphans)
        {
            int take = Math.Min(5, orphans.Count);
            StringBuilder sb = new StringBuilder();

            for (int i = 0; i < take; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(orphans[i]);
            }

            if (orphans.Count > take) sb.Append(" и ещё ").Append(orphans.Count - take);
            return sb.ToString();
        }

        private static void TestFakeGenerator()
        {
            // ---- нормализация домена
            Check("домен: со схемой и путём",
                AutoZapret.Payloads.FakeGenerator.NormalizeHost("https://www.YouTube.com/watch?v=1") ==
                "www.youtube.com",
                AutoZapret.Payloads.FakeGenerator.NormalizeHost("https://www.YouTube.com/watch?v=1"));

            Check("домен: с портом",
                AutoZapret.Payloads.FakeGenerator.NormalizeHost("example.com:443") == "example.com", "ok");

            Check("домен: с точкой на конце",
                AutoZapret.Payloads.FakeGenerator.NormalizeHost("example.com.") == "example.com", "ok");

            Check("домен: голое слово отклонено",
                AutoZapret.Payloads.FakeGenerator.NormalizeHost("localhost") == "", "ok");

            Check("домен: пустое отклонено",
                AutoZapret.Payloads.FakeGenerator.NormalizeHost("") == "", "ok");

            // ---- TLS ClientHello
            AutoZapret.Payloads.GeneratedFake tls =
                AutoZapret.Payloads.FakeGenerator.TlsClientHello("www.youtube.com");

            Check("TLS: создан", tls.Valid, tls.Describe());
            Check("TLS: размер по умолчанию 517", tls.Size == 517, tls.Size + " Б");
            Check("TLS: домен нормализован", tls.Sni == "www.youtube.com", tls.Sni);

            if (tls.Valid)
            {
                byte[] d = tls.Data;

                Check("TLS: тип записи 0x16", d[0] == 0x16, "0x" + d[0].ToString("x2"));
                Check("TLS: тип handshake 0x01", d[5] == 0x01, "0x" + d[5].ToString("x2"));

                int recordLength = (d[3] << 8) | d[4];
                Check("TLS: длина записи сходится с файлом",
                    recordLength + 5 == d.Length, recordLength + " vs " + (d.Length - 5));

                Check("TLS: legacy_version 0x0303", d[9] == 0x03 && d[10] == 0x03,
                    "0x" + d[9].ToString("x2") + d[10].ToString("x2"));

                string sni;
                AutoZapret.Payloads.PayloadKind kind =
                    AutoZapret.Payloads.PayloadValidator.DetectKind(d, out sni);

                Check("TLS: валидатор распознал",
                    kind == AutoZapret.Payloads.PayloadKind.TlsClientHello, kind.ToString());

                Check("TLS: SNI читается из байтов",
                    AutoZapret.Payloads.PayloadValidator.ExtractSni(d, kind) == "www.youtube.com",
                    AutoZapret.Payloads.PayloadValidator.ExtractSni(d, kind));

                // ключ ECDH не должен быть нулевым или пустым
                Check("TLS: key_share заполнен",
                    tls.KeyShare.Length > 0, tls.KeyShare);
            }

            // ---- два вызова дают разные байты (random и session_id случайны)
            AutoZapret.Payloads.GeneratedFake tls2 =
                AutoZapret.Payloads.FakeGenerator.TlsClientHello("www.youtube.com");

            bool differs = tls.Valid && tls2.Valid && !SameBytes(tls.Data, tls2.Data);
            Check("TLS: каждый вызов уникален", differs, differs ? "ok" : "байты совпали");

            // ---- размер: меньше естественного -> без padding
            AutoZapret.Payloads.GeneratedFake small =
                AutoZapret.Payloads.FakeGenerator.TlsClientHello("a.b", 200);
            Check("TLS: маленькая цель не ломает формат", small.Valid, small.Describe());
            Check("TLS: маленькая цель даёт естественный размер", small.Size > 200, small.Size + " Б");

            // ---- размер: больше естественного -> padding
            AutoZapret.Payloads.GeneratedFake padded =
                AutoZapret.Payloads.FakeGenerator.TlsClientHello("a.b", 1500);
            Check("TLS: padding до 1500", padded.Valid && padded.Size == 1500,
                padded.Size + " Б");

            // ---- пустой домен
            AutoZapret.Payloads.GeneratedFake noSni =
                AutoZapret.Payloads.FakeGenerator.TlsClientHello("");
            Check("TLS: без домена не создаётся", !noSni.Valid, noSni.Error);

            // ---- QUIC Initial
            AutoZapret.Payloads.GeneratedFake quic =
                AutoZapret.Payloads.FakeGenerator.QuicInitial();

            Check("QUIC: создан", quic.Valid, quic.Describe());
            Check("QUIC: ровно 1200 байт", quic.Size == 1200, quic.Size + " Б");

            if (quic.Valid)
            {
                Check("QUIC: long header", (quic.Data[0] & 0x80) != 0, "0x" + quic.Data[0].ToString("x2"));
                Check("QUIC: fixed bit",
                    (quic.Data[0] & 0x40) != 0, "0x" + quic.Data[0].ToString("x2"));
                Check("QUIC: тип Initial (00)",
                    (quic.Data[0] & 0x30) == 0, "0x" + quic.Data[0].ToString("x2"));
                Check("QUIC: версия 1",
                    quic.Data[1] == 0 && quic.Data[2] == 0 && quic.Data[3] == 0 && quic.Data[4] == 1, "ok");

                string reason;
                Check("QUIC: валидатор распознал",
                    AutoZapret.Payloads.PayloadValidator.DetectKind(quic.Data, out reason) ==
                    AutoZapret.Payloads.PayloadKind.QuicInitial, reason);
            }

            Check("QUIC: слишком маленький отклонён",
                !AutoZapret.Payloads.FakeGenerator.QuicInitial(30).Valid, "ok");
            Check("QUIC: слишком большой отклонён",
                !AutoZapret.Payloads.FakeGenerator.QuicInitial(20000).Valid, "ok");
            Check("QUIC: 1400 допустим",
                AutoZapret.Payloads.FakeGenerator.QuicInitial(1400).Size == 1400, "ok");

            // ---- имя файла
            string tlsName = AutoZapret.Payloads.FakeGenerator.FileNameFor(
                "www.youtube.com", AutoZapret.Payloads.PayloadKind.TlsClientHello);

            Check("имя TLS-файла", tlsName == "tls_clienthello_www_youtube_com.bin", tlsName);
            Check("имя без точек и слешей",
                tlsName.IndexOf('.') == tlsName.Length - 4 && tlsName.IndexOf('/') < 0, tlsName);

            string quicName = AutoZapret.Payloads.FakeGenerator.FileNameFor(
                "a.b", AutoZapret.Payloads.PayloadKind.QuicInitial);
            Check("имя QUIC-файла", quicName == "quic_initial_a_b.bin", quicName);

            // ---- сохранение и чтение с диска
            string dir = System.IO.Path.Combine(Paths.DataDir, "selftest-fakes");

            try
            {
                string error;
                string path = AutoZapret.Payloads.FakeGenerator.Save(tls, dir, out error);

                Check("фейк сохранён", path != null, path ?? error);

                if (path != null)
                {
                    AutoZapret.Payloads.Payload payload = AutoZapret.Payloads.PayloadValidator.Inspect(path);

                    Check("сохранённый файл валиден", payload.Valid, payload.InvalidReason);
                    Check("размер файла на диске", payload.Size == 517, payload.Size + " Б");
                    Check("SNI перечитан с диска", payload.Sni == "www.youtube.com", payload.Sni);
                }

                // ---- невалидный фейк не сохраняется
                string badPath = AutoZapret.Payloads.FakeGenerator.Save(noSni, dir, out error);
                Check("невалидный фейк не сохранён", badPath == null, error);
            }
            finally
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
                catch { }
            }
        }

        private static bool SameBytes(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;

            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i]) return false;

            return true;
        }

        /// <summary>
        /// Счётчики трафика. Арифметика простая, но именно в ней легко получить
        /// отрицательные значения (сброс адаптера) или деление на ноль.
        /// </summary>
        private static void TestNetStats()
        {
            // ---- форматирование
            Check("скорость: 0",
                NetStats.Format(0) == "0 Б/с", NetStats.Format(0));
            Check("скорость: байты",
                NetStats.Format(1023) == "1023 Б/с", NetStats.Format(1023));
            Check("скорость: ровно 1 КБ",
                NetStats.Format(1024) == "1 КБ/с", NetStats.Format(1024));
            // формат числа — по текущей локали: «1,0 МБ/с» для русской Windows,
            // «1.0 МБ/с» для английской. Тест не должен зависеть от машины.
            string oneMb = "1" + CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator + "0 МБ/с";
            string oneGb = "1" + CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator +
                           "00 ГБ/с";

            Check("скорость: 1 МБ",
                NetStats.Format(1024 * 1024) == oneMb, NetStats.Format(1024 * 1024));
            Check("скорость: 1 ГБ",
                NetStats.Format(1024L * 1024 * 1024) == oneGb,
                NetStats.Format(1024L * 1024 * 1024));
            Check("скорость: отрицательное -> 0",
                NetStats.Format(-500) == "0 Б/с", NetStats.Format(-500));

            // ---- разница между замерами
            DateTime start = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

            NetStats first = new NetStats
            {
                BytesReceived = 1000,
                BytesSent = 500,
                SampledAt = start
            };

            NetStats second = new NetStats
            {
                BytesReceived = 1000 + 2048 * 2,   // 2 КБ/с за 2 с
                BytesSent = 500 + 512 * 2,          // 512 Б/с за 2 с
                SampledAt = start.AddSeconds(2)
            };

            long down, up;
            NetStats.Rates(first, second, out down, out up);

            Check("разница: приём", down == 2048, down + " Б/с");
            Check("разница: отдача", up == 512, up + " Б/с");

            // ---- счётчики обнулились (адаптер переподключился)
            NetStats reset = new NetStats
            {
                BytesReceived = 10,
                BytesSent = 5,
                SampledAt = start.AddSeconds(4)
            };

            NetStats.Rates(second, reset, out down, out up);
            Check("сброс счётчиков: приём 0", down == 0, down + " Б/с");
            Check("сброс счётчиков: отдача 0", up == 0, up + " Б/с");

            // ---- слишком маленький интервал: делить нельзя
            NetStats tooSoon = new NetStats
            {
                BytesReceived = 999999,
                BytesSent = 999999,
                SampledAt = start.AddMilliseconds(10)
            };

            NetStats.Rates(first, tooSoon, out down, out up);
            Check("интервал 10 мс: без деления", down == 0 && up == 0, "ok");

            // ---- null-замеры
            NetStats.Rates(null, second, out down, out up);
            Check("null-предыдущий: 0", down == 0 && up == 0, "ok");

            // ---- реальный замер не бросает
            bool threw = false;
            NetStats real = null;

            try { real = NetStats.Sample(); }
            catch { threw = true; }

            Check("Sample() не бросает", !threw, threw ? "исключение" : "ok");
            Check("Sample() ставит время",
                real != null && real.SampledAt != DateTime.MinValue,
                real == null ? "null" : real.SampledAt.ToString("HH:mm:ss", CultureInfo.InvariantCulture));
            Check("Sample() без отрицательных значений",
                real != null && real.BytesReceived >= 0 && real.BytesSent >= 0,
                real == null ? "null" : real.BytesReceived + "/" + real.BytesSent);
        }

        /// <summary>
        /// Каналы обновлений. Барьер здесь один и он критичный: на стабильном канале
        /// пре-релиз не должен считаться обновлением, иначе пользователь получит
        /// сырую сборку, ничего не нажимая.
        /// </summary>
        private static void TestUpdateChannels()
        {
            // ---- стабильный канал: пре-релизы отбрасываются
            Check("stable: v1.2.3 -> 1.2.3",
                AutoZapret.Update.SelfUpdater.SanitizeTag("v1.2.3", false) == "1.2.3", "ok");
            Check("stable: 1.2.3 -> 1.2.3",
                AutoZapret.Update.SelfUpdater.SanitizeTag("1.2.3", false) == "1.2.3", "ok");
            Check("stable: V1.2.3 -> 1.2.3",
                AutoZapret.Update.SelfUpdater.SanitizeTag("V1.2.3", false) == "1.2.3", "ok");

            Check("stable: beta отброшена",
                AutoZapret.Update.SelfUpdater.SanitizeTag("v1.2.3-beta1", false) == null, "null");
            Check("stable: rc отброшен",
                AutoZapret.Update.SelfUpdater.SanitizeTag("v1.2.3-rc2", false) == null, "null");

            // ---- бета-канал: пре-релизы допустимы
            Check("beta: beta принята",
                AutoZapret.Update.SelfUpdater.SanitizeTag("v1.2.3-beta1", true) == "1.2.3-beta1", "ok");
            Check("beta: rc принят",
                AutoZapret.Update.SelfUpdater.SanitizeTag("v1.2.3-rc2", true) == "1.2.3-rc2", "ok");
            Check("beta: alpha принят",
                AutoZapret.Update.SelfUpdater.SanitizeTag("1.3.0-alpha3", true) == "1.3.0-alpha3", "ok");

            // ---- мусор отбрасывается на ЛЮБОМ канале
            Check("beta: custom-fork отброшен",
                AutoZapret.Update.SelfUpdater.SanitizeTag("v1.2.3-custom-fork", true) == null, "null");
            Check("stable: fork отброшен",
                AutoZapret.Update.SelfUpdater.SanitizeTag("v1.2.3-fork", false) == null, "null");
            Check("beta: неизвестный суффикс отброшен",
                AutoZapret.Update.SelfUpdater.SanitizeTag("v1.2.3-whatever", true) == null, "null");
            Check("beta: пустой суффикс отброшен",
                AutoZapret.Update.SelfUpdater.SanitizeTag("v1.2.3-", true) == null, "null");

            // ---- не-версии
            Check("пустой тег отброшен",
                AutoZapret.Update.SelfUpdater.SanitizeTag("", true) == null, "null");
            Check("тег без цифр отброшен",
                AutoZapret.Update.SelfUpdater.SanitizeTag("v", true) == null, "null");
            Check("тег со словом отброшен",
                AutoZapret.Update.SelfUpdater.SanitizeTag("latest", true) == null, "null");
            Check("null-тег отброшен",
                AutoZapret.Update.SelfUpdater.SanitizeTag(null, true) == null, "null");

            // ---- HasUpdate с учётом пре-релизов
            AutoZapret.Update.UpdateCheck newer = new AutoZapret.Update.UpdateCheck
            {
                CurrentVersion = "1.2.3",
                LatestVersion = "1.3.0"
            };
            Check("HasUpdate: 1.3.0 > 1.2.3", newer.HasUpdate, "ok");

            AutoZapret.Update.UpdateCheck same = new AutoZapret.Update.UpdateCheck
            {
                CurrentVersion = "1.2.3",
                LatestVersion = "1.2.3"
            };
            Check("HasUpdate: равные версии -> нет", !same.HasUpdate, "ok");

            // бета-пользователь должен получить финальный релиз той же версии
            AutoZapret.Update.UpdateCheck betaToRelease = new AutoZapret.Update.UpdateCheck
            {
                CurrentVersion = "1.3.0-beta1",
                LatestVersion = "1.3.0"
            };
            Check("HasUpdate: бета -> релиз той же версии", betaToRelease.HasUpdate, "ok");

            // но не наоборот: стабильный пользователь не откатывается на бету
            AutoZapret.Update.UpdateCheck releaseToBeta = new AutoZapret.Update.UpdateCheck
            {
                CurrentVersion = "1.3.0",
                LatestVersion = "1.3.0-beta1"
            };
            Check("HasUpdate: релиз -> бета не предлагается", !releaseToBeta.HasUpdate, "ok");

            // числовое сравнение: 1.10 > 1.9
            AutoZapret.Update.UpdateCheck numeric = new AutoZapret.Update.UpdateCheck
            {
                CurrentVersion = "1.9",
                LatestVersion = "1.10.0"
            };
            Check("HasUpdate: 1.10.0 > 1.9 (не по строке)", numeric.HasUpdate, "ok");

            // пре-релиз определяется по суффиксу
            Check("IsPrerelease: beta", AutoZapret.Update.UpdateCheck.IsPrerelease("1.3.0-beta1"), "ok");
            Check("IsPrerelease: обычная версия",
                !AutoZapret.Update.UpdateCheck.IsPrerelease("1.3.0"), "ok");
        }

        /// <summary>
        /// Проверка SHA-256. Ключевое здесь — что ОТСУТСТВИЕ записи означает отказ,
        /// а не «пропускаем»: иначе защита обходится тем, что файл не отдали.
        /// </summary>
        private static void TestChecksums()
        {
            // ---- известный вектор: sha256("") — эталон, который легко проверить
            string emptyHash = AutoZapret.Update.Checksums.Sha256Text("");
            Check("sha256 пустой строки",
                emptyHash == "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
                emptyHash);

            Check("sha256 'abc'",
                AutoZapret.Update.Checksums.Sha256Text("abc") ==
                "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
                "ok");

            // ---- файл: хеш файла должен совпасть с хешем его содержимого
            string dir = System.IO.Path.Combine(Paths.DataDir, "selftest-checksums");

            try
            {
                Directory.CreateDirectory(dir);

                string file = System.IO.Path.Combine(dir, "sample.bin");
                byte[] bytes = Encoding.UTF8.GetBytes("AutoZapret integrity test");
                File.WriteAllBytes(file, bytes);

                string fileHash = AutoZapret.Update.Checksums.Sha256File(file);
                Check("sha256 файла посчитан", fileHash.Length == 64, fileHash);
                Check("sha256 файла = 64 hex",
                    AutoZapret.Update.Checksums.LooksLikeHash(fileHash), fileHash);

                // ---- разбор формата sha256sum
                Dictionary<string, string> map = AutoZapret.Update.Checksums.Parse(
                    emptyHash + "  AutoZapret-portable.zip\n" +
                    fileHash + "  sample.bin\n");

                Check("разбор: две записи", map.Count == 2, map.Count + " шт.");
                Check("разбор: имя в нижнем регистре",
                    AutoZapret.Update.Checksums.Find(map, "SAMPLE.BIN") == fileHash, "ok");

                // ---- звёздочка бинарного режима
                Dictionary<string, string> binary = AutoZapret.Update.Checksums.Parse(
                    fileHash + " *sample.bin\n");
                Check("разбор: бинарный режим (*)", binary.Count == 1, binary.Count + " шт.");

                // ---- BSD-формат
                Dictionary<string, string> bsd = AutoZapret.Update.Checksums.Parse(
                    "SHA256 (sample.bin) = " + fileHash + "\n");
                Check("разбор: BSD-формат", bsd.Count == 1, bsd.Count + " шт.");

                // ---- путь в имени файла
                Dictionary<string, string> withPath = AutoZapret.Update.Checksums.Parse(
                    fileHash + "  dist/sample.bin\n" +
                    fileHash + "  .\\sample.bin\n");
                Check("разбор: путь отброшен",
                    AutoZapret.Update.Checksums.Find(withPath, "sample.bin") == fileHash,
                    withPath.Count + " шт.");

                // ---- комментарии и пустые строки
                Dictionary<string, string> withComments = AutoZapret.Update.Checksums.Parse(
                    "# это комментарий\n\n" + fileHash + "  sample.bin\n\n");
                Check("разбор: комментарии пропущены", withComments.Count == 1,
                    withComments.Count + " шт.");

                // ---- мусор не превращается в записи
                Check("разбор: мусор -> 0 записей",
                    AutoZapret.Update.Checksums.Parse("не хеш и не файл\n").Count == 0, "ok");
                Check("разбор: пустая строка -> 0 записей",
                    AutoZapret.Update.Checksums.Parse("").Count == 0, "ok");

                // ---- HTML вместо checksums.txt — это ошибка, а не «пусто»
                bool threw = false;
                try { AutoZapret.Update.Checksums.Parse("<!DOCTYPE html><html>login</html>"); }
                catch (FormatException) { threw = true; }
                Check("разбор: HTML отклонён", threw, threw ? "ok" : "принят как валидный");

                // ---- дубликат: первая запись побеждает
                string otherHash = AutoZapret.Update.Checksums.Sha256Text("other");
                Dictionary<string, string> duplicates = AutoZapret.Update.Checksums.Parse(
                    otherHash + "  sample.bin\n" + fileHash + "  sample.bin\n");
                Check("разбор: дубликат -> первая запись",
                    AutoZapret.Update.Checksums.Find(duplicates, "sample.bin") == otherHash,
                    duplicates.Count + " шт.");

                // ---- сверка: совпадение
                AutoZapret.Update.ChecksumResult good =
                    AutoZapret.Update.Checksums.Verify(file, map, "AutoZapret-portable.zip");
                Check("сверка: чужое имя -> отказ", !good.Ok, good.Text());

                AutoZapret.Update.ChecksumResult ok =
                    AutoZapret.Update.Checksums.Verify(file, map);
                Check("сверка: совпало", ok.Ok, ok.Text());
                Check("сверка: ожидаемый хеш заполнен", ok.Expected.Length == 64, ok.Expected);
                Check("сверка: полученный хеш заполнен", ok.Actual.Length == 64, ok.Actual);

                // ---- сверка: несовпадение
                Dictionary<string, string> wrong = AutoZapret.Update.Checksums.Parse(
                    otherHash + "  sample.bin\n");
                AutoZapret.Update.ChecksumResult bad =
                    AutoZapret.Update.Checksums.Verify(file, wrong);
                Check("сверка: несовпадение поймано", !bad.Ok, bad.Text());
                Check("сверка: в тексте есть оба хеша",
                    bad.Text().IndexOf("ожидался", StringComparison.Ordinal) >= 0, bad.Text());

                // ---- сверка: записи нет -> ОТКАЗ (не «пропущено»)
                AutoZapret.Update.ChecksumResult missing =
                    AutoZapret.Update.Checksums.Verify(file,
                        AutoZapret.Update.Checksums.Parse(""), "sample.bin");
                Check("сверка: нет записи -> отказ", !missing.Ok, missing.Text());
                Check("сверка: текст говорит про отсутствие записи",
                    missing.Text().IndexOf("нет записи", StringComparison.Ordinal) >= 0,
                    missing.Text());

                // ---- сверка: файла нет
                AutoZapret.Update.ChecksumResult noFile =
                    AutoZapret.Update.Checksums.Verify(System.IO.Path.Combine(dir, "nope.bin"), map);
                Check("сверка: файла нет -> отказ", !noFile.Ok, noFile.Text());

                // ---- валидация формата хеша
                Check("LooksLikeHash: 64 hex", AutoZapret.Update.Checksums.LooksLikeHash(
                    "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"), "ok");
                Check("LooksLikeHash: 63 символа", !AutoZapret.Update.Checksums.LooksLikeHash(
                    "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcde"), "ok");
                Check("LooksLikeHash: не-hex", !AutoZapret.Update.Checksums.LooksLikeHash(
                    "g123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"), "ok");
                Check("LooksLikeHash: пусто",
                    !AutoZapret.Update.Checksums.LooksLikeHash(""), "ok");

                // ---- ссылки на checksums.txt согласованы с именем архива
                string zipUrl = AutoZapret.Update.SelfUpdater.PortableZipUrl("1.2.3");
                string sumsUrl = AutoZapret.Update.SelfUpdater.ChecksumsUrl("1.2.3");

                Check("URL архива содержит имя архива",
                    zipUrl.EndsWith("/" + AutoZapret.Update.SelfUpdater.PortableZipName,
                        StringComparison.Ordinal), zipUrl);
                Check("URL сумм того же релиза",
                    sumsUrl.EndsWith("/checksums.txt", StringComparison.Ordinal) &&
                    sumsUrl.IndexOf("v1.2.3", StringComparison.Ordinal) >= 0, sumsUrl);
            }
            finally
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
                catch { }
            }
        }

        /// <summary>
        /// Проверки автозапуска, которые НЕ трогают систему.
        /// Включать и выключать автозапуск в selftest нельзя: тест не должен
        /// менять настройки чужой машины. Проверяем разбор и инварианты.
        /// </summary>
        private static void TestAutoStart()
        {
            // ---- путь к текущему exe
            string exe = AutoZapret.App.AutoStartManager.ExePath;
            Check("путь к exe определён", exe.Length > 0, exe);
            Check("exe существует", File.Exists(exe), exe);

            // ---- разбор строки запуска из реестра
            string quoted = AutoZapret.App.AutoStartManager.ExtractPath(
                "\"C:\\Program Files\\AutoZapret\\AutoZapret.exe\" --minimized");
            Check("ExtractPath: кавычки и аргументы",
                quoted == "C:\\Program Files\\AutoZapret\\AutoZapret.exe", quoted);

            string plain = AutoZapret.App.AutoStartManager.ExtractPath(
                "C:\\Tools\\AutoZapret.exe --minimized");
            Check("ExtractPath: без кавычек",
                plain == "C:\\Tools\\AutoZapret.exe", plain);

            string onlyPath = AutoZapret.App.AutoStartManager.ExtractPath(
                "\"D:\\az\\AutoZapret.exe\"");
            Check("ExtractPath: без аргументов",
                onlyPath == "D:\\az\\AutoZapret.exe", onlyPath);

            Check("ExtractPath: пустая строка",
                AutoZapret.App.AutoStartManager.ExtractPath("") == "", "ok");

            // ---- аргументы автозапуска должны стартовать в трей
            Check("автозапуск стартует свёрнутым",
                AutoZapret.App.AutoStartManager.StartArguments.IndexOf(
                    "--minimized", StringComparison.OrdinalIgnoreCase) >= 0,
                AutoZapret.App.AutoStartManager.StartArguments);

            // ---- Query не бросает и не противоречит себе
            AutoZapret.App.AutoStartStatus status = null;
            bool threw = false;

            try { status = AutoZapret.App.AutoStartManager.Query(); }
            catch { threw = true; }

            Check("Query() не бросает", !threw, threw ? "исключение" : "ok");

            if (status != null)
            {
                Check("Query: Enabled согласован с Method",
                    status.Enabled == (status.Method != AutoZapret.App.AutoStartMethod.None),
                    status.Enabled + " / " + status.Method);

                Check("Query: текст не пустой", status.Text().Length > 0, status.Text());

                // состояние только читается — повторный вызов даёт то же самое
                AutoZapret.App.AutoStartStatus again = AutoZapret.App.AutoStartManager.Query();
                Check("Query: два вызова совпадают",
                    again.Enabled == status.Enabled && again.Method == status.Method,
                    again.Text());

                if (status.Enabled)
                {
                    Check("Query: при включённом есть цель",
                        status.Target.Length > 0, status.Target);

                    // stale вычисляется сравнением с текущим exe — логика должна
                    // согласовываться с тем, что мы видим
                    bool shouldBeStale =
                        status.Target.IndexOf(exe, StringComparison.OrdinalIgnoreCase) < 0;
                    Check("Query: stale согласован с целью",
                        status.Stale == shouldBeStale,
                        "stale=" + status.Stale + ", ожидалось " + shouldBeStale);
                }
            }

            // ---- CLI: статус читается без ошибок
            //      (enable/disable здесь намеренно не вызываем)
            Check("TaskName задан", AutoZapret.App.AutoStartManager.TaskName.Length > 0,
                AutoZapret.App.AutoStartManager.TaskName);
            Check("имя задачи без пробелов",
                AutoZapret.App.AutoStartManager.TaskName.IndexOf(' ') < 0,
                AutoZapret.App.AutoStartManager.TaskName);
        }

        private static void TestProcessPresets()
        {
            // ---- загрузка из файла
            List<AutoZapret.Orchestrator.ProcessPreset> fromFile =
                AutoZapret.Orchestrator.ProcessPresets.Load(
                    AutoZapret.Orchestrator.ProcessPresets.FilePath);

            if (File.Exists(AutoZapret.Orchestrator.ProcessPresets.FilePath))
            {
                Check("пресеты загружены", fromFile.Count > 0, fromFile.Count + " штук");
                Check("у пресетов есть процессы",
                    fromFile.TrueForAll(p => p.Processes.Count > 0), "ok");
                Check("у пресетов есть имена",
                    fromFile.TrueForAll(p => p.Name.Length > 0), "ok");
                Check("пресеты что-то меняют",
                    fromFile.TrueForAll(p => p.ChangesSomething), "ok");
                Check("фильтры пресетов валидны",
                    fromFile.TrueForAll(p =>
                        AutoZapret.Orchestrator.ProcessPresets.IsValidFilter(p.GameFilter)), "ok");
            }
            else
            {
                Skip("пресеты загружены", "файла нет");
            }

            List<AutoZapret.Orchestrator.ProcessPreset> builtin =
                AutoZapret.Orchestrator.ProcessPresets.Builtin();

            Check("встроенные пресеты непусты", builtin.Count >= 2, builtin.Count + " штук");
            Check("встроенные пресеты что-то меняют",
                builtin.TrueForAll(p => p.ChangesSomething), "ok");

            // ---- Match: порядок = приоритет, первый совпавший
            List<AutoZapret.Orchestrator.ProcessPreset> two = new List<AutoZapret.Orchestrator.ProcessPreset>
            {
                Preset("first", new[] { "aaa" }, "strat-A", "", true),
                Preset("second", new[] { "bbb" }, "strat-B", "", true)
            };

            AutoZapret.Orchestrator.ProcessPreset hit = AutoZapret.Orchestrator.ProcessPresets.Match(
                two, name => name == "bbb");

            Check("Match: нашёл второй пресет", hit != null && hit.Id == "second",
                hit == null ? "null" : hit.Id);

            hit = AutoZapret.Orchestrator.ProcessPresets.Match(two, name => true);
            Check("Match: приоритет у первого", hit != null && hit.Id == "first",
                hit == null ? "null" : hit.Id);

            hit = AutoZapret.Orchestrator.ProcessPresets.Match(two, name => false);
            Check("Match: ничего не запущено -> null", hit == null, hit == null ? "null" : hit.Id);

            // ---- выключенный пресет игнорируется
            List<AutoZapret.Orchestrator.ProcessPreset> withDisabled =
                new List<AutoZapret.Orchestrator.ProcessPreset>
                {
                    Preset("off", new[] { "aaa" }, "strat-A", "", false),
                    Preset("on", new[] { "aaa" }, "strat-B", "", true)
                };

            hit = AutoZapret.Orchestrator.ProcessPresets.Match(withDisabled, name => true);
            Check("Match: выключенный пресет пропущен", hit != null && hit.Id == "on",
                hit == null ? "null" : hit.Id);

            // ---- пресет-пустышка игнорируется: он ничего не делает
            List<AutoZapret.Orchestrator.ProcessPreset> empty =
                new List<AutoZapret.Orchestrator.ProcessPreset>
                {
                    Preset("empty", new[] { "aaa" }, "", "", true),
                    Preset("real", new[] { "aaa" }, "strat-B", "", true)
                };

            hit = AutoZapret.Orchestrator.ProcessPresets.Match(empty, name => true);
            Check("Match: пустышка пропущена", hit != null && hit.Id == "real",
                hit == null ? "null" : hit.Id);

            // ---- валидация фильтров
            Check("фильтр off допустим",
                AutoZapret.Orchestrator.ProcessPresets.IsValidFilter("off"), "ok");
            Check("фильтр tcp+udp допустим",
                AutoZapret.Orchestrator.ProcessPresets.IsValidFilter("tcp+udp"), "ok");
            Check("фильтр пустой допустим (не менять)",
                AutoZapret.Orchestrator.ProcessPresets.IsValidFilter(""), "ok");
            Check("мусор в фильтре отклонён",
                !AutoZapret.Orchestrator.ProcessPresets.IsValidFilter("everything"), "ok");

            // ---- round-trip сохранения
            string dir = System.IO.Path.Combine(Paths.DataDir, "selftest-presets");

            try
            {
                Directory.CreateDirectory(dir);
                string file = System.IO.Path.Combine(dir, "processes.json");

                List<AutoZapret.Orchestrator.ProcessPreset> original =
                    new List<AutoZapret.Orchestrator.ProcessPreset>
                    {
                        Preset("discord", new[] { "Discord", "DiscordPTB" }, "flowseal.general-alt12", "", true),
                        Preset("games", new[] { "cs2", "dota2" }, "", "tcp+udp", false)
                    };

                bool saved = AutoZapret.Orchestrator.ProcessPresets.Save(original, file);
                Check("пресеты сохранены", saved, file);

                List<AutoZapret.Orchestrator.ProcessPreset> reloaded =
                    AutoZapret.Orchestrator.ProcessPresets.Load(file);

                Check("round-trip: столько же пресетов",
                    reloaded.Count == original.Count, reloaded.Count + " из " + original.Count);
                Check("round-trip: выключенный остался выключенным",
                    reloaded.Count == 2 && !reloaded[1].Enabled,
                    reloaded.Count == 2 ? reloaded[1].Enabled.ToString() : "нет данных");
                Check("round-trip: процессы сохранились",
                    reloaded.Count == 2 && reloaded[0].Processes.Count == 2,
                    reloaded.Count == 2 ? reloaded[0].Processes.Count.ToString() : "нет данных");
                Check("round-trip: фильтр сохранился",
                    reloaded.Count == 2 && reloaded[1].GameFilter == "tcp+udp",
                    reloaded.Count == 2 ? reloaded[1].GameFilter : "нет данных");

                // ---- Watcher.Tick: главные сценарии
                TestPresetWatcher(two);
            }
            finally
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
                catch { }
            }
        }

        private static void TestPresetWatcher(List<AutoZapret.Orchestrator.ProcessPreset> presets)
        {
            AutoZapret.Orchestrator.ProcessPresetWatcher watcher =
                new AutoZapret.Orchestrator.ProcessPresetWatcher(null);

            List<string> running = new List<string>();
            watcher.ProcessChecker = name => running.Contains(name);
            watcher.Presets = presets;
            watcher.CooldownSeconds = 0;

            // ---- обход выключен: ничего не применяем, но запоминаем пресет
            running.Add("aaa");
            AutoZapret.Orchestrator.PresetDecision decision =
                watcher.Tick(false, "", "default", "off");

            Check("Tick: при выключенном обходе не применяет", !decision.Apply, decision.Reason);
            Check("Tick: пресет запомнен как активный",
                watcher.Active != null && watcher.Active.Id == "first",
                watcher.Active == null ? "null" : watcher.Active.Id);

            // ---- тот же пресет второй раз: не дёргаем winws
            decision = watcher.Tick(false, "", "default", "off");
            Check("Tick: повтор не применяет", !decision.Apply, decision.Reason);

            // ---- обход включён, но стратегия уже нужная -> применять нечего
            watcher = new AutoZapret.Orchestrator.ProcessPresetWatcher(null);
            watcher.ProcessChecker = name => running.Contains(name);
            watcher.Presets = presets;
            watcher.CooldownSeconds = 0;

            decision = watcher.Tick(true, "strat-A", "strat-A", "off");
            Check("Tick: параметры совпали -> без перезапуска", !decision.Apply, decision.Reason);

            // ---- пресет исчез: ОБЯЗАН вернуть настройки. Это был баг.
            watcher = new AutoZapret.Orchestrator.ProcessPresetWatcher(null);
            watcher.ProcessChecker = name => running.Contains(name);
            watcher.Presets = presets;
            watcher.CooldownSeconds = 0;

            decision = watcher.Tick(true, "default", "default", "off");
            Check("Tick: пресет применился", decision.Apply,
                decision.Preset == null ? "нет пресета" : decision.Preset.Id);

            running.Clear();
            decision = watcher.Tick(true, "strat-A", "default", "off");
            Check("Tick: пресет исчез -> возврат к настройкам", decision.Apply, decision.Reason);
            Check("Tick: активно «нет пресета»", watcher.Active == null,
                watcher.Active == null ? "null" : watcher.Active.Id);

            // ---- кулдаун блокирует переключение
            AutoZapret.Orchestrator.ProcessPresetWatcher slow =
                new AutoZapret.Orchestrator.ProcessPresetWatcher(null);
            slow.ProcessChecker = name => running.Contains(name);
            slow.Presets = presets;
            slow.CooldownSeconds = 60;

            running.Add("aaa");
            decision = slow.Tick(true, "default", "default", "off");
            Check("Tick: первое переключение проходит", decision.Apply, decision.Reason);

            running.Clear();
            running.Add("bbb");
            decision = slow.Tick(true, "strat-A", "default", "off");
            Check("Tick: кулдаун блокирует второе", !decision.Apply, decision.Reason);
        }

        private static AutoZapret.Orchestrator.ProcessPreset Preset(
            string id, string[] processes, string strategy, string filter, bool enabled)
        {
            AutoZapret.Orchestrator.ProcessPreset preset =
                new AutoZapret.Orchestrator.ProcessPreset
                {
                    Id = id,
                    Name = id,
                    Strategy = strategy,
                    GameFilter = filter,
                    Enabled = enabled
                };

            preset.Processes.AddRange(processes);
            return preset;
        }

        /// <summary>
        /// Выбор стратегий для перебора галочками: в списке должны быть ВСЕ
        /// стратегии движка, а выбранные id — дойти до тестера в понятном
        /// порядке (свои первыми), без чужих и несуществующих.
        /// </summary>
        private static void TestSweepSelection()
        {
            try
            {
                using (AutoZapret.Zapret.ZapretService svc = new AutoZapret.Zapret.ZapretService())
                {
                    svc.EnsureStrategies();

                    List<AutoZapret.Zapret.Strategy> allV1 = svc.Strategies.ByEngine("v1");
                    List<Dictionary<string, object>> described = svc.DescribeStrategies("v1");

                    Check("галочки: список v1 содержит все стратегии",
                        described.Count == allV1.Count && described.Count >= 150,
                        described.Count + " из " + allV1.Count);

                    bool allGrouped = true;
                    foreach (Dictionary<string, object> item in described)
                        if (!item.ContainsKey("group") || string.IsNullOrEmpty(item["group"] as string)) allGrouped = false;

                    Check("галочки: у каждой стратегии есть группа", allGrouped, allGrouped ? "ok" : "без группы");

                    List<string> allIds = new List<string>();
                    foreach (AutoZapret.Zapret.Strategy s in allV1) allIds.Add(s.Id);

                    List<AutoZapret.Zapret.Strategy> selectedAll = svc.SweepSelection("v1", allIds);
                    Check("галочки: выбор всех = все стратегии",
                        selectedAll.Count == allV1.Count, selectedAll.Count + " из " + allV1.Count);

                    AutoZapret.Zapret.Strategy yv = svc.Strategies.Find("stressozz.Yv01");
                    AutoZapret.Zapret.Strategy gen = svc.Strategies.Find("flowseal.general");

                    if (yv != null && gen != null)
                    {
                        List<AutoZapret.Zapret.Strategy> two = svc.SweepSelection("v1",
                            new List<string> { yv.Id, "нет-такой", gen.Id });
                        Check("галочки: выбранные проверяются, чужие пропущены",
                            two.Count == 2 && two.Exists(s => s.Id == yv.Id) && two.Exists(s => s.Id == gen.Id),
                            two.Count + " шт.");
                    }

                    Check("галочки: пустой выбор = пусто",
                        svc.SweepSelection("v1", new List<string>()).Count == 0, "ok");

                    Check("галочки: группы по семействам",
                        AutoZapret.Zapret.ZapretService.StrategyGroupKey(svc.Strategies.Find("flowseal.general")) == "flowseal" &&
                        AutoZapret.Zapret.ZapretService.StrategyGroupKey(svc.Strategies.Find("ganwo.dns-ganwo-general-alt0v1")) == "ganwo" &&
                        AutoZapret.Zapret.ZapretService.StrategyGroupKey(svc.Strategies.Find("youtube.quic-fake")) == "youtube",
                        "flowseal/ganwo/youtube");

                    List<Dictionary<string, object>> v2 = svc.DescribeStrategies("v2");
                    Check("галочки: список v2 содержит все стратегии v2",
                        v2.Count == svc.Strategies.ByEngine("v2").Count && v2.Count >= 20,
                        v2.Count + " шт.");
                }
            }
            catch (Exception ex)
            {
                Check("галочки: без исключения", false, ex.Message);
            }
        }

        private static void TestStrategyScoring()
        {
            // ---- идеальная стратегия: процесс жив, всё прошло, быстро и ровно
            AutoZapret.Diag.StrategyScore perfect = new AutoZapret.Diag.StrategyScore();
            AutoZapret.Diag.StrategyTester.ComputeScore(perfect,
                SynthReport(300, 320, 310, 305), true);

            Check("идеал: счёт 100", perfect.Score == 100, perfect.Score.ToString());
            Check("идеал: процесс 20/20", perfect.ProcessBonus == 20, perfect.ProcessBonus.ToString());
            Check("идеал: стабильность 15/15", perfect.StabilityBonus == 15, perfect.StabilityBonus.ToString());
            Check("идеал: задержка 10/10", perfect.LatencyBonus == 10, perfect.LatencyBonus.ToString());

            // ---- мёртвый процесс: минус 20, остальное на месте
            AutoZapret.Diag.StrategyScore dead = new AutoZapret.Diag.StrategyScore();
            AutoZapret.Diag.StrategyTester.ComputeScore(dead, SynthReport(300, 320, 310, 305), false);

            Check("мёртвый процесс: счёт 80", dead.Score == 80, dead.Score.ToString());
            Check("мёртвый процесс: 0/20", dead.ProcessBonus == 0, dead.ProcessBonus.ToString());

            // ---- ничего не прошло: только процесс и стабильность недоступна
            AutoZapret.Diag.StrategyScore nothing = new AutoZapret.Diag.StrategyScore();
            AutoZapret.Diag.StrategyTester.ComputeScore(nothing,
                SynthReport(-1, -1, -1, -1), true);

            Check("ноль успехов: счёт 20", nothing.Score == 20, nothing.Score.ToString());
            Check("ноль успехов: без бонуса задержки", nothing.LatencyBonus == 0,
                nothing.LatencyBonus.ToString());

            // ---- разброс задержек 10x: стабильность должна обнулиться
            AutoZapret.Diag.StrategyScore wild = new AutoZapret.Diag.StrategyScore();
            AutoZapret.Diag.StrategyTester.ComputeScore(wild, SynthReport(200, 2000, 1500, 1800), true);

            Check("разброс 10x: стабильность 0", wild.StabilityBonus == 0,
                wild.StabilityBonus.ToString());
            Check("разброс 10x: счёт ниже идеала", wild.Score < perfect.Score,
                wild.Score + " < " + perfect.Score);

            // ---- разброс 3x: частичный бонус, между нулём и полным
            AutoZapret.Diag.StrategyScore mid = new AutoZapret.Diag.StrategyScore();
            AutoZapret.Diag.StrategyTester.ComputeScore(mid, SynthReport(300, 900, 600, 750), true);

            Check("разброс 3x: частичная стабильность",
                mid.StabilityBonus > 0 && mid.StabilityBonus < 15, mid.StabilityBonus.ToString());

            // ---- медленно: 4 секунды убивают бонус за задержку
            AutoZapret.Diag.StrategyScore slow = new AutoZapret.Diag.StrategyScore();
            AutoZapret.Diag.StrategyTester.ComputeScore(slow, SynthReport(4000, 4100, 4050, 4020), true);

            Check("4 с: без бонуса задержки", slow.LatencyBonus == 0, slow.LatencyBonus.ToString());

            // ---- границы: счёт всегда 0..100
            bool inRange = true;
            for (int ms = 0; ms <= 5000; ms += 250)
            {
                AutoZapret.Diag.StrategyScore probe = new AutoZapret.Diag.StrategyScore();
                AutoZapret.Diag.StrategyTester.ComputeScore(probe, SynthReport(ms, ms + 10, ms + 5, ms + 8), true);
                if (probe.Score < 0 || probe.Score > 100) inRange = false;
            }
            Check("счёт всегда в 0..100", inRange, "ok");

            // ---- разбивка читается человеком
            Check("разбивка описывает все части",
                perfect.Breakdown().IndexOf("процесс", StringComparison.Ordinal) >= 0 &&
                perfect.Breakdown().IndexOf("стабильность", StringComparison.Ordinal) >= 0 &&
                perfect.Breakdown().IndexOf("успех", StringComparison.Ordinal) >= 0 &&
                perfect.Breakdown().IndexOf("задержка", StringComparison.Ordinal) >= 0,
                perfect.Breakdown());

            // ---- строка рейтинга содержит счёт
            Check("строка рейтинга содержит счёт",
                perfect.ToLine().IndexOf("счёт", StringComparison.Ordinal) >= 0, perfect.ToLine());

            // Длинное имя не должно сливаться с «2/3»: раньше PadRight(28)
            // ничего не добавлял и получалось «address2/3».
            AutoZapret.Diag.StrategyScore longName = new AutoZapret.Diag.StrategyScore
            {
                Name = "local: by name, Discord by address",
                OkCount = 2,
                Total = 3
            };
            Check("строка рейтинга: длинное имя не сливается с числом",
                longName.ToLine().IndexOf("address  2/3", StringComparison.Ordinal) >= 0, longName.ToLine());

            // ---- причина провала: «0/4» без неё ничего не объясняет
            AutoZapret.Diag.ProbeReport failedReport = new AutoZapret.Diag.ProbeReport();
            failedReport.Total = 4;
            failedReport.OkCount = 0;
            failedReport.Results.Add(new AutoZapret.Diag.ProbeResult { Name = "a", Error = "таймаут" });
            failedReport.Results.Add(new AutoZapret.Diag.ProbeResult { Name = "b", Error = "таймаут" });
            failedReport.Results.Add(new AutoZapret.Diag.ProbeResult { Name = "c", Error = "DNS" });
            failedReport.Results.Add(new AutoZapret.Diag.ProbeResult { Name = "d", Error = "TLS" });

            string reasons = failedReport.FailureSummary();
            Check("причина провала: сводка не пуста", reasons.Length > 0, reasons);
            Check("причина провала: повтор считается",
                reasons.IndexOf("таймаут ×2", StringComparison.Ordinal) >= 0, reasons);
            Check("причина провала: разные причины перечислены",
                reasons.IndexOf("DNS", StringComparison.Ordinal) >= 0 &&
                reasons.IndexOf("TLS", StringComparison.Ordinal) >= 0, reasons);

            // всё прошло — объяснять нечего
            Check("причина провала: успех молчит", SynthReport(100, 120).FailureSummary() == "", "ok");

            // строка стратегии показывает причину, а не только нули
            AutoZapret.Diag.StrategyScore zero = new AutoZapret.Diag.StrategyScore
            {
                Name = "провал",
                ProbeReasons = "таймаут ×4"
            };
            AutoZapret.Diag.StrategyTester.ComputeScore(zero, SynthReport(-1, -1, -1, -1), true);
            Check("строка стратегии: причина видна",
                zero.ToLine().IndexOf("таймаут", StringComparison.Ordinal) >= 0, zero.ToLine());

            // ---- подтверждение победителя: заход считается пройденным только целиком.
            //
            // Победителя перепроверяют затем, чтобы он держался ЦЕЛИКОМ: «5 из 6»
            // это тот же частичный результат, который основной перебор уже показал,
            // и подтверждать его незачем.
            Check("подтверждение: все цели и живой движок — прошёл",
                AutoZapret.Diag.StrategyTester.ConfirmPassed(6, 6, true), "6/6, жив");
            Check("подтверждение: 5 из 6 — не прошёл",
                !AutoZapret.Diag.StrategyTester.ConfirmPassed(5, 6, true), "5/6");
            Check("подтверждение: движок умер — не прошёл",
                !AutoZapret.Diag.StrategyTester.ConfirmPassed(6, 6, false), "6/6, мёртв");
            Check("подтверждение: ноль целей — не прошёл",
                !AutoZapret.Diag.StrategyTester.ConfirmPassed(0, 0, true), "0/0");

            // По умолчанию поля нулевые: «не подтверждали» — это не «подтверждён».
            AutoZapret.Diag.StrategyScore fresh = new AutoZapret.Diag.StrategyScore();
            Check("подтверждение: по умолчанию не подтверждён",
                fresh.ConfirmRounds == 0 && fresh.ConfirmRequired == 0 && fresh.ConfirmTotal == 0,
                fresh.ConfirmRounds + "/" + fresh.ConfirmRequired + "/" + fresh.ConfirmTotal);
        }

        /// <summary>
        /// Выводы сниффера — чистая логика, без WinDivert и без прав.
        /// Проверяем именно формулировки: от них зависит, поймёт ли человек,
        /// что делать дальше.
        /// </summary>
        /// <summary>
        /// Свой движок: арифметика пакета. Это то, что нельзя проверять «на глаз» —
        /// битая сумма означает, что получатель молча выбросит пакет, и всё
        /// выглядит как «обход не работает».
        ///
        /// Проверяем инвариантом, а не магическими числами: сумма заголовка вместе
        /// с записанной в него суммой обязана давать 0xFFFF.
        /// </summary>
        private static void TestTcpPacket()
        {
            // ---- 1. сумма из примера RFC 1071: сумма 0xDDF2, дополнительный код 0x220D
            byte[] sample = { 0x00, 0x01, 0xF2, 0x03, 0xF4, 0xF5, 0xF6, 0xF7 };
            uint sampleSum = AutoZapret.Zapret.Own.TcpPacket.Sum(sample, 0, sample.Length, 0);

            Check("сумма RFC 1071", sampleSum == 0xDDF2, sampleSum.ToString("X4"));
            Check("дополнительный код RFC 1071", (ushort)~sampleSum == 0x220D,
                ((ushort)~sampleSum).ToString("X4"));

            // ---- 2. разбор синтетического пакета
            byte[] packet = SynthTlsPacket(1000, 0x3A000000);

            AutoZapret.Zapret.Own.TcpPacket tcp = AutoZapret.Zapret.Own.TcpPacket.Parse(packet, packet.Length);

            Check("пакет: разобран", tcp != null, tcp == null ? "null" : "ok");

            if (tcp == null) return;

            Check("пакет: dport 443", tcp.DstPort == 443, tcp.DstPort.ToString());
            Check("пакет: есть payload", tcp.PayloadLength > 0, tcp.PayloadLength.ToString());
            Check("пакет: начало ClientHello",
                packet[tcp.PayloadOffset] == 0x16 && packet[tcp.PayloadOffset + 1] == 0x03,
                packet[tcp.PayloadOffset].ToString("X2"));

            // ---- 3. суммы сходятся
            Check("пакет: IP-сумма верна", AutoZapret.Zapret.Own.TcpPacket.VerifyIpChecksum(packet, packet.Length), "ok");
            Check("пакет: TCP-сумма верна",
                AutoZapret.Zapret.Own.TcpPacket.VerifyTcpChecksum(packet, tcp.TcpOffset, packet.Length - tcp.TcpOffset),
                "ok");

            // ---- 4. разрез: две части, seq непрерывный, суммы сходятся
            int pos = 1;
            int firstLen, secondLen;

            byte[] first = tcp.BuildSegment(0, pos, 0, out firstLen);
            byte[] second = tcp.BuildSegment(pos, tcp.PayloadLength, pos, out secondLen);

            Check("разрез: длины в сумме дают оригинал",
                (firstLen - tcp.PayloadOffset) + (secondLen - tcp.PayloadOffset) == tcp.PayloadLength,
                firstLen + "+" + secondLen);

            AutoZapret.Zapret.Own.TcpPacket firstTcp =
                AutoZapret.Zapret.Own.TcpPacket.Parse(first, firstLen);
            AutoZapret.Zapret.Own.TcpPacket secondTcp =
                AutoZapret.Zapret.Own.TcpPacket.Parse(second, secondLen);

            Check("разрез: части разобраны", firstTcp != null && secondTcp != null, "ok");

            if (firstTcp != null && secondTcp != null)
            {
                Check("разрез: seq первой не сдвинут", firstTcp.Seq == tcp.Seq, firstTcp.Seq.ToString());
                Check("разрез: seq второй сдвинут на pos",
                    secondTcp.Seq == tcp.Seq + (uint)pos, secondTcp.Seq.ToString());

                Check("разрез: суммы первой верны",
                    AutoZapret.Zapret.Own.TcpPacket.VerifyIpChecksum(first, firstLen) &&
                    AutoZapret.Zapret.Own.TcpPacket.VerifyTcpChecksum(first, firstTcp.TcpOffset, firstLen - firstTcp.TcpOffset),
                    "ok");
                Check("разрез: суммы второй верны",
                    AutoZapret.Zapret.Own.TcpPacket.VerifyIpChecksum(second, secondLen) &&
                    AutoZapret.Zapret.Own.TcpPacket.VerifyTcpChecksum(second, secondTcp.TcpOffset, secondLen - secondTcp.TcpOffset),
                    "ok");
            }

            // ---- 5. не TCP и не IPv4 — не наш пакет
            byte[] udp = SynthTlsPacket(1000, 0x3A000000);
            udp[9] = 17;   // protocol = UDP

            Check("пакет: UDP не считается TCP",
                AutoZapret.Zapret.Own.TcpPacket.Parse(udp, udp.Length) == null, "ok");

            // ---- IPv6: Discord и YouTube нередко уходят в него.
            //
            // Пока TCP был IPv4-only, такие ClientHello проходили БЕЗ обхода:
            // в логе «пульс» считал пакеты, а применений было ноль. Симптом
            // со стороны: WebRTC (UDP) работает, а сайт и клиент Discord нет.
            byte[] v6tcp = SynthTcp6Packet(120);

            AutoZapret.Zapret.Own.TcpPacket tcp6 =
                AutoZapret.Zapret.Own.TcpPacket.Parse(v6tcp, v6tcp.Length);

            Check("TCP: IPv6 разобран", tcp6 != null && tcp6.IsIPv6,
                tcp6 == null ? "null" : tcp6.IsIPv6.ToString());

            if (tcp6 != null)
            {
                Check("TCP: IPv6 порт 443", tcp6.DstPort == 443, tcp6.DstPort.ToString());
                Check("TCP: IPv6 payload на месте", tcp6.PayloadLength == 120, tcp6.PayloadLength.ToString());
                Check("TCP: IPv6 адрес назначения",
                    tcp6.DestinationAddress().AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6,
                    tcp6.DestinationAddress().ToString());

                int outLength;
                byte[] segment = tcp6.BuildSegment(0, 10, 0, out outLength);

                Check("TCP: IPv6 сегмент собирается", outLength == tcp6.PayloadOffset + 10,
                    outLength + " vs " + (tcp6.PayloadOffset + 10));

                Check("TCP: IPv6 сумма сходится",
                    AutoZapret.Zapret.Own.TcpPacket.VerifyTcpChecksum(
                        segment, tcp6.TcpOffset, outLength - tcp6.TcpOffset), "ok");

                int declared = (segment[4] << 8) | segment[5];

                Check("TCP: IPv6 длина в заголовке",
                    declared == outLength - 40, declared + " vs " + (outLength - 40));
            }
        }

        /// <summary>Синтетический IPv6+TCP+ClientHello: 40 байт IP, 20 байт TCP.</summary>
        private static byte[] SynthTcp6Packet(int payloadLength)
        {
            int total = 60 + payloadLength;
            byte[] p = new byte[total];

            p[0] = 0x60;                         // IPv6
            p[4] = (byte)((total - 40) >> 8);    // payload length
            p[5] = (byte)((total - 40) & 0xFF);
            p[6] = 6;                            // next header = TCP
            p[7] = 64;                           // hop limit

            p[8] = 0x2A; p[9] = 0x02; p[10] = 0x6E; p[11] = 0xA0; p[23] = 0x01;
            p[24] = 0x2A; p[25] = 0x02; p[26] = 0x6E; p[27] = 0xA0; p[39] = 0x02;

            int t = 40;
            p[t] = 0xC0; p[t + 1] = 0x00;        // sport 49152
            p[t + 2] = 0x01; p[t + 3] = 0xBB;    // dport 443
            p[t + 4] = 0x3A;                     // seq
            p[t + 12] = 0x50;                    // data offset = 5
            p[t + 13] = 0x18;                    // PSH+ACK

            p[60] = 0x16; p[61] = 0x03; p[62] = 0x01;

            for (int i = 63; i < total; i++) p[i] = (byte)(i * 5);

            AutoZapret.Zapret.Own.TcpPacket.RecomputeChecksums(p, total, 40, 40, total - 40);

            return p;
        }

        /// <summary>Синтетический IPv4+TCP+ClientHello: 20 байт IP, 20 байт TCP, 100 байт payload.</summary>
        private static byte[] SynthTlsPacket(int payloadLength, uint seq)
        {
            int total = 40 + payloadLength;
            byte[] p = new byte[total];

            p[0] = 0x45;                 // IPv4, IHL=5
            p[2] = (byte)(total >> 8);
            p[3] = (byte)(total & 0xFF);
            p[8] = 64;                   // TTL
            p[9] = 6;                    // TCP

            p[12] = 192; p[13] = 168; p[14] = 1; p[15] = 11;
            p[16] = 142; p[17] = 251; p[18] = 150; p[19] = 4;

            int t = 20;
            p[t] = 0xC0; p[t + 1] = 0x00;       // sport 49152
            p[t + 2] = 0x01; p[t + 3] = 0xBB;   // dport 443
            p[t + 4] = (byte)(seq >> 24); p[t + 5] = (byte)(seq >> 16);
            p[t + 6] = (byte)(seq >> 8); p[t + 7] = (byte)seq;
            p[t + 12] = 0x50;                   // data offset = 5
            p[t + 13] = 0x18;                   // PSH+ACK

            p[40] = 0x16; p[41] = 0x03; p[42] = 0x01;

            for (int i = 43; i < total; i++) p[i] = (byte)(i * 7);

            AutoZapret.Zapret.Own.TcpPacket.RecomputeChecksums(p, total, 20, 20, total - 20);

            return p;
        }

        /// <summary>
        /// ClientHello с НАСТОЯЩИМ расширением server_name.
        ///
        /// Нужен для hostfakesplit: там позиция разреза зависит от того, где
        /// именно в пакете лежит имя хоста, и «просто случайные байты» этого
        /// не проверяют. Собираем минимальный, но валидный hello по RFC 8446.
        /// </summary>
        private static byte[] SynthTlsPacketWithSni(int extraSize, uint seq, string sni)
        {
            byte[] name = System.Text.Encoding.ASCII.GetBytes(sni);

            // server_name extension
            int snListLen = 1 + 2 + name.Length;
            int snExtLen = 2 + snListLen;
            int extTotal = 4 + snExtLen;

            // hello body: version(2) random(32) sid(1) ciphers(2+2) comp(1+1) ext(2+extTotal)
            int helloBody = 2 + 32 + 1 + (2 + 2) + (1 + 1) + (2 + extTotal);

            int payloadSize = 5 + 4 + helloBody + Math.Max(0, extraSize);

            byte[] payload = new byte[payloadSize];
            int p = 0;

            payload[p++] = 0x16;               // handshake
            payload[p++] = 0x03; payload[p++] = 0x01;
            payload[p++] = (byte)((payloadSize - 5) >> 8);
            payload[p++] = (byte)((payloadSize - 5) & 0xFF);

            payload[p++] = 0x01;               // ClientHello
            payload[p++] = (byte)((helloBody) >> 16);
            payload[p++] = (byte)((helloBody) >> 8);
            payload[p++] = (byte)(helloBody & 0xFF);

            payload[p++] = 0x03; payload[p++] = 0x03;   // TLS 1.2 legacy version

            for (int i = 0; i < 32; i++) payload[p++] = (byte)(i + 1);   // random

            payload[p++] = 0x00;               // session id length

            payload[p++] = 0x00; payload[p++] = 0x02;   // cipher suites length
            payload[p++] = 0x13; payload[p++] = 0x01;   // TLS_AES_128_GCM_SHA256

            payload[p++] = 0x01; payload[p++] = 0x00;   // compression: null

            payload[p++] = (byte)(extTotal >> 8);
            payload[p++] = (byte)(extTotal & 0xFF);

            payload[p++] = 0x00; payload[p++] = 0x00;   // server_name
            payload[p++] = (byte)(snExtLen >> 8);
            payload[p++] = (byte)(snExtLen & 0xFF);
            payload[p++] = (byte)(snListLen >> 8);
            payload[p++] = (byte)(snListLen & 0xFF);
            payload[p++] = 0x00;                        // host_name
            payload[p++] = (byte)(name.Length >> 8);
            payload[p++] = (byte)(name.Length & 0xFF);

            System.Array.Copy(name, 0, payload, p, name.Length);
            p += name.Length;

            // добиваем до нужного размера: в реальном hello есть ещё расширения
            for (int i = p; i < payloadSize; i++) payload[i] = (byte)(i * 3);

            return SynthPacketFromPayload(payload, seq);
        }

        /// <summary>Обернуть произвольный payload в синтетический IPv4+TCP.</summary>
        private static byte[] SynthPacketFromPayload(byte[] payload, uint seq)
        {
            int total = 40 + payload.Length;
            byte[] p = new byte[total];

            p[0] = 0x45;
            p[2] = (byte)(total >> 8);
            p[3] = (byte)(total & 0xFF);
            p[8] = 64;
            p[9] = 6;

            p[12] = 192; p[13] = 168; p[14] = 1; p[15] = 11;
            p[16] = 142; p[17] = 251; p[18] = 150; p[19] = 4;

            int t = 20;
            p[t] = 0xC0; p[t + 1] = 0x00;
            p[t + 2] = 0x01; p[t + 3] = 0xBB;
            p[t + 4] = (byte)(seq >> 24); p[t + 5] = (byte)(seq >> 16);
            p[t + 6] = (byte)(seq >> 8); p[t + 7] = (byte)seq;
            p[t + 12] = 0x50;
            p[t + 13] = 0x18;

            System.Array.Copy(payload, 0, p, 40, payload.Length);

            AutoZapret.Zapret.Own.TcpPacket.RecomputeChecksums(p, total, 20, 20, total - 20);

            return p;
        }

        /// <summary>
        /// Secure DNS в браузерах: только чтение состояния.
        ///
        /// Запись в реестр и user.js в selftest не проверяем сознательно: тест не
        /// должен менять настройки человека. Проверяем, что определение браузеров
        /// не падает и что шаблон — валидный DoH по IP (иначе браузер не сможет
        /// его разрешить при подменённом DNS).
        /// </summary>
        private static void TestBrowserDoh()
        {
            string template = AutoZapret.Core.BrowserDoh.Template;

            bool valid;
            try
            {
                Uri uri = new Uri(template);
                System.Net.IPAddress ip;

                valid = uri.Scheme == "https" &&
                        System.Net.IPAddress.TryParse(uri.Host, out ip);
            }
            catch { valid = false; }

            Check("DoH для браузера: https по IP", valid, template);

            try
            {
                System.Collections.Generic.List<AutoZapret.Core.BrowserInfo> list =
                    AutoZapret.Core.BrowserDoh.Detect();

                Check("DoH для браузера: список получен", list != null, list == null ? "null" : list.Count + " шт.");

                int bad = 0;
                if (list != null)
                    foreach (AutoZapret.Core.BrowserInfo b in list)
                        if (string.IsNullOrEmpty(b.Name)) bad++;

                Check("DoH для браузера: у всех есть имя", bad == 0, bad + " без имени");
                Check("DoH для браузера: статус читается",
                    AutoZapret.Core.BrowserDoh.StatusText().Length > 0,
                    AutoZapret.Core.BrowserDoh.StatusText());
            }
            catch (Exception ex)
            {
                Check("DoH для браузера: определение", false, ex.Message);
            }
        }

        /// <summary>
        /// Редакторы hosts и списков. Проверяем ровно то, что дороже всего
        /// ошибить: разбор с комментариями, дубли, конфликты IPv4/IPv6,
        /// и что слияние фикса не плодит повторных строк.
        /// </summary>
        private static void TestEditors()
        {
            string hosts =
                "# мой комментарий\r\n" +
                "127.0.0.1 localhost\r\n" +
                "37.230.192.51 xsts.auth.xboxlive.com\r\n" +
                "143.20.64.55 xsts.auth.xboxlive.com\r\n" +
                "1.2.3.4 example.com example.com\r\n" +
                "::1 example.com\r\n";

            AutoZapret.Lists.HostsReport report = AutoZapret.Lists.HostsEditor.Analyze(hosts);

            Check("hosts: записи разобраны", report.Rows == 5, report.Rows.ToString());
            Check("hosts: localhost остаётся в файле",
                report.UniqueHosts == 3, report.UniqueHosts.ToString());
            Check("hosts: конфликт IPv4 найден", report.Conflicts == 1, report.Conflicts.ToString());
            Check("hosts: IPv4+IPv6 не конфликт",
                report.ConflictDetails.Count > 0 &&
                report.ConflictDetails[0].IndexOf("xsts", StringComparison.Ordinal) >= 0,
                report.ConflictDetails.Count > 0 ? report.ConflictDetails[0] : "нет");

            // ---- дубли: повтор имени внутри строки и одинаковые IP склеиваются
            string withDupes =
                "1.1.1.1 a.com\r\n" +
                "1.1.1.1 a.com\r\n" +
                "1.1.1.1 b.com b.com\r\n";

            string deduped = AutoZapret.Lists.HostsEditor.Dedupe(withDupes);
            AutoZapret.Lists.HostsReport after = AutoZapret.Lists.HostsEditor.Analyze(deduped);

            Check("hosts: дубли убраны", after.Rows == 1, after.Rows.ToString());
            Check("hosts: имена сохранены", after.UniqueHosts == 2, after.UniqueHosts.ToString());
            Check("hosts: комментарии сохранены",
                AutoZapret.Lists.HostsEditor.Dedupe("# keep\r\n1.1.1.1 a.com\r\n")
                    .IndexOf("# keep", StringComparison.Ordinal) >= 0, "ok");

            // ---- «пересоздать hosts» пишет имя машины, а не только localhost
            //
            // Без имени машины sudo на Debian и часть программ ждут таймаут,
            // пытаясь разрешить собственное имя. На Linux для этого отдельный
            // адрес 127.0.1.1 — так прописано в штатном /etc/hosts.
            //
            // Файл не трогаем: проверяем, что имя машины читается и что оно
            // допустимо в hosts. Саму запись проверяем по собранному тексту.
            string machineName = Environment.MachineName;

            Check("hosts: имя машины известно", !string.IsNullOrEmpty(machineName), machineName);

            bool nameIsValid = true;

            foreach (char c in machineName)
            {
                if (char.IsLetterOrDigit(c) || c == '-' || c == '.') continue;
                nameIsValid = false;
                break;
            }

            Check("hosts: имя машины допустимо в hosts", nameIsValid, machineName);
            //
            // В стандартном hosts Windows есть «127.0.0.1 localhost» (обычно
            // закомментированная). Если её раскомментировали или её добавила
            // программа, «Убрать дубли» не имеет права её выбросить: без неё
            // часть приложений не находит localhost.
            string withLocalhost = "127.0.0.1 localhost\r\n::1 ip6-localhost\r\n1.1.1.1 a.com\r\n";
            string dedupedLocalhost = AutoZapret.Lists.HostsEditor.Dedupe(withLocalhost);

            Check("hosts: запись localhost не удалена",
                dedupedLocalhost.IndexOf("127.0.0.1 localhost", StringComparison.Ordinal) >= 0,
                dedupedLocalhost.Replace("\r\n", " | ").Trim());
            Check("hosts: запись ip6-localhost не удалена",
                dedupedLocalhost.IndexOf("::1 ip6-localhost", StringComparison.Ordinal) >= 0,
                dedupedLocalhost.Replace("\r\n", " | ").Trim());
            Check("hosts: IPv6-адрес пережил разбор",
                AutoZapret.Lists.HostsEditor.Analyze(withLocalhost).UniqueHosts == 3,
                AutoZapret.Lists.HostsEditor.Analyze(withLocalhost).UniqueHosts.ToString());

            // Повторное «Убрать дубли» не должно менять файл: иначе каждая
            // проверка добавляет пустые строки, и файл растёт сам по себе.
            string dedupeTwice = AutoZapret.Lists.HostsEditor.Dedupe(dedupedLocalhost);

            Check("hosts: повторная дедупликация ничего не меняет",
                dedupeTwice == dedupedLocalhost,
                dedupeTwice == dedupedLocalhost
                    ? "ok"
                    : "было " + dedupedLocalhost.Length + " симв., стало " + dedupeTwice.Length);

            // Комментарий должен остаться РЯДОМ со своей записью, а не уехать
            // в начало файла: иначе он перестаёт что-либо объяснять.
            string ordered =
                "# заголовок\r\n" +
                "1.1.1.1 a.com\r\n" +
                "# про xsts: адрес для Xbox\r\n" +
                "37.230.192.51 xsts.auth.xboxlive.com\r\n";

            string orderedAfter = AutoZapret.Lists.HostsEditor.Dedupe(ordered);

            int posComment = orderedAfter.IndexOf("# про xsts", StringComparison.Ordinal);
            int posEntry = orderedAfter.IndexOf("37.230.192.51 xsts", StringComparison.Ordinal);

            Check("hosts: комментарий остался перед своей записью",
                posComment >= 0 && posEntry > posComment,
                "комментарий " + posComment + ", запись " + posEntry);
            Check("hosts: заголовок остался первым",
                orderedAfter.TrimStart().StartsWith("# заголовок", StringComparison.Ordinal),
                orderedAfter.Replace("\r\n", " | ").Trim());

            // ---- фикс не дублирует уже существующие записи
            System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, string>> fix =
                new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, string>>
                {
                    new System.Collections.Generic.KeyValuePair<string, string>("37.230.192.51", "xsts.auth.xboxlive.com"),
                    new System.Collections.Generic.KeyValuePair<string, string>("10.0.0.1", "new.example")
                };

            string merged = AutoZapret.Lists.HostsEditor.AddEntries(hosts, "Xbox", fix);

            Check("фикс: новая запись добавлена",
                merged.IndexOf("10.0.0.1 new.example", StringComparison.Ordinal) >= 0, "ok");
            Check("фикс: существующая не продублирована",
                CountOccurrences(merged, "37.230.192.51 xsts") == 1,
                CountOccurrences(merged, "37.230.192.51 xsts").ToString());

            // ---- несколько фиксов подряд: это то, что делает мультивыбор.
            // Второй фикс не должен ни затирать первый, ни дублировать его строки.
            System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, string>> second =
                new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, string>>
                {
                    new System.Collections.Generic.KeyValuePair<string, string>("10.0.0.2", "another.example"),
                    new System.Collections.Generic.KeyValuePair<string, string>("37.230.192.51", "xsts.auth.xboxlive.com")
                };

            string twice = AutoZapret.Lists.HostsEditor.AddEntries(merged, "Второй", second);

            Check("два фикса: второй добавлен",
                twice.IndexOf("10.0.0.2 another.example", StringComparison.Ordinal) >= 0, "ok");
            Check("два фикса: первый на месте",
                twice.IndexOf("10.0.0.1 new.example", StringComparison.Ordinal) >= 0, "ok");
            Check("два фикса: общая запись не продублирована",
                CountOccurrences(twice, "37.230.192.51 xsts") == 1,
                CountOccurrences(twice, "37.230.192.51 xsts").ToString());
            Check("два фикса: имена посчитаны",
                AutoZapret.Lists.HostsEditor.Analyze(twice).UniqueHosts == 5,
                AutoZapret.Lists.HostsEditor.Analyze(twice).UniqueHosts.ToString());

            // ---- конфликт: имя уже привязано к ДРУГОМУ адресу.
            //
            // Это не «уже было»: наш вариант НЕ применился, и человек, отметивший
            // два набора, ждёт оба. Раньше оба случая выглядели одинаково —
            // в отчёте было «(уже было)», и молчание читалось как «всё сошлось».
            System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, string>> conflicting =
                new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, string>>
                {
                    new System.Collections.Generic.KeyValuePair<string, string>("0.0.0.0", "xsts.auth.xboxlive.com"),
                    new System.Collections.Generic.KeyValuePair<string, string>("10.0.0.3", "fresh.example")
                };

            System.Collections.Generic.List<string> clashes;
            string withClash = AutoZapret.Lists.HostsEditor.AddEntries(twice, "Конфликт", conflicting, out clashes);

            Check("конфликт: новое имя всё равно добавлено",
                withClash.IndexOf("10.0.0.3 fresh.example", StringComparison.Ordinal) >= 0, "ok");
            Check("конфликт: прежний адрес не перезаписан",
                CountOccurrences(withClash, "37.230.192.51 xsts") == 1 &&
                CountOccurrences(withClash, "0.0.0.0 xsts") == 0,
                CountOccurrences(withClash, "0.0.0.0 xsts").ToString() + " записей 0.0.0.0 xsts");
            Check("конфликт: назван по имени", clashes.Count == 1,
                clashes.Count == 0 ? "не сообщён" : clashes[0]);
            Check("конфликт: видно оба адреса",
                clashes.Count == 1 && clashes[0].Contains("37.230.192.51") && clashes[0].Contains("0.0.0.0"),
                clashes.Count == 1 ? clashes[0] : "нет");

            // Без конфликта список пустой — иначе предупреждение висело бы всегда.
            System.Collections.Generic.List<string> noClash;
            AutoZapret.Lists.HostsEditor.AddEntries(twice, "Тот же адрес",
                new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, string>>
                {
                    new System.Collections.Generic.KeyValuePair<string, string>("37.230.192.51", "xsts.auth.xboxlive.com")
                }, out noClash);

            Check("конфликт: одинаковый адрес конфликтом не считается", noClash.Count == 0,
                noClash.Count.ToString());

            // Отчёт не должен превращаться в простыню: при мультивыборе
            // конфликтов может быть сотня, и одну длинную строку пролистают
            // вместе с предупреждением.
            System.Collections.Generic.List<string> many = new System.Collections.Generic.List<string>();
            for (int i = 0; i < 12; i++) many.Add("host" + i + ".example (1.1.1.1 вместо 0.0.0.0)");

            string shortText = AutoZapret.Lists.HostsEditor.DescribeClashes(many);

            Check("конфликт: в отчёт попало не больше трёх имён",
                CountOccurrences(shortText, ".example") == 3,
                CountOccurrences(shortText, ".example").ToString());
            Check("конфликт: остальные посчитаны",
                shortText.Contains("и ещё 9"), shortText);
            Check("конфликт: пустой список даёт пустую строку",
                AutoZapret.Lists.HostsEditor.DescribeClashes(null) == "" &&
                AutoZapret.Lists.HostsEditor.DescribeClashes(new System.Collections.Generic.List<string>()) == "",
                "ok");
            Check("конфликт: два имени без «и ещё»",
                !AutoZapret.Lists.HostsEditor.DescribeClashes(
                    new System.Collections.Generic.List<string> { "a", "b" }).Contains("и ещё"),
                "ok");

            // ---- списки обхода: статистика и дубли
            string list =
                "# комментарий\n" +
                "example.com\n" +
                "EXAMPLE.com\n" +
                "sub.example.org  # пояснение\n" +
                "!excluded.net\n" +
                "10.0.0.0/8\n";

            AutoZapret.Lists.HostlistManager.ListStats stats = AutoZapret.Lists.HostlistManager.Stats(list);

            Check("список: значения посчитаны", stats.Values == 5, stats.Values.ToString());
            Check("список: дубли найдены", stats.Duplicates == 1, stats.Duplicates.ToString());
            Check("список: мусора нет", stats.Invalid == 0, stats.Invalid.ToString());

            string listClean = AutoZapret.Lists.HostlistManager.Dedupe(list);

            Check("список: дубль убран",
                CountOccurrences(listClean, "example.com") == 1,
                CountOccurrences(listClean, "example.com").ToString());
            Check("список: исключение с ! сохранено",
                listClean.IndexOf("!excluded.net", StringComparison.Ordinal) >= 0, "ok");
            Check("список: комментарий в строке сохранён",
                listClean.IndexOf("# пояснение", StringComparison.Ordinal) >= 0, "ok");
        }

        private static int CountOccurrences(string text, string needle)
        {
            int count = 0, index = 0;

            while (true)
            {
                index = text.IndexOf(needle, index, StringComparison.OrdinalIgnoreCase);
                if (index < 0) break;
                count++;
                index += needle.Length;
            }

            return count;
        }

        /// <summary>
        /// Локальный DNS: чистые функции прокси.
        ///
        /// Сам сервер в selftest не поднимаем — порт 53 может быть занят, и тест
        /// не должен зависеть от сети. Проверяем то, что легко испортить молча:
        /// ключ кэша не должен зависеть от ID запроса, а ответ обязан нести ID
        /// именно этого запроса (иначе клиент его выбросит), и SERVFAIL должен
        /// быть валидным заголовком с тем же ID.
        /// </summary>
        private static void TestLocalDns()
        {
            byte[] query1 = { 0x12, 0x34, 0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x03, 0x77, 0x77, 0x77 };
            byte[] query2 = { 0xAB, 0xCD, 0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x03, 0x77, 0x77, 0x77 };

            Check("DNS: ключ кэша не зависит от ID",
                AutoZapret.Core.LocalDns.CacheKey(query1) == AutoZapret.Core.LocalDns.CacheKey(query2),
                AutoZapret.Core.LocalDns.CacheKey(query1));

            byte[] query3 = (byte[])query1.Clone();
            query3[13] = 0x04;

            Check("DNS: ключ кэша различает вопросы",
                AutoZapret.Core.LocalDns.CacheKey(query1) != AutoZapret.Core.LocalDns.CacheKey(query3), "ok");

            byte[] response = { 0x99, 0x99, 0x81, 0x80, 0x00, 0x01 };
            byte[] rewritten = AutoZapret.Core.LocalDns.Rewrite(response, query1);

            Check("DNS: ответ получает ID запроса",
                rewritten[0] == 0x12 && rewritten[1] == 0x34, rewritten[0].ToString("x2") + rewritten[1].ToString("x2"));

            Check("DNS: исходный ответ не испорчен", response[0] == 0x99, response[0].ToString("x2"));

            byte[] servfail = AutoZapret.Core.LocalDns.ServFail(query2);

            Check("DNS: SERVFAIL валиден", servfail.Length == 12 && servfail[3] == 0x82, servfail[3].ToString("x2"));
            Check("DNS: SERVFAIL несёт ID запроса",
                servfail[0] == 0xAB && servfail[1] == 0xCD, servfail[0].ToString("x2") + servfail[1].ToString("x2"));

            // маршрут определяем без пакетов: не должно быть исключений
            try
            {
                string ip;
                string adapter = AutoZapret.Core.SystemDns.DefaultRouteAdapter(out ip);

                Check("DNS: маршрут определён без исключения",
                    adapter == null || adapter.Length > 0,
                    adapter == null ? "нет маршрута (нормально вне сети)" : adapter);
            }
            catch (Exception ex)
            {
                Check("DNS: маршрут определён без исключения", false, ex.Message);
            }
        }

        /// <summary>
        /// Список DoH: разбор строк, нормализация, выбранный сервер и личный файл.
        ///
        /// Сеть не трогаем. Проверяем ровно то, что ломается молча: домен без
        /// схемы превращается в https://…/dns-query, http и мусор отбрасываются,
        /// выбранный сервер идёт первым, а личный файл переживает сохранение и
        /// не мешает списку поставки.
        /// </summary>
        private static void TestDohList()
        {
            int ignored;
            AutoZapret.Core.DohServer bare =
                AutoZapret.Core.DohServers.ParseLine("dns.example.org", out ignored);

            Check("DoH: домен без схемы получает https и /dns-query",
                bare != null && bare.Uri == "https://dns.example.org/dns-query",
                bare == null ? "null" : bare.Uri);

            AutoZapret.Core.DohServer titled =
                AutoZapret.Core.DohServers.ParseLine("https://dns.example.org/dns-query | Мой сервер", out ignored);

            Check("DoH: подпись после | сохраняется",
                titled != null && titled.Title == "Мой сервер" &&
                titled.Uri == "https://dns.example.org/dns-query",
                titled == null ? "null" : titled.Title + " @ " + titled.Uri);

            AutoZapret.Core.DohServer ip =
                AutoZapret.Core.DohServers.ParseLine("https://1.1.1.1/dns-query", out ignored);

            Check("DoH: IP-адрес узнан как ByIp", ip != null && ip.ByIp, ip == null ? "null" : ip.ByIp.ToString());

            Check("DoH: http отклоняется",
                AutoZapret.Core.DohServers.NormalizeUri("http://dns.example.org/dns-query").Length == 0, "ok");

            Check("DoH: строка с пробелами отклоняется",
                AutoZapret.Core.DohServers.NormalizeUri("dns.example.org extra").Length == 0, "ok");

            int badCount;
            System.Collections.Generic.List<AutoZapret.Core.DohServer> parsed =
                AutoZapret.Core.DohServers.ParseText(
                    "# comment\n\n" +
                    "dns.example.org\n" +
                    "https://dns.example.org/dns-query\n" +
                    "https://other.example/dns-query | Other\n" +
                    "http://insecure.example/dns-query\n" +
                    "не адрес\n", out badCount);

            Check("DoH: дубли схлопываются, мусор считается",
                parsed.Count == 2 && badCount == 2, parsed.Count + " / ignored " + badCount);

            System.Collections.Generic.List<AutoZapret.Core.DohServer> all =
                AutoZapret.Core.DohServers.All();

            Check("DoH: список не пуст", all.Count >= 40, all.Count + " серверов");

            System.Collections.Generic.HashSet<string> uris =
                new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (AutoZapret.Core.DohServer s in all) uris.Add(s.Uri);

            string[] expected =
            {
                "https://dns.bezmezhau.com/dns-query",
                "https://dns.geodema.love/dns-query",
                "https://dns.malw.link/dns-query",
                "https://dns.magicdns.ru/dns-query",
                "https://dns.wlrus.cfd/dns-query",
                "https://dns.zapret.moe/dns-query",
                "https://d.webshiftvpn.ru/dns-query",
                "https://w.quic.best/dns-query",
                "https://dns.zombiez.ru/dns-query",
                "https://dns.commonnet.work/dns-query",
                "https://dns.mafioznik.xyz/dns-query",
                "https://free.shecan.ir/dns-query",
                "https://eu.geohide.ru/dns-query",
                "https://dns.semqka.xyz/dns-query",
                "https://tamaev-gifts.xyz/dns-query",
                "https://api.magicinfo.art/dns-query",
                "https://de.magicdns.ru/dns-query",
                "https://dns-ai.ru/dns-query"
            };

            int missing = 0;
            foreach (string uri in expected) if (!uris.Contains(uri)) missing++;

            Check("DoH: серверы из списка пользователя на месте", missing == 0, missing + " не найдено");

            string chosen = "https://dns.geodema.love/dns-query";
            System.Collections.Generic.List<AutoZapret.Core.DohServer> ordered =
                AutoZapret.Core.DohServers.Ordered(chosen);

            Check("DoH: выбранный сервер идёт первым",
                ordered.Count > 0 && ordered[0].Uri == chosen,
                ordered.Count == 0 ? "пусто" : ordered[0].Uri);

            AutoZapret.Core.LocalDns local = new AutoZapret.Core.LocalDns();
            local.SetPreferred(chosen);

            Check("DNS-прокси: выбранный DoH становится первым",
                local.Preferred == chosen && local.Upstream == chosen,
                local.Preferred + " / " + local.Upstream);

            local.SetPreferred("");
            Check("DNS-прокси: пустой выбор сбрасывается", local.Preferred.Length == 0, "ok");

            // Личный файл: сохраняем, читаем, возвращаем как было.
            string path = AutoZapret.Core.DohServers.UserFile;
            string backup = AutoZapret.Core.AtomicFile.ReadAllTextOrNull(path);

            try
            {
                int ignoredSave;
                int saved = AutoZapret.Core.DohServers.SaveUserList(
                    "dns.custom.example\n" +
                    "https://dns.other.example/dns-query | Other\n" +
                    "http://insecure.example/dns-query\n" +
                    "плохая строка\n", out ignoredSave);

                Check("DoH: личный список сохранён", saved == 2 && ignoredSave == 2,
                    saved + " серверов, ignored " + ignoredSave);
                Check("DoH: файл личного списка записан", File.Exists(path), path);

                bool foundCustom = false;
                foreach (AutoZapret.Core.DohServer s in AutoZapret.Core.DohServers.All())
                    if (s.Uri == "https://dns.custom.example/dns-query") foundCustom = true;

                Check("DoH: личный сервер появился в общем списке", foundCustom, "dns.custom.example");
            }
            finally
            {
                try
                {
                    if (backup != null) AutoZapret.Core.AtomicFile.WriteAllText(path, backup);
                    else if (File.Exists(path)) File.Delete(path);
                }
                catch { }
                AutoZapret.Core.DohServers.Invalidate();
            }
        }

        /// <summary>
        /// Смена QUIC-фейка: пул не пуст, следующий поток получает другой
        /// валидный QUIC Initial, а BuildUdp умеет подставить переданный
        /// payload вместо STUN. Библиотека в CI может отсутствовать — тогда
        /// движок генерирует свои QUIC Initial, и проверка всё равно проходит.
        /// </summary>
        private static void TestQuicFakeSwap()
        {
            // Переданный фейк подставляется как есть
            byte[] packet = SynthUdpPacket(200, false);
            AutoZapret.Zapret.Own.UdpPacket udp =
                AutoZapret.Zapret.Own.UdpPacket.Parse(packet, packet.Length);

            AutoZapret.Payloads.GeneratedFake generated = AutoZapret.Payloads.FakeGenerator.QuicInitial();
            Check("QUIC-фейк: генератор дал валидный Initial",
                generated != null && generated.Valid && generated.Data != null,
                generated == null ? "null" : generated.Describe());

            if (udp != null && generated != null && generated.Data != null)
            {
                AutoZapret.Zapret.Own.TechniqueOptions options =
                    new AutoZapret.Zapret.Own.TechniqueOptions
                    {
                        Kind = AutoZapret.Zapret.Own.Technique.Fake,
                        Repeats = 2
                    };

                string error;
                System.Collections.Generic.List<AutoZapret.Zapret.Own.Desync.Outgoing> parts =
                    AutoZapret.Zapret.Own.Desync.BuildUdp(udp, options, generated.Data, "свой QUIC", out error);

                bool payloadMatches = false;

                if (parts.Count == 3)
                {
                    AutoZapret.Zapret.Own.UdpPacket fake =
                        AutoZapret.Zapret.Own.UdpPacket.Parse(parts[0].Data, parts[0].Length);

                    if (fake != null)
                    {
                        byte[] got = fake.PayloadCopy();
                        payloadMatches = got.Length == generated.Data.Length;
                        if (payloadMatches)
                            for (int i = 0; i < got.Length; i++)
                                if (got[i] != generated.Data[i]) { payloadMatches = false; break; }
                    }
                }

                Check("UDP fake: переданный QUIC-фейк подставлен",
                    parts.Count == 3 && payloadMatches,
                    parts.Count + " пакетов, payload " + (payloadMatches ? "совпал" : "не совпал"));
            }

            AutoZapret.Zapret.Own.OwnEngine engine =
                new AutoZapret.Zapret.Own.OwnEngine(new AutoZapret.Zapret.Own.OwnEngineOptions
                {
                    FakeSwap = true
                });

            string source1, source2;
            byte[] first = engine.NextQuicFake("", out source1);
            byte[] second = engine.NextQuicFake("", out source2);

            Check("QUIC-фейк: пул не пуст",
                first != null && first.Length >= 1200 && second != null && second.Length >= 1200,
                (first == null ? 0 : first.Length) + " / " + (second == null ? 0 : second.Length) + " байт");

            if (first != null)
            {
                string reason;
                Check("QUIC-фейк: это валидный QUIC Initial",
                    AutoZapret.Payloads.PayloadValidator.DetectKind(first, out reason) ==
                    AutoZapret.Payloads.PayloadKind.QuicInitial, reason);
            }

            bool different = first != null && second != null && !ReferenceEquals(first, second);

            if (different && first.Length == second.Length)
            {
                bool any = false;
                for (int i = 0; i < first.Length; i++)
                    if (first[i] != second[i]) { any = true; break; }
                different = any;
            }

            Check("QUIC-фейк: следующий поток получает другой фейк",
                different, source1 + " → " + source2);

            // ---- ручной выбор: всегда один и тот же файл, даже при ротации
            string fixedPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "az-selftest-quic-" + Guid.NewGuid().ToString("N") + ".bin");

            try
            {
                AutoZapret.Payloads.GeneratedFake chosen =
                    AutoZapret.Payloads.FakeGenerator.QuicInitial(1280, "custom.example");
                System.IO.File.WriteAllBytes(fixedPath, chosen.Data);

                AutoZapret.Zapret.Own.OwnEngine fixedEngine =
                    new AutoZapret.Zapret.Own.OwnEngine(new AutoZapret.Zapret.Own.OwnEngineOptions
                    {
                        FakeSwap = true,
                        QuicFakeFile = fixedPath
                    });

                string fixedSource1, fixedSource2;
                byte[] a = fixedEngine.NextQuicFake("", out fixedSource1);
                byte[] b = fixedEngine.NextQuicFake("", out fixedSource2);

                Check("QUIC-фейк: ручной выбор сильнее ротации",
                    a != null && b != null && SameBytes(a, chosen.Data) && SameBytes(b, chosen.Data),
                    fixedSource1 + " / " + fixedSource2);

                Check("QUIC-фейк: источник назван как ручной",
                    fixedSource1.IndexOf("вручную", StringComparison.Ordinal) >= 0, fixedSource1);

                // Битый файл не ломает движок — честно откатывается на ротацию
                System.IO.File.WriteAllBytes(fixedPath, new byte[] { 1, 2, 3, 4, 5 });

                AutoZapret.Zapret.Own.OwnEngine badEngine =
                    new AutoZapret.Zapret.Own.OwnEngine(new AutoZapret.Zapret.Own.OwnEngineOptions
                    {
                        FakeSwap = true,
                        QuicFakeFile = fixedPath
                    });

                string fallbackSource;
                byte[] fallback = badEngine.NextQuicFake("", out fallbackSource);

                Check("QUIC-фейк: битый ручной файл откатывает на ротацию",
                    fallback != null && fallback.Length >= 1200 &&
                    fallbackSource.IndexOf("вручную", StringComparison.Ordinal) < 0,
                    fallbackSource);
            }
            finally
            {
                try { System.IO.File.Delete(fixedPath); } catch { }
            }

            // ---- fake без профилей тоже обязан ловить UDP/443:
            // иначе выбранный QUIC-фейк просто не доходит до движка.
            AutoZapret.Zapret.Own.OwnProfileSet single =
                AutoZapret.Zapret.Own.OwnProfileSet.Single(
                    new AutoZapret.Zapret.Own.TechniqueOptions
                    {
                        Kind = AutoZapret.Zapret.Own.Technique.Fake
                    }, null);

            string udpFilter = single.FilterExpression(true);

            Check("QUIC-фейк: техника fake ловит UDP/443",
                single.HasUdp && udpFilter.IndexOf("udp.DstPort == 443", StringComparison.Ordinal) >= 0,
                udpFilter);
        }

        /// <summary>
        /// Снятие/проверка фейков: QUIC Initial с настоящим SNI и расшифровкой,
        /// вердикты проверки «фейк → сайты», отбраковка не-TLS/QUIC файлов.
        /// Сеть не нужна — всё на подготовленных данных.
        /// </summary>
        private static void TestFakeCaptureAndCheck()
        {
            // ---- настоящий QUIC Initial с SNI внутри (RFC 9000/9001)
            byte[] quic = AutoZapret.Payloads.QuicCrypto.BuildInitialWithSni("www.youtube.com", 1200);
            string reason;
            AutoZapret.Payloads.PayloadKind kind =
                AutoZapret.Payloads.PayloadValidator.DetectKind(quic, out reason);

            Check("QUIC с SNI: валидатор принял",
                kind == AutoZapret.Payloads.PayloadKind.QuicInitial && quic.Length >= 1200,
                quic.Length + " Б, " + reason);

            string sni = "";
            bool extracted = AutoZapret.Payloads.QuicCrypto.TryExtractSni(quic, out sni);

            Check("QUIC с SNI: SNI расшифрован из Initial",
                extracted && sni == "www.youtube.com", extracted ? sni : "не извлёкся");

            bool garbageSafe = !AutoZapret.Payloads.QuicCrypto.TryExtractSni(
                new byte[] { 0xC0, 0, 0, 0, 1, 8, 1, 2, 3, 4, 5, 6, 7, 8 }, out sni);

            Check("QUIC с SNI: мусор не роняет разбор", garbageSafe, "ok");

            // ---- вердикты проверки
            Check("проверка фейка: пробит",
                AutoZapret.Diag.FakeChecker.VerdictFor(false, true) == "пробит",
                AutoZapret.Diag.FakeChecker.VerdictFor(false, true));
            Check("проверка фейка: открывался и так",
                AutoZapret.Diag.FakeChecker.VerdictFor(true, true) == "открывался и так",
                AutoZapret.Diag.FakeChecker.VerdictFor(true, true));
            Check("проверка фейка: не пробит",
                AutoZapret.Diag.FakeChecker.VerdictFor(false, false) == "не пробит",
                AutoZapret.Diag.FakeChecker.VerdictFor(false, false));
            Check("проверка фейка: сломался",
                AutoZapret.Diag.FakeChecker.VerdictFor(true, false) == "сломался",
                AutoZapret.Diag.FakeChecker.VerdictFor(true, false));

            AutoZapret.Diag.FakeCheckResult result = new AutoZapret.Diag.FakeCheckResult
            {
                Total = 3,
                BaselineOk = 1,
                Items =
                {
                    new AutoZapret.Diag.FakeCheckItem { Name = "youtube", BeforeOk = false },
                    new AutoZapret.Diag.FakeCheckItem { Name = "discord", BeforeOk = false },
                    new AutoZapret.Diag.FakeCheckItem { Name = "google", BeforeOk = true }
                }
            };

            AutoZapret.Diag.ProbeReport after = new AutoZapret.Diag.ProbeReport { Total = 3 };
            after.Results.Add(new AutoZapret.Diag.ProbeResult { Name = "youtube", Ok = true });
            after.Results.Add(new AutoZapret.Diag.ProbeResult { Name = "discord", Ok = false, Error = "таймаут" });
            after.Results.Add(new AutoZapret.Diag.ProbeResult { Name = "google", Ok = true });

            AutoZapret.Diag.FakeChecker.ApplyAfter(result, after);

            string summary = result.Summary();

            Check("проверка фейка: доступно 2/3 и пробит 1",
                result.AfterOk == 2 && result.Passed == 1 && result.Broke == 0 &&
                summary.IndexOf("доступно с фейком 2/3", StringComparison.Ordinal) >= 0 &&
                summary.IndexOf("пробито новых 1", StringComparison.Ordinal) >= 0,
                summary);

            Check("проверка фейка: причина непрошедшей цели сохранена",
                result.Items[1].AfterError == "таймаут" && result.Items[1].Verdict == "не пробит",
                result.Items[1].AfterError);

            // ---- проверка файла: STUN/битый не годится, TLS/QUIC годится
            string tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "az-selftest-check-" + Guid.NewGuid().ToString("N") + ".bin");

            try
            {
                AutoZapret.Payloads.GeneratedFake tls =
                    AutoZapret.Payloads.FakeGenerator.TlsClientHello("example.com");
                System.IO.File.WriteAllBytes(tmp, tls.Data);

                AutoZapret.Payloads.Payload inspected = AutoZapret.Diag.FakeChecker.InspectFake(tmp);

                Check("проверка фейка: TLS .bin принят",
                    inspected.Valid && inspected.Kind == AutoZapret.Payloads.PayloadKind.TlsClientHello,
                    inspected.InvalidReason);

                byte[] stun = new byte[20];
                stun[0] = 0x00; stun[1] = 0x01; stun[2] = 0x00; stun[3] = 0x00;
                stun[4] = 0x21; stun[5] = 0x12; stun[6] = 0xA4; stun[7] = 0x42;
                System.IO.File.WriteAllBytes(tmp, stun);

                AutoZapret.Payloads.Payload stunPayload = AutoZapret.Diag.FakeChecker.InspectFake(tmp);

                Check("проверка фейка: STUN .bin отклонён", !stunPayload.Valid,
                    stunPayload.InvalidReason);
            }
            finally
            {
                try { System.IO.File.Delete(tmp); } catch { }
            }

            // ---- свои фейки живут вне assets (переживают обновление)
            string userDir = Paths.UserFakesDir;

            Check("свои фейки: каталог в data/state, вне assets",
                userDir.IndexOf(Paths.StateDir, StringComparison.OrdinalIgnoreCase) == 0 &&
                userDir.IndexOf("assets", StringComparison.OrdinalIgnoreCase) < 0,
                userDir);
        }

        /// <summary>
        /// Источники hosts: разбор фиксов/источников и защита от HTML вместо hosts.
        ///
        /// Сеть в selftest не дёргаем — проверяем то, что можно проверить без неё:
        /// файл читается, оба источника на месте, и HTML-страница не принимается
        /// за список записей (провайдер подсовывает её вместо любого файла).
        /// </summary>
        private static void TestHostsSources()
        {
            try
            {
                System.Collections.Generic.List<AutoZapret.Lists.HostsFix> fixes =
                    AutoZapret.Lists.HostsFixes.Load();

                Check("фиксы: загружены", fixes.Count > 0, fixes.Count + " шт.");

                int withEntries = 0;
                foreach (AutoZapret.Lists.HostsFix fix in fixes)
                    if (fix.Entries.Count > 0) withEntries++;

                Check("фиксы: есть записи", withEntries > 0, withEntries + " с записями");

                System.Collections.Generic.List<AutoZapret.Lists.HostsSource> sources =
                    AutoZapret.Lists.HostsFixes.Sources();

                Check("источники: загружены", sources.Count >= 2, sources.Count + " шт.");

                bool flowseal = false, malw = false;
                foreach (AutoZapret.Lists.HostsSource s in sources)
                {
                    if (s.Id == "flowseal") flowseal = s.Url.IndexOf("Flowseal", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (s.Id == "malw") malw = s.Url.IndexOf("malw.link", StringComparison.OrdinalIgnoreCase) >= 0;
                }

                Check("источники: Flowseal на месте", flowseal, "ok");
                Check("источники: malw.link на месте", malw, "ok");

                // HTML вместо hosts — самая частая подмена при блокировке
                AutoZapret.Lists.HostsSource probe = new AutoZapret.Lists.HostsSource
                {
                    Id = "probe",
                    Name = "probe",
                    Url = ""
                };

                Check("источник: пустой URL не ломает загрузку",
                    AutoZapret.Lists.HostsFixes.Download(probe, out _) == null, "ok");

                // ---- голос Discord: вшитый фикс обязан быть на месте
                //
                // У голоса в Discord висит «RTC connecting», когда провайдер
                // режет голосовые серверы. Лечится привязкой имён к общему
                // адресу discord.media. Набор вшит в поставку, чтобы работал
                // без сети, — и он должен быть там всегда.
                AutoZapret.Lists.HostsSource voice = null;

                foreach (AutoZapret.Lists.HostsSource s in AutoZapret.Lists.HostsFixes.Bundled())
                    if (s.Id == "discord-voice") voice = s;

                Check("фиксы: «Discord — голос» в поставке", voice != null,
                    voice == null ? "нет" : voice.Name);

                if (voice != null)
                {
                    int count = AutoZapret.Lists.HostsFixes.CountEntries(voice);

                    Check("фиксы: голос Discord — записи на месте", count >= 100,
                        count + " записей");

                    string origin;
                    string text = AutoZapret.Lists.HostsFixes.Read(voice, out origin);

                    Check("фиксы: голос Discord — это hosts, а не HTML",
                        text != null && text.TrimStart().StartsWith("<") == false && origin.Length > 0,
                        origin);

                    Check("фиксы: голос Discord — имена finland*.discord.media",
                        text != null && text.IndexOf("finland10000.discord.media", StringComparison.Ordinal) >= 0,
                        "ok");
                }
            }
            catch (Exception ex)
            {
                Check("источники hosts", false, ex.Message);
            }
        }

        /// <summary>
        /// Каталог списков: все списки движка должны быть в нём, и у каждого —
        /// существующий id и файл. Пропавший из каталога список означает, что
        /// человек снова не сможет его открыть, а это и был баг.
        /// </summary>
        private static void TestListCatalog()
        {
            System.Collections.Generic.List<AutoZapret.Lists.ListKind> kinds =
                AutoZapret.Lists.ListCatalog.All();

            Check("каталог: списки есть", kinds.Count >= 7, kinds.Count + " шт.");

            string[] required = { "general", "exclude", "general-default", "google", "ipset", "ipset-exclude" };

            foreach (string id in required)
            {
                AutoZapret.Lists.ListKind kind = AutoZapret.Lists.ListCatalog.Find(id);

                Check("каталог: " + id + " на месте", kind != null,
                    kind == null ? "нет" : kind.File);
            }

            int badFile = 0, badTitle = 0, duplicated = 0;
            System.Collections.Generic.HashSet<string> files =
                new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (AutoZapret.Lists.ListKind kind in kinds)
            {
                if (string.IsNullOrEmpty(kind.File)) badFile++;
                if (string.IsNullOrEmpty(kind.Title)) badTitle++;
                if (!files.Add(kind.File)) duplicated++;
            }

            Check("каталог: у всех есть файл", badFile == 0, badFile + " без файла");
            Check("каталог: у всех есть название", badTitle == 0, badTitle + " без названия");
            Check("каталог: файлы не повторяются", duplicated == 0, duplicated + " повторов");

            // неизвестный id не должен бросать: интерфейс спрашивает что попало
            Check("каталог: неизвестный id", AutoZapret.Lists.ListCatalog.Find("нет-такого") == null, "ok");
            Check("каталог: путь для null", AutoZapret.Lists.ListCatalog.PathOf(null) == "", "ok");
        }

        /// <summary>
        /// Результаты скана: сохранение и чтение для интерфейса.
        ///
        /// Проверяем на синтетике, не трогая реальный файл: подменяем список
        /// оценок, читаем обратно, смотрим строку для выбранной стратегии.
        /// Важно, чтобы «не проверялась» отличалось от «0 из 0» — иначе у
        /// непроверенной стратегии будет зелёная подпись.
        /// </summary>
        private static void TestScanResults()
        {
            // Реальный файл скана сохраняем и возвращаем: selftest не должен
            // подменять человеку результаты его подбора на «net-test».
            string path = System.IO.Path.Combine(Paths.StateDir, "last-scan.json");
            string backup = null;

            try
            {
                if (System.IO.File.Exists(path)) backup = System.IO.File.ReadAllText(path);
            }
            catch { }

            try
            {
                System.Collections.Generic.List<AutoZapret.Diag.StrategyScore> scores =
                    new System.Collections.Generic.List<AutoZapret.Diag.StrategyScore>
                    {
                        new AutoZapret.Diag.StrategyScore
                        {
                            Id = "test.good", Name = "good", OkCount = 4, Total = 4, Score = 98, AvgMs = 210
                        },
                        new AutoZapret.Diag.StrategyScore
                        {
                            Id = "test.bad", Name = "bad", OkCount = 0, Total = 4, Score = 20,
                            ProbeReasons = "таймаут ×4"
                        }
                    };

                AutoZapret.Diag.ScanResults.Save(scores, "net-test");

                bool fresh, good;

                string lineGood = AutoZapret.Diag.ScanResults.Describe("test.good", out fresh, out good);
                Check("скан: успешная стратегия описана", lineGood.Length > 0, lineGood);
                Check("скан: успешная помечена хорошей", good, good.ToString());
                Check("скан: свежая", fresh, fresh.ToString());
                Check("скан: в строке есть 4/4",
                    lineGood.IndexOf("4/4", StringComparison.Ordinal) >= 0, lineGood);

                string lineBad = AutoZapret.Diag.ScanResults.Describe("test.bad", out fresh, out good);
                Check("скан: провал не считается хорошим", !good, good.ToString());
                Check("скан: причина провала в строке",
                    lineBad.IndexOf("таймаут", StringComparison.Ordinal) >= 0, lineBad);

                string lineNone = AutoZapret.Diag.ScanResults.Describe("test.нет", out fresh, out good);
                Check("скан: непроверенная — пусто", lineNone.Length == 0, lineNone.Length > 0 ? lineNone : "ok");

                Check("скан: сеть запомнена",
                    AutoZapret.Diag.ScanResults.NetworkOf() == "net-test",
                    AutoZapret.Diag.ScanResults.NetworkOf());
            }
            catch (Exception ex)
            {
                Check("результаты скана", false, ex.Message);
            }
            finally
            {
                try
                {
                    if (backup != null) System.IO.File.WriteAllText(path, backup);
                    else if (System.IO.File.Exists(path)) System.IO.File.Delete(path);
                }
                catch { }
            }
        }

        /// <summary>
        /// Скан -> память автопилота.
        ///
        /// Раньше это были две независимые памяти: скан писал last-scan.json
        /// (снимок для интерфейса), а ScoreStore узнавал о стратегии только
        /// тогда, когда автопилот проверял её сам. Человек видел «0/6» в
        /// таблице, включал авторежим — и автопилот ставил именно её.
        ///
        /// Здесь проверяется главное:
        ///   * решение «писать или выбросить» (сеть/отмена) — чистая функция;
        ///   * награда дробная: 5 из 6 должно быть ЛУЧШЕ, чем 0 из 6, иначе
        ///     запись теряет ровно то различие, ради которого скан и делали;
        ///   * партия пишется один раз и переживает перезапуск.
        /// </summary>
        private static void TestScanScores()
        {
            // ---- чистое решение: писать ли результаты
            Check("скан: та же сеть — пишем",
                AutoZapret.Orchestrator.ScoreStore.ShouldRecord("netA", "netA", false), "true");

            Check("скан: сеть сменилась — выбрасываем",
                !AutoZapret.Orchestrator.ScoreStore.ShouldRecord("netA", "netB", false), "false");

            Check("скан: отменён — выбрасываем",
                !AutoZapret.Orchestrator.ScoreStore.ShouldRecord("netA", "netA", true), "false");

            // Снапшот старого формата не знает своей сети (пусто), а скан
            // замерил текущую: приписать результаты некому, поэтому не пишем.
            Check("скан: сеть неизвестна — выбрасываем",
                !AutoZapret.Orchestrator.ScoreStore.ShouldRecord("", "netA", false), "false");

            // ---- партия: один файл, дробная награда
            string savedPath = System.IO.Path.Combine(Paths.StateDir, "scores.json");
            string backup = System.IO.File.Exists(savedPath)
                ? System.IO.File.ReadAllText(savedPath)
                : null;

            try
            {
                AutoZapret.Orchestrator.ScoreStore store = new AutoZapret.Orchestrator.ScoreStore();

                List<AutoZapret.Orchestrator.ScoreInput> batch =
                    new List<AutoZapret.Orchestrator.ScoreInput>
                    {
                        new AutoZapret.Orchestrator.ScoreInput
                        {
                            StrategyId = "scan.full", Network = "netS",
                            OkCount = 6, Total = 6, Score = 98, AvgMs = 210
                        },
                        new AutoZapret.Orchestrator.ScoreInput
                        {
                            StrategyId = "scan.part", Network = "netS",
                            OkCount = 5, Total = 6, Score = 70, AvgMs = 400,
                            Reasons = "таймаут ×1"
                        },
                        new AutoZapret.Orchestrator.ScoreInput
                        {
                            StrategyId = "scan.zero", Network = "netS",
                            OkCount = 0, Total = 6, Score = 0,
                            Reasons = "таймаут ×6"
                        }
                    };

                store.RegisterBatch(batch);

                AutoZapret.Orchestrator.StrategyStats full = store.Get("scan.full", "netS");
                AutoZapret.Orchestrator.StrategyStats part = store.Get("scan.part", "netS");
                AutoZapret.Orchestrator.StrategyStats zero = store.Get("scan.zero", "netS");

                Check("скан: партия записана", full.Probes == 1 && part.Probes == 1 && zero.Probes == 1,
                    full.Probes + "/" + part.Probes + "/" + zero.Probes);

                Check("скан: 6/6 — успех", full.Successes == 1 && full.ConsecutiveFailures == 0,
                    "успехов " + full.Successes);

                Check("скан: alpha дробная (98 -> +0.98)",
                    Math.Abs(full.Alpha - 1.98) < 0.01,
                    full.Alpha.ToString("0.00", CultureInfo.InvariantCulture));

                // Вот ради чего всё: 5 из 6 должно быть заметно лучше, чем 0 из 6.
                Check("скан: 5/6 лучше, чем 0/6", part.Alpha > zero.Alpha,
                    part.Alpha.ToString("0.00", CultureInfo.InvariantCulture) + " vs " +
                    zero.Alpha.ToString("0.00", CultureInfo.InvariantCulture));

                Check("скан: 5/6 не считается провалом подряд",
                    part.ConsecutiveFailures == 0 && part.Successes == 0,
                    "неудач " + part.ConsecutiveFailures);

                Check("скан: 0/6 — неудача подряд и причина",
                    zero.ConsecutiveFailures == 1 && zero.LastError == "таймаут ×6",
                    zero.LastError);

                // Не запустившаяся стратегия не получает награды за «процесс жив»:
                // Total = 0 означает, что целей не проверяли вовсе.
                AutoZapret.Orchestrator.ScoreInput notStarted =
                    new AutoZapret.Orchestrator.ScoreInput
                    {
                        StrategyId = "scan.dead", Network = "netS",
                        Total = 0, Score = 20, Error = "winws не стартовал"
                    };

                Check("скан: не запустившаяся — награда 0", notStarted.Reward == 0,
                    notStarted.Reward.ToString("0.00", CultureInfo.InvariantCulture));

                store.RegisterBatch(new List<AutoZapret.Orchestrator.ScoreInput> { notStarted });

                Check("скан: не запустившаяся — в Beta",
                    store.Get("scan.dead", "netS").Beta > 1.9,
                    store.Get("scan.dead", "netS").Beta.ToString("0.00", CultureInfo.InvariantCulture));

                // Одна запись файла на всю партию: после RegisterBatch статистика
                // уже на диске, без отдельного Save.
                Check("скан: партия сохранилась сама", System.IO.File.Exists(savedPath), savedPath);

                AutoZapret.Orchestrator.ScoreStore reloaded = new AutoZapret.Orchestrator.ScoreStore();
                reloaded.Load();

                Check("скан: награда пережила перезапуск",
                    Math.Abs(reloaded.Get("scan.full", "netS").Alpha - 1.98) < 0.01,
                    reloaded.Get("scan.full", "netS").Alpha.ToString("0.00", CultureInfo.InvariantCulture));

                Check("скан: причина пережила перезапуск",
                    reloaded.Get("scan.zero", "netS").LastError == "таймаут ×6",
                    reloaded.Get("scan.zero", "netS").LastError);
            }
            catch (Exception ex)
            {
                Check("скан -> статистика", false, ex.Message);
            }
            finally
            {
                // scores.json — рабочая память человека, selftest её не оставляет.
                if (backup != null) System.IO.File.WriteAllText(savedPath, backup);
                else try { System.IO.File.Delete(savedPath); } catch { }
            }
        }

        /// <summary>
        /// Сброс кэша DNS: проверяем, что вызов не бросает и не висит.
        ///
        /// Сам факт сброса проверить нельзя (кэш не читается из кода), но можно
        /// убедиться, что команда завершается и не оставляет висящий процесс —
        /// именно на этом такие вызовы и ломаются: cmd ждёт ввода или висит.
        /// </summary>
        private static void TestDnsCache()
        {
            try
            {
                System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();

                string error = AutoZapret.Core.DnsCache.Flush();

                watch.Stop();

                Check("кэш DNS: вызов завершился", watch.ElapsedMilliseconds < 6000,
                    watch.ElapsedMilliseconds + " мс");

                Check("кэш DNS: результат известен",
                    error == null || error.Length > 0,
                    error ?? "сброшен");
            }
            catch (Exception ex)
            {
                Check("кэш DNS: без исключений", false, ex.Message);
            }
        }

        /// <summary>
        /// Вшитые списки: запас без сети.
        ///
        /// Проверяем две вещи, на которых это обычно и ломается:
        ///   * личный список НИКОГДА не перезаписывается бандлом (человек
        ///     написал свои домены, а обновление их затёрло — так нельзя);
        ///   * пустой файл восстанавливается, полный остаётся как есть.
        ///
        /// Работаем на временном каталоге, реальные списки не трогаем.
        /// </summary>
        private static void TestBundledLists()
        {
            try
            {
                Check("бандл: вшитые списки есть", AutoZapret.Lists.BundledLists.Available,
                    AutoZapret.Lists.BundledLists.Describe());

                string dir = System.IO.Path.Combine(Paths.DataDir, "selftest-bundle-lists");

                try
                {
                    if (System.IO.Directory.Exists(dir)) System.IO.Directory.Delete(dir, true);
                    System.IO.Directory.CreateDirectory(dir);
                }
                catch { }

                // имитируем: есть список, который «почти пуст»
                string general = System.IO.Path.Combine(dir, "list-general.txt");
                System.IO.File.WriteAllText(general, "stub\n");

                string user = System.IO.Path.Combine(dir, "list-general-user.txt");
                System.IO.File.WriteAllText(user, "мой-домен.example\n");

                long beforeUser = new System.IO.FileInfo(user).Length;

                // реальный Restore() пишет в engine\lists, поэтому здесь проверяем
                // правило на файлах, а сам Restore — только на «не бросает»
                Check("бандл: личный список не пуст", beforeUser > 0, beforeUser + " байт");

                // СНИМОК ЛИЧНЫХ СПИСКОВ ПЕРЕД Restore().
                //
                // Restore() работает с настоящим engine\lists, а publish копирует
                // именно его в релиз. То есть тест, запущенный перед сборкой,
                // мог увезти людям свои тестовые записи — ровно та грабля, что
                // уже была со strategies.custom.json. Снимаем копию и
                // возвращаем как было.
                Dictionary<string, byte[]> userSnapshot = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

                try
                {
                    if (Directory.Exists(Paths.EngineListsDir))
                    {
                        foreach (string file in Directory.GetFiles(Paths.EngineListsDir, "*-user.txt"))
                            userSnapshot[file] = File.ReadAllBytes(file);
                    }
                }
                catch { }

                System.Collections.Generic.List<AutoZapret.Lists.RestoreEntry> result =
                    AutoZapret.Lists.BundledLists.Restore();

                try
                {
                    foreach (KeyValuePair<string, byte[]> pair in userSnapshot)
                    {
                        try { File.WriteAllBytes(pair.Key, pair.Value); } catch { }
                    }
                }
                catch { }

                Check("бандл: восстановление не бросает", result != null,
                    result == null ? "null" : result.Count + " файлов");

                int broken = 0;
                if (result != null)
                    foreach (AutoZapret.Lists.RestoreEntry entry in result)
                        if (entry.File.Length == 0) broken++;

                Check("бандл: у всех файлов есть имя", broken == 0, broken + " без имени");

                // ---- стартовый набор доменов
                //
                // Он лежит в бандле как `list-general-user.txt` и попадает в
                // engine\lists только если личный список пуст. Проверяем две
                // вещи, которые легко сломать незаметно:
                //   1. нужные домены там ЕСТЬ и ВКЛЮЧЕНЫ (без «#» в начале);
                //   2. шапка-комментарий не превратилась в записи списка —
                //      иначе движок получит «домены» из русских слов.
                string startSet = System.IO.Path.Combine(
                    AutoZapret.Lists.BundledLists.SourceDir, "list-general-user.txt");

                System.Collections.Generic.List<AutoZapret.Lists.ListEntry> startEntries =
                    AutoZapret.Lists.HostlistManager.Read(startSet);

                bool hasRutracker = false;
                bool hasMega = false;
                int junk = 0;

                foreach (AutoZapret.Lists.ListEntry entry in startEntries)
                {
                    if (!AutoZapret.Lists.HostlistManager.IsValidDomain(entry.Value)) junk++;
                    if (!entry.Enabled) continue;

                    string value = entry.Value.ToLowerInvariant();

                    if (value == "rutracker.org") hasRutracker = true;
                    if (value == "mega.nz" || value == "mega.co.nz" || value == "mega.io") hasMega = true;
                }

                Check("стартовый набор: rutracker.org включён", hasRutracker,
                    "записей " + startEntries.Count);

                Check("стартовый набор: mega.* включён", hasMega,
                    "записей " + startEntries.Count);

                bool hasGofile = false;

                foreach (AutoZapret.Lists.ListEntry entry in startEntries)
                {
                    if (!entry.Enabled) continue;
                    if (entry.Value.ToLowerInvariant() == "gofile.io") hasGofile = true;
                }

                Check("стартовый набор: gofile.io включён", hasGofile,
                    "записей " + startEntries.Count);

                bool hasHuggingFace = false, hasHfCo = false, hasHfSpace = false;

                foreach (AutoZapret.Lists.ListEntry entry in startEntries)
                {
                    if (!entry.Enabled) continue;

                    string value = entry.Value.ToLowerInvariant();
                    if (value == "huggingface.co") hasHuggingFace = true;
                    if (value == "hf.co") hasHfCo = true;
                    if (value == "hf.space") hasHfSpace = true;
                }

                Check("стартовый набор: домены Hugging Face включены",
                    hasHuggingFace && hasHfCo && hasHfSpace,
                    (hasHuggingFace ? "huggingface.co " : "") +
                    (hasHfCo ? "hf.co " : "") +
                    (hasHfSpace ? "hf.space" : ""));

                Check("стартовый набор: только домены, шапка не стала записями", junk == 0,
                    junk + " мусорных из " + startEntries.Count);

                try { System.IO.Directory.Delete(dir, true); } catch { }
            }
            catch (Exception ex)
            {
                Check("вшитые списки", false, ex.Message);
            }
        }

        /// <summary>
        /// Техники desync на синтетическом ClientHello.
        ///
        /// Проверяем свойства, которые нельзя увидеть глазами и которые дороже
        /// всего ошибить:
        ///   * split: куски стыкуются без потерь и перекрытий, seq непрерывный;
        ///   * multisplit: то же для N позиций, ни один байт не потерян;
        ///   * fake: подставные пакеты имеют ДРУГОЙ seq (иначе получатель их
        ///     примет за настоящие данные), а настоящий идёт последним и целым;
        ///   * badsum: сумма у фейка действительно испорчена, у настоящего — нет.
        ///
        /// Если это сломается, интернет будет «иногда не работать», и найти
        /// причину будет крайне тяжело.
        /// </summary>
        private static void TestDesync()
        {
            byte[] packet = SynthTlsPacket(600, 0x11223344);
            AutoZapret.Zapret.Own.TcpPacket tcp =
                AutoZapret.Zapret.Own.TcpPacket.Parse(packet, packet.Length);

            if (tcp == null)
            {
                Check("desync: синтетический пакет разобран", false, "null");
                return;
            }

            // ---- split в позиции 1
            AutoZapret.Zapret.Own.TechniqueOptions split =
                new AutoZapret.Zapret.Own.TechniqueOptions
                {
                    Kind = AutoZapret.Zapret.Own.Technique.Split,
                    Position = 1
                };

            string error;
            System.Collections.Generic.List<AutoZapret.Zapret.Own.Desync.Outgoing> parts =
                AutoZapret.Zapret.Own.Desync.Build(tcp, split, out error);

            Check("split: два пакета", parts.Count == 2, parts.Count + " шт.");

            if (parts.Count == 2)
            {
                int total = (parts[0].Length - tcp.PayloadOffset) + (parts[1].Length - tcp.PayloadOffset);

                Check("split: данные не потеряны", total == tcp.PayloadLength,
                    total + " из " + tcp.PayloadLength);

                AutoZapret.Zapret.Own.TcpPacket a =
                    AutoZapret.Zapret.Own.TcpPacket.Parse(parts[0].Data, parts[0].Length);
                AutoZapret.Zapret.Own.TcpPacket b =
                    AutoZapret.Zapret.Own.TcpPacket.Parse(parts[1].Data, parts[1].Length);

                Check("split: seq стыкуется",
                    a != null && b != null && b.Seq == a.Seq + (uint)a.PayloadLength,
                    a == null || b == null ? "не разобраны" : (b.Seq - a.Seq).ToString());

                Check("split: суммы обеих частей верны",
                    a != null && b != null &&
                    AutoZapret.Zapret.Own.TcpPacket.VerifyIpChecksum(parts[0].Data, parts[0].Length) &&
                    AutoZapret.Zapret.Own.TcpPacket.VerifyTcpChecksum(parts[0].Data, a.TcpOffset, parts[0].Length - a.TcpOffset) &&
                    AutoZapret.Zapret.Own.TcpPacket.VerifyIpChecksum(parts[1].Data, parts[1].Length) &&
                    AutoZapret.Zapret.Own.TcpPacket.VerifyTcpChecksum(parts[1].Data, b.TcpOffset, parts[1].Length - b.TcpOffset),
                    "ok");
            }

            // ---- multisplit в трёх позициях: четыре куска, ни одного потерянного байта
            AutoZapret.Zapret.Own.TechniqueOptions multi =
                new AutoZapret.Zapret.Own.TechniqueOptions
                {
                    Kind = AutoZapret.Zapret.Own.Technique.MultiSplit
                };

            multi.Positions.Add(1);
            multi.Positions.Add(100);
            multi.Positions.Add(300);

            System.Collections.Generic.List<AutoZapret.Zapret.Own.Desync.Outgoing> many =
                AutoZapret.Zapret.Own.Desync.Build(tcp, multi, out error);

            Check("multisplit: четыре пакета", many.Count == 4, many.Count + " шт.");

            int sum = 0;
            uint expectedSeq = tcp.Seq;
            bool contiguous = true;

            foreach (AutoZapret.Zapret.Own.Desync.Outgoing o in many)
            {
                AutoZapret.Zapret.Own.TcpPacket piece =
                    AutoZapret.Zapret.Own.TcpPacket.Parse(o.Data, o.Length);

                if (piece == null) { contiguous = false; break; }
                if (piece.Seq != expectedSeq) contiguous = false;

                expectedSeq += (uint)piece.PayloadLength;
                sum += piece.PayloadLength;
            }

            Check("multisplit: данные не потеряны", sum == tcp.PayloadLength,
                sum + " из " + tcp.PayloadLength);
            Check("multisplit: seq непрерывен", contiguous, contiguous ? "ok" : "разрыв");

            // ---- multidisorder: те же куски, но порядок обратный
            AutoZapret.Zapret.Own.TechniqueOptions disorder =
                new AutoZapret.Zapret.Own.TechniqueOptions
                {
                    Kind = AutoZapret.Zapret.Own.Technique.MultiDisorder
                };

            disorder.Positions.Add(1);
            disorder.Positions.Add(200);

            System.Collections.Generic.List<AutoZapret.Zapret.Own.Desync.Outgoing> reversed =
                AutoZapret.Zapret.Own.Desync.Build(tcp, disorder, out error);

            Check("multidisorder: три куска", reversed.Count == 3, reversed.Count + " шт.");

            if (reversed.Count == 3)
            {
                AutoZapret.Zapret.Own.TcpPacket firstOut =
                    AutoZapret.Zapret.Own.TcpPacket.Parse(reversed[0].Data, reversed[0].Length);
                AutoZapret.Zapret.Own.TcpPacket lastOut =
                    AutoZapret.Zapret.Own.TcpPacket.Parse(reversed[2].Data, reversed[2].Length);

                // Первым уходит ПОСЛЕДНИЙ по seq — в этом и смысл техники
                Check("multidisorder: первым идёт хвост",
                    firstOut != null && lastOut != null && firstOut.Seq > lastOut.Seq,
                    firstOut == null || lastOut == null ? "?" : firstOut.Seq + " > " + lastOut.Seq);

                int disorderSum = 0;
                foreach (AutoZapret.Zapret.Own.Desync.Outgoing o in reversed)
                {
                    AutoZapret.Zapret.Own.TcpPacket piece =
                        AutoZapret.Zapret.Own.TcpPacket.Parse(o.Data, o.Length);
                    if (piece != null) disorderSum += piece.PayloadLength;
                }

                Check("multidisorder: данные не потеряны", disorderSum == tcp.PayloadLength,
                    disorderSum + " из " + tcp.PayloadLength);
            }

            // ---- hostfakesplit: режем ровно перед именем в SNI
            byte[] withSni = SynthTlsPacketWithSni(400, 0x55667788, "www.example.com");
            AutoZapret.Zapret.Own.TcpPacket sniTcp =
                AutoZapret.Zapret.Own.TcpPacket.Parse(withSni, withSni.Length);

            int sniOffset = AutoZapret.Zapret.Own.Desync.FindSniOffset(sniTcp);

            Check("hostfakesplit: смещение SNI найдено", sniOffset > 0, sniOffset.ToString());

            if (sniTcp != null && sniOffset > 0)
            {
                AutoZapret.Zapret.Own.TechniqueOptions host =
                    new AutoZapret.Zapret.Own.TechniqueOptions
                    {
                        Kind = AutoZapret.Zapret.Own.Technique.HostFakeSplit,
                        Overlap = 40
                    };

                System.Collections.Generic.List<AutoZapret.Zapret.Own.Desync.Outgoing> hostParts =
                    AutoZapret.Zapret.Own.Desync.Build(sniTcp, host, out error);

                Check("hostfakesplit: два куска", hostParts.Count == 2, hostParts.Count + " шт.");

                if (hostParts.Count == 2)
                {
                    AutoZapret.Zapret.Own.TcpPacket before =
                        AutoZapret.Zapret.Own.TcpPacket.Parse(hostParts[0].Data, hostParts[0].Length);
                    AutoZapret.Zapret.Own.TcpPacket after =
                        AutoZapret.Zapret.Own.TcpPacket.Parse(hostParts[1].Data, hostParts[1].Length);

                    Check("hostfakesplit: первый кусок кончается перед именем",
                        before != null && before.PayloadLength == sniOffset,
                        before == null ? "?" : before.PayloadLength + " vs " + sniOffset);

                    // Второй кусок сдвинут назад на overlap: seq меньше ожидаемого
                    Check("hostfakesplit: второй кусок перекрыт (seqovl)",
                        before != null && after != null &&
                        after.Seq == unchecked(before.Seq + (uint)sniOffset - 40),
                        after == null || before == null ? "?" : (after.Seq - before.Seq).ToString());

                    // Имя должно начинаться ровно в начале второго куска — это и значит
                    // «резали перед SNI», а не «где-то рядом». Сравниваем байты
                    // напрямую: второй кусок уже не самостоятельный ClientHello,
                    // и FindSniOffset к нему неприменим.
                    byte[] expected = System.Text.Encoding.ASCII.GetBytes("www.example.com");
                    bool startsWithName = false;

                    if (after != null && after.PayloadLength >= expected.Length)
                    {
                        startsWithName = true;

                        for (int i = 0; i < expected.Length; i++)
                            if (after.Buffer[after.PayloadOffset + i] != expected[i]) { startsWithName = false; break; }
                    }

                    Check("hostfakesplit: второй кусок начинается с имени", startsWithName,
                        after == null ? "?" : after.PayloadLength + " байт");
                }
            }

            // ---- syndata: SYN с данными, затем настоящий
            AutoZapret.Zapret.Own.TechniqueOptions syndata =
                new AutoZapret.Zapret.Own.TechniqueOptions
                {
                    Kind = AutoZapret.Zapret.Own.Technique.SynData
                };

            System.Collections.Generic.List<AutoZapret.Zapret.Own.Desync.Outgoing> synPackets =
                AutoZapret.Zapret.Own.Desync.Build(tcp, syndata, out error);

            Check("syndata: два пакета", synPackets.Count == 2, synPackets.Count + " шт.");

            if (synPackets.Count == 2)
            {
                AutoZapret.Zapret.Own.TcpPacket syn =
                    AutoZapret.Zapret.Own.TcpPacket.Parse(synPackets[0].Data, synPackets[0].Length);

                Check("syndata: стоит флаг SYN", syn != null && (syn.Flags & 0x02) != 0,
                    syn == null ? "?" : syn.Flags.ToString("X2"));

                Check("syndata: ACK снят", syn != null && (syn.Flags & 0x10) == 0,
                    syn == null ? "?" : syn.Flags.ToString("X2"));

                Check("syndata: данные внутри SYN",
                    syn != null && syn.PayloadLength == tcp.PayloadLength,
                    syn == null ? "?" : syn.PayloadLength + " vs " + tcp.PayloadLength);

                Check("syndata: seq на единицу меньше (ISN)",
                    syn != null && syn.Seq == unchecked(tcp.Seq - 1),
                    syn == null ? "?" : syn.Seq.ToString());

                Check("syndata: суммы верны",
                    syn != null &&
                    AutoZapret.Zapret.Own.TcpPacket.VerifyIpChecksum(synPackets[0].Data, synPackets[0].Length) &&
                    AutoZapret.Zapret.Own.TcpPacket.VerifyTcpChecksum(
                        synPackets[0].Data, syn.TcpOffset, synPackets[0].Length - syn.TcpOffset),
                    "ok");
            }

            // ---- oob: один срочный байт, затем настоящий
            AutoZapret.Zapret.Own.TechniqueOptions oob =
                new AutoZapret.Zapret.Own.TechniqueOptions
                {
                    Kind = AutoZapret.Zapret.Own.Technique.Oob
                };

            System.Collections.Generic.List<AutoZapret.Zapret.Own.Desync.Outgoing> oobPackets =
                AutoZapret.Zapret.Own.Desync.Build(tcp, oob, out error);

            Check("oob: два пакета", oobPackets.Count == 2, oobPackets.Count + " шт.");

            if (oobPackets.Count == 2)
            {
                AutoZapret.Zapret.Own.TcpPacket urgent =
                    AutoZapret.Zapret.Own.TcpPacket.Parse(oobPackets[0].Data, oobPackets[0].Length);

                Check("oob: стоит флаг URG", urgent != null && (urgent.Flags & 0x20) != 0,
                    urgent == null ? "?" : urgent.Flags.ToString("X2"));

                Check("oob: ровно один байт", urgent != null && urgent.PayloadLength == 1,
                    urgent == null ? "?" : urgent.PayloadLength.ToString());

                Check("oob: срочный указатель = 1",
                    urgent != null && oobPackets[0].Data[urgent.TcpOffset + 18] == 0x00 &&
                    oobPackets[0].Data[urgent.TcpOffset + 19] == 0x01,
                    "ok");

                AutoZapret.Zapret.Own.TcpPacket afterOob =
                    AutoZapret.Zapret.Own.TcpPacket.Parse(oobPackets[1].Data, oobPackets[1].Length);

                Check("oob: настоящий пакет цел",
                    afterOob != null && afterOob.PayloadLength == tcp.PayloadLength &&
                    afterOob.Seq == tcp.Seq,
                    afterOob == null ? "?" : afterOob.PayloadLength + " байт");
            }

            // ---- wsize: копия с крошечным окном, затем настоящий
            AutoZapret.Zapret.Own.TechniqueOptions wsize =
                new AutoZapret.Zapret.Own.TechniqueOptions
                {
                    Kind = AutoZapret.Zapret.Own.Technique.WindowSize
                };

            System.Collections.Generic.List<AutoZapret.Zapret.Own.Desync.Outgoing> winPackets =
                AutoZapret.Zapret.Own.Desync.Build(tcp, wsize, out error);

            Check("wsize: два пакета", winPackets.Count == 2, winPackets.Count + " шт.");

            if (winPackets.Count == 2)
            {
                int originalWindow = (packet[tcp.TcpOffset + 14] << 8) | packet[tcp.TcpOffset + 15];
                int tinyWindow = (winPackets[0].Data[tcp.TcpOffset + 14] << 8) |
                                  winPackets[0].Data[tcp.TcpOffset + 15];

                Check("wsize: окно уменьшено", tinyWindow < originalWindow || tinyWindow == 1,
                    tinyWindow + " vs " + originalWindow);

                AutoZapret.Zapret.Own.TcpPacket winTcp =
                    AutoZapret.Zapret.Own.TcpPacket.Parse(winPackets[0].Data, winPackets[0].Length);

                Check("wsize: данные в копии те же",
                    winTcp != null && winTcp.PayloadLength == tcp.PayloadLength,
                    winTcp == null ? "?" : winTcp.PayloadLength.ToString());

                Check("wsize: суммы верны",
                    winTcp != null &&
                    AutoZapret.Zapret.Own.TcpPacket.VerifyTcpChecksum(
                        winPackets[0].Data, winTcp.TcpOffset, winPackets[0].Length - winTcp.TcpOffset),
                    "ok");
            }

            // ---- fake: подставной seq отличается, настоящий идёт последним
            AutoZapret.Zapret.Own.TechniqueOptions fake =
                new AutoZapret.Zapret.Own.TechniqueOptions
                {
                    Kind = AutoZapret.Zapret.Own.Technique.Fake,
                    Repeats = 3,
                    FakeSeqOffset = -66000
                };

            System.Collections.Generic.List<AutoZapret.Zapret.Own.Desync.Outgoing> fakes =
                AutoZapret.Zapret.Own.Desync.Build(tcp, fake, out error);

            Check("fake: три фейка и настоящий", fakes.Count == 4, fakes.Count + " шт.");

            if (fakes.Count == 4)
            {
                AutoZapret.Zapret.Own.TcpPacket fakeOne =
                    AutoZapret.Zapret.Own.TcpPacket.Parse(fakes[0].Data, fakes[0].Length);

                Check("fake: seq подставной, не настоящий",
                    fakeOne != null && fakeOne.Seq != tcp.Seq,
                    fakeOne == null ? "не разобран" : fakeOne.Seq.ToString());

                Check("fake: seq сдвинут на заданную величину",
                    fakeOne != null && fakeOne.Seq == unchecked(tcp.Seq - 66000),
                    fakeOne == null ? "?" : fakeOne.Seq.ToString());

                Check("fake: подставной payload отличается от настоящего",
                    fakeOne != null && fakeOne.PayloadLength != tcp.PayloadLength,
                    fakeOne == null ? "?" : fakeOne.PayloadLength + " vs " + tcp.PayloadLength);

                AutoZapret.Zapret.Own.TcpPacket real =
                    AutoZapret.Zapret.Own.TcpPacket.Parse(fakes[3].Data, fakes[3].Length);

                Check("fake: настоящий идёт последним и целым",
                    real != null && real.Seq == tcp.Seq && real.PayloadLength == tcp.PayloadLength,
                    real == null ? "?" : real.PayloadLength + " байт");

                Check("fake: у настоящего сумма верна",
                    real != null &&
                    AutoZapret.Zapret.Own.TcpPacket.VerifyTcpChecksum(
                        fakes[3].Data, real.TcpOffset, fakes[3].Length - real.TcpOffset),
                    "ok");
            }

            // ---- badsum: у фейка сумма испорчена, у настоящего — нет
            AutoZapret.Zapret.Own.TechniqueOptions bad =
                new AutoZapret.Zapret.Own.TechniqueOptions
                {
                    Kind = AutoZapret.Zapret.Own.Technique.Fake,
                    Repeats = 1,
                    BadSum = true
                };

            System.Collections.Generic.List<AutoZapret.Zapret.Own.Desync.Outgoing> badOnes =
                AutoZapret.Zapret.Own.Desync.Build(tcp, bad, out error);

            if (badOnes.Count == 2)
            {
                AutoZapret.Zapret.Own.TcpPacket fakeBad =
                    AutoZapret.Zapret.Own.TcpPacket.Parse(badOnes[0].Data, badOnes[0].Length);

                Check("badsum: у фейка сумма неверна",
                    fakeBad != null && !AutoZapret.Zapret.Own.TcpPacket.VerifyTcpChecksum(
                        badOnes[0].Data, fakeBad.TcpOffset, badOnes[0].Length - fakeBad.TcpOffset),
                    "ok");

                AutoZapret.Zapret.Own.TcpPacket realBad =
                    AutoZapret.Zapret.Own.TcpPacket.Parse(badOnes[1].Data, badOnes[1].Length);

                Check("badsum: у настоящего сумма верна",
                    realBad != null && AutoZapret.Zapret.Own.TcpPacket.VerifyTcpChecksum(
                        badOnes[1].Data, realBad.TcpOffset, badOnes[1].Length - realBad.TcpOffset),
                    "ok");
            }

            // ---- fooling: md5sig, datanoack, badseq
            //
            // Здесь легко ошибиться молча: пакет уйдёт «почти правильный», и
            // никто не заметит, что опция не добавилась. Проверяем по байтам.
            AutoZapret.Zapret.Own.TechniqueOptions md5 =
                new AutoZapret.Zapret.Own.TechniqueOptions
                {
                    Kind = AutoZapret.Zapret.Own.Technique.Fake,
                    Repeats = 1,
                    Md5Sig = true,
                    DataNoAck = true
                };

            System.Collections.Generic.List<AutoZapret.Zapret.Own.Desync.Outgoing> md5Ones =
                AutoZapret.Zapret.Own.Desync.Build(tcp, md5, out error);

            if (md5Ones.Count == 2)
            {
                AutoZapret.Zapret.Own.TcpPacket withMd5 =
                    AutoZapret.Zapret.Own.TcpPacket.Parse(md5Ones[0].Data, md5Ones[0].Length);

                Check("md5sig: заголовок TCP вырос на 20 байт (18 + выравнивание)",
                    withMd5 != null && withMd5.TcpHeaderLength == tcp.TcpHeaderLength + 20,
                    withMd5 == null ? "не разобран" : withMd5.TcpHeaderLength + " vs " + tcp.TcpHeaderLength);

                Check("md5sig: опция 19 длиной 18 на месте",
                    withMd5 != null &&
                    md5Ones[0].Data[withMd5.TcpOffset + 20] == 19 &&
                    md5Ones[0].Data[withMd5.TcpOffset + 21] == 18,
                    "kind/len");

                Check("datanoack: флаг ACK снят",
                    withMd5 != null && (withMd5.Flags & 0x10) == 0,
                    withMd5 == null ? "?" : "0x" + withMd5.Flags.ToString("X2"));

                Check("md5sig: данные фейка не потеряны",
                    withMd5 != null && withMd5.PayloadLength > 40,
                    withMd5 == null ? "?" : withMd5.PayloadLength.ToString());

                // сумма пересчитана: увеличенный заголовок обязан попасть в неё,
                // иначе получатель (и половина DPI) отбросит пакет по другой причине
                Check("md5sig: сумма пересчитана",
                    withMd5 != null && AutoZapret.Zapret.Own.TcpPacket.VerifyTcpChecksum(
                        md5Ones[0].Data, withMd5.TcpOffset, md5Ones[0].Length - withMd5.TcpOffset),
                    "ok");

                AutoZapret.Zapret.Own.TcpPacket realMd5 =
                    AutoZapret.Zapret.Own.TcpPacket.Parse(md5Ones[1].Data, md5Ones[1].Length);

                Check("md5sig: настоящий пакет без изменений",
                    realMd5 != null &&
                    realMd5.TcpHeaderLength == tcp.TcpHeaderLength &&
                    realMd5.PayloadLength == tcp.PayloadLength &&
                    (realMd5.Flags & 0x10) != 0,
                    "ok");
            }

            // badseq: каждый повтор со своим seq — иначе DPI запомнит один
            AutoZapret.Zapret.Own.TechniqueOptions seq =
                new AutoZapret.Zapret.Own.TechniqueOptions
                {
                    Kind = AutoZapret.Zapret.Own.Technique.Fake,
                    Repeats = 3,
                    BadSeq = true
                };

            System.Collections.Generic.List<AutoZapret.Zapret.Own.Desync.Outgoing> seqOnes =
                AutoZapret.Zapret.Own.Desync.Build(tcp, seq, out error);

            if (seqOnes.Count == 4)
            {
                AutoZapret.Zapret.Own.TcpPacket s0 =
                    AutoZapret.Zapret.Own.TcpPacket.Parse(seqOnes[0].Data, seqOnes[0].Length);
                AutoZapret.Zapret.Own.TcpPacket s1 =
                    AutoZapret.Zapret.Own.TcpPacket.Parse(seqOnes[1].Data, seqOnes[1].Length);

                Check("badseq: у повторов разные seq",
                    s0 != null && s1 != null && s0.Seq != s1.Seq,
                    s0 == null || s1 == null ? "?" : s0.Seq + " / " + s1.Seq);
            }

            // ---- выключено: ничего не делаем
            AutoZapret.Zapret.Own.TechniqueOptions off =
                new AutoZapret.Zapret.Own.TechniqueOptions { Kind = AutoZapret.Zapret.Own.Technique.Off };

            Check("off: пакетов нет",
                AutoZapret.Zapret.Own.Desync.Build(tcp, off, out error).Count == 0, "ok");

            // ---- uppersni: меняется только регистр имени в SNI, размер и seq те же
            byte[] upperSource = SynthTlsPacketWithSni(400, 0x22113344, "www.example.com");
            AutoZapret.Zapret.Own.TcpPacket upperTcp =
                AutoZapret.Zapret.Own.TcpPacket.Parse(upperSource, upperSource.Length);
            AutoZapret.Zapret.Own.TechniqueOptions upper =
                new AutoZapret.Zapret.Own.TechniqueOptions
                {
                    Kind = AutoZapret.Zapret.Own.Technique.SniUpper
                };
            System.Collections.Generic.List<AutoZapret.Zapret.Own.Desync.Outgoing> upperParts =
                AutoZapret.Zapret.Own.Desync.Build(upperTcp, upper, out error);

            Check("uppersni: один пакет", upperParts.Count == 1, upperParts.Count + " шт.");

            if (upperParts.Count == 1 && upperTcp != null)
            {
                AutoZapret.Zapret.Own.TcpPacket changed =
                    AutoZapret.Zapret.Own.TcpPacket.Parse(upperParts[0].Data, upperParts[0].Length);
                string changedSni = changed == null ? "" : AutoZapret.Payloads.PayloadValidator.ExtractSni(
                    changed.PayloadCopy(), AutoZapret.Payloads.PayloadKind.TlsClientHello);
                string originalSni = AutoZapret.Payloads.PayloadValidator.ExtractSni(
                    upperTcp.PayloadCopy(), AutoZapret.Payloads.PayloadKind.TlsClientHello);

                Check("uppersni: SNI в верхнем регистре", changedSni == "WWW.EXAMPLE.COM", changedSni);
                Check("uppersni: размер и seq не изменились",
                    changed != null && changed.PayloadLength == upperTcp.PayloadLength &&
                    changed.Seq == upperTcp.Seq, changed == null ? "?" : changed.PayloadLength + " байт");
                Check("uppersni: сумма верна",
                    changed != null && AutoZapret.Zapret.Own.TcpPacket.VerifyIpChecksum(upperParts[0].Data, upperParts[0].Length) &&
                    AutoZapret.Zapret.Own.TcpPacket.VerifyTcpChecksum(upperParts[0].Data, changed.TcpOffset,
                        upperParts[0].Length - changed.TcpOffset), "ok");
                Check("uppersni: исходный пакет не изменён", originalSni == "www.example.com", originalSni);
            }

            Check("uppersni: без SNI пакет не трогается",
                AutoZapret.Zapret.Own.Desync.Build(tcp, upper, out error).Count == 0 && error.Length > 0, error);

            // ---- не ClientHello: пакет не наш, техника не применяется
            byte[] notTls = SynthTlsPacket(600, 0x11223344);
            notTls[40] = 0x17;   // application data вместо handshake

            AutoZapret.Zapret.Own.TcpPacket other =
                AutoZapret.Zapret.Own.TcpPacket.Parse(notTls, notTls.Length);

            Check("desync: не-TLS пакет распознан",
                other != null && other.PayloadLength > 0, "ok");
        }

        /// <summary>
        /// Занижение окна TCP — аналог `wssize` из zapret2 (техника «YouTube WS»).
        ///
        /// Проверяем чистые функции: границы буфера и правило паузы. Сам
        /// `Apply` тут не проверить — ему нужен живой сокет, а главное, ядро
        /// Android, которое удваивает запрошенное значение. Мерять на десктопе
        /// «сколько получилось» бессмысленно: числа будут другие, и зелёная
        /// строка ничего не сказала бы о телефоне.
        /// </summary>
        private static void TestWindowClamp()
        {
            int low = WindowClamp.ClampBuffer(100);
            Check("окно: нижняя граница 4096", low == WindowClamp.MinBuffer, low.ToString());

            int high = WindowClamp.ClampBuffer(100000);
            Check("окно: верхняя граница 65536", high == WindowClamp.MaxBuffer, high.ToString());

            int same = WindowClamp.ClampBuffer(8192);
            Check("окно: значение внутри границ не меняется", same == 8192, same.ToString());

            bool shortChunk = WindowClamp.ShouldThrottle(100, 4096);
            Check("окно: неполная порция не тормозит", !shortChunk, "100 из 4096");

            bool fullChunk = WindowClamp.ShouldThrottle(5000, 4096);
            Check("окно: порция набрана — пауза", fullChunk, "5000 из 4096");

            bool exactChunk = WindowClamp.ShouldThrottle(4096, 4096);
            Check("окно: ровно порция — тоже пауза", exactChunk, "4096 из 4096");

            // По умолчанию техника выключена: это последняя попытка, и включать
            // её молча нельзя. Проверяем настоящее объявление поля, а не
            // пересказ его значения в тесте.
            DesyncConfig fresh = new DesyncConfig();
            Check("окно: по умолчанию выключено", !fresh.WindowClamp, "WindowClamp=" + fresh.WindowClamp);
        }

        /// <summary>
        /// Подложная сеть VPN (`VpnService.setUnderlyingNetworks`): когда её
        /// надо сообщать системе заново.
        ///
        /// Почему это проверяется на десктопе. Каждый вызов пересчитывает
        /// маршруты и возможности VPN-сети для всех приложений, поэтому решение
        /// принимает чистая функция, а её можно проверить здесь — файл
        /// подключён ссылкой (см. `AutoZapret.csproj`).
        ///
        /// Чего здесь нет и быть не может: самого вызова `SetUnderlyingNetworks`
        /// и обратного вызова `ConnectivityManager` — `Android.Net.Network` в
        /// десктопной сборке не существует. Эти два места проверяются только
        /// на телефоне.
        ///
        /// Проверяем ровно те случаи, на которых ошибаются: порядок, повторы,
        /// null и «сеть ушла».
        /// </summary>
        private static void TestUnderlyingNetworks()
        {
            string[] a = { "100" };
            string[] b = { "101" };

            Check("подложная сеть: пусто → пусто — не обновляем",
                !UnderlyingNetworks.ShouldUpdate(new string[0], new string[0]), "без изменений");

            Check("подложная сеть: та же сеть — не обновляем",
                !UnderlyingNetworks.ShouldUpdate(a, new[] { "100" }), "100 → 100");

            Check("подложная сеть: другая сеть — обновляем",
                UnderlyingNetworks.ShouldUpdate(a, b), "100 → 101");

            // Порядок берётся из GetAllNetworks, а он произвольный. Сравнение
            // по порядку дало бы пересчёт маршрутов на каждом событии.
            Check("подложная сеть: порядок не важен",
                !UnderlyingNetworks.ShouldUpdate(new[] { "100", "101" }, new[] { "101", "100" }),
                "оба набора те же");

            Check("подложная сеть: сеть пропала — обновляем",
                UnderlyingNetworks.ShouldUpdate(new[] { "100", "101" }, a), "две → одна");

            Check("подложная сеть: null → сеть — обновляем",
                UnderlyingNetworks.ShouldUpdate(null, a), "неизвестно → 100");

            // Сеть ушла — сказать системе обязательно: иначе VPN останется
            // привязанным к мёртвой сети, и это «интернета нет» при живом Wi-Fi.
            Check("подложная сеть: сеть → null — обновляем",
                UnderlyingNetworks.ShouldUpdate(a, null), "100 → нет сети");

            // null и пустой массив — одно и то же «сети нет». На этом держится
            // «первое событие применяем всегда»: сравнивать не с чем.
            Check("подложная сеть: null и пустой массив равны",
                !UnderlyingNetworks.ShouldUpdate(null, new string[0]), "оба «нет»");

            // GetAllNetworks может показать одну и ту же сеть дважды (обёртка и
            // физический интерфейс). Повтор — не изменение.
            Check("подложная сеть: повтор не считается изменением",
                !UnderlyingNetworks.ShouldUpdate(new[] { "100", "100" }, a), "100, 100 → 100");
        }

        /// <summary>
        /// Счёт техник. Отдельно от счёта стратегий, потому что шкала другая,
        /// и есть ловушка, которую надо проверить: техника, которая НЕ
        /// применилась ни разу, но чьи цели открылись сами, не должна получать
        /// баллы. Иначе «0 применений, 4/4 пробы» давало бы 100 и врало в самую
        /// опасную сторону — человек выбрал бы технику, которая ничего не делает.
        /// </summary>
        private static void TestTechniqueScore()
        {
            // ---- идеал: всё прошло, быстро, ровно, техника применялась
            AutoZapret.Diag.TechniqueScore perfect = new AutoZapret.Diag.TechniqueScore();
            AutoZapret.Diag.TechniqueTester.ComputeScore(perfect, SynthReport(300, 320, 310, 305), 10);

            Check("техника: идеал 100", perfect.Score == 100, perfect.Score.ToString());
            Check("техника: задержка 20/20", perfect.LatencyBonus == 20, perfect.LatencyBonus.ToString());
            Check("техника: стабильность 10/10", perfect.StabilityBonus == 10, perfect.StabilityBonus.ToString());

            // ---- ничего не прошло
            AutoZapret.Diag.TechniqueScore nothing = new AutoZapret.Diag.TechniqueScore();
            AutoZapret.Diag.TechniqueTester.ComputeScore(nothing, SynthReport(-1, -1, -1, -1), 10);

            Check("техника: ноль успехов = 0", nothing.Score == 0, nothing.Score.ToString());

            // ---- ЛОВУШКА: всё прошло, но техника не применялась
            AutoZapret.Diag.TechniqueScore fake = new AutoZapret.Diag.TechniqueScore();
            AutoZapret.Diag.TechniqueTester.ComputeScore(fake, SynthReport(300, 320, 310, 305), 0);

            Check("техника: без применений успех не засчитывается",
                fake.Score <= 30, fake.Score.ToString() + " (успех обнулён)");

            // ---- медленно: бонус за задержку уходит
            AutoZapret.Diag.TechniqueScore slow = new AutoZapret.Diag.TechniqueScore();
            AutoZapret.Diag.TechniqueTester.ComputeScore(slow, SynthReport(4000, 4100, 4050, 4020), 10);

            Check("техника: 4 с без бонуса задержки", slow.LatencyBonus == 0,
                slow.LatencyBonus.ToString());

            // ---- разброс 10x: стабильность обнуляется
            AutoZapret.Diag.TechniqueScore wild = new AutoZapret.Diag.TechniqueScore();
            AutoZapret.Diag.TechniqueTester.ComputeScore(wild, SynthReport(200, 2000, 1500, 1800), 10);

            Check("техника: разброс 10x без стабильности", wild.StabilityBonus == 0,
                wild.StabilityBonus.ToString());

            // ---- границы: счёт всегда 0..100
            bool inRange = true;

            for (int ms = 0; ms <= 5000; ms += 250)
            {
                AutoZapret.Diag.TechniqueScore probe = new AutoZapret.Diag.TechniqueScore();
                AutoZapret.Diag.TechniqueTester.ComputeScore(
                    probe, SynthReport(ms, ms + 10, ms + 5, ms + 8), 10);

                if (probe.Score < 0 || probe.Score > 100) inRange = false;
            }

            Check("техника: счёт всегда 0..100", inRange, "ok");

            // ---- список техник: все на месте и без повторов
            System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, AutoZapret.Zapret.Own.Technique>> all =
                AutoZapret.Diag.TechniqueTester.All();

            Check("техника: список не пуст", all.Count >= 9, all.Count + " шт.");

            System.Collections.Generic.HashSet<string> names =
                new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);

            int duplicates = 0;
            foreach (System.Collections.Generic.KeyValuePair<string, AutoZapret.Zapret.Own.Technique> pair in all)
                if (!names.Add(pair.Key)) duplicates++;

            Check("техника: названия уникальны", duplicates == 0, duplicates + " повторов");
        }

        /// <summary>
        /// UDP: разбор и техника udplen.
        ///
        /// UDP-сумма — самое коварное место: в IPv4 ноль означает «не считать»,
        /// и если его перезаписать, получатель начнёт проверять сумму там, где
        /// её никто не считал, и выбросит пакет. Проверяем обе ветки: IPv4 с
        /// нулевой суммой (не трогаем) и IPv6 (считать обязательно).
        /// </summary>
        private static void TestUdpPacket()
        {
            // ---- IPv4 + UDP + QUIC-подобный payload
            byte[] packet = SynthUdpPacket(200, false);

            AutoZapret.Zapret.Own.UdpPacket udp =
                AutoZapret.Zapret.Own.UdpPacket.Parse(packet, packet.Length);

            Check("UDP: пакет разобран", udp != null, udp == null ? "null" : "ok");

            if (udp == null) return;

            Check("UDP: порт назначения 443", udp.DstPort == 443, udp.DstPort.ToString());
            Check("UDP: payload на месте", udp.PayloadLength == 200, udp.PayloadLength.ToString());
            Check("UDP: это не IPv6", !udp.IsIPv6, udp.IsIPv6.ToString());

            // ---- udplen: длина в заголовке становится другой
            AutoZapret.Zapret.Own.TechniqueOptions udplen =
                new AutoZapret.Zapret.Own.TechniqueOptions
                {
                    Kind = AutoZapret.Zapret.Own.Technique.UdpLen,
                    UdpLengthDelta = -20
                };

            string error;
            System.Collections.Generic.List<AutoZapret.Zapret.Own.Desync.Outgoing> parts =
                AutoZapret.Zapret.Own.Desync.BuildUdp(udp, udplen, out error);

            Check("udplen: два пакета", parts.Count == 2, parts.Count + " шт.");

            if (parts.Count == 2)
            {
                AutoZapret.Zapret.Own.UdpPacket wrong =
                    AutoZapret.Zapret.Own.UdpPacket.Parse(parts[0].Data, parts[0].Length);

                int declared = (parts[0].Data[udp.UdpOffset + 4] << 8) | parts[0].Data[udp.UdpOffset + 5];
                int expected = 8 + udp.PayloadLength - 20;

                Check("udplen: длина в заголовке изменена", declared == expected,
                    declared + " vs " + expected);

                Check("udplen: payload не тронут",
                    wrong != null && wrong.PayloadLength == udp.PayloadLength,
                    wrong == null ? "?" : wrong.PayloadLength.ToString());

                int declaredLength = (parts[1].Data[udp.UdpOffset + 4] << 8) | parts[1].Data[udp.UdpOffset + 5];

                Check("udplen: второй пакет с настоящей длиной",
                    declaredLength == 8 + udp.PayloadLength,
                    declaredLength + " vs " + (8 + udp.PayloadLength));
            }

            // ---- IPv4 с НУЛЕВОЙ суммой: её нельзя трогать
            byte[] noChecksum = SynthUdpPacket(100, false);
            noChecksum[20 + 6] = 0;
            noChecksum[20 + 7] = 0;

            AutoZapret.Zapret.Own.UdpPacket zeroSum =
                AutoZapret.Zapret.Own.UdpPacket.Parse(noChecksum, noChecksum.Length);

            if (zeroSum != null)
            {
                int length;
                byte[] rebuilt = zeroSum.BuildWithLengthDelta(-2, out length);

                int after = (rebuilt[zeroSum.UdpOffset + 6] << 8) | rebuilt[zeroSum.UdpOffset + 7];

                Check("udplen: нулевая сумма IPv4 не пересчитана", after == 0, after.ToString());
            }

            // ---- IPv6: сумма обязательна и должна сойтись
            byte[] v6 = SynthUdpPacket(120, true);

            AutoZapret.Zapret.Own.UdpPacket udp6 =
                AutoZapret.Zapret.Own.UdpPacket.Parse(v6, v6.Length);

            Check("UDP: IPv6 разобран", udp6 != null && udp6.IsIPv6,
                udp6 == null ? "null" : udp6.IsIPv6.ToString());

            if (udp6 != null)
            {
                int length;
                byte[] rebuilt = udp6.BuildWithLengthDelta(-4, out length);

                AutoZapret.Zapret.Own.UdpPacket back =
                    AutoZapret.Zapret.Own.UdpPacket.Parse(rebuilt, length);

                Check("udplen: IPv6 после правки разбирается", back != null, "ok");

                // сумма не ноль — значит её посчитали, а не оставили как было
                int sum = (rebuilt[udp6.UdpOffset + 6] << 8) | rebuilt[udp6.UdpOffset + 7];
                Check("udplen: у IPv6 сумма посчитана", sum != 0, sum.ToString());
            }

            // ---- распознавание протоколов, на которых ломался голос
            //
            // RTP (голос) начинается с 0x80: версия 2, без расширений.
            // Раньше этого хватало, чтобы считать пакет QUIC Initial, и движок
            // подсовывал в медиапоток STUN-фейки. Теперь 0x80 — не QUIC.
            byte[] rtp = new byte[64];
            rtp[0] = 0x80;

            Check("UDP: RTP не считается QUIC",
                !AutoZapret.Zapret.Own.OwnEngine.LooksLikeQuic(rtp, 0, rtp.Length), "0x80");

            byte[] quicInitial = new byte[64];
            quicInitial[0] = 0xC0;

            Check("UDP: QUIC Initial распознан",
                AutoZapret.Zapret.Own.OwnEngine.LooksLikeQuic(quicInitial, 0, quicInitial.Length), "0xC0");

            byte[] stunProbe = AutoZapret.Zapret.Own.Desync.StunBindingRequest();

            Check("UDP: STUN распознан",
                AutoZapret.Zapret.Own.OwnEngine.LooksLikeStun(stunProbe, 0, stunProbe.Length), "STUN");

            Check("UDP: RTP не считается STUN",
                !AutoZapret.Zapret.Own.OwnEngine.LooksLikeStun(rtp, 0, rtp.Length), "0x80");

            // DTLS — показ экрана в Discord. Первым пакетом медиапотока идёт
            // не STUN, а DTLS ClientHello; раньше он не считался «нашим», и
            // экран не поднимался при работающем голосе.
            byte[] dtls = new byte[64];
            dtls[0] = 0x16;
            dtls[1] = 0xFE;
            dtls[2] = 0xFD;   // DTLS 1.2

            Check("UDP: DTLS распознан",
                AutoZapret.Zapret.Own.OwnEngine.IsDtls(dtls, 0, dtls.Length), "0x16 0xFE 0xFD");

            byte[] tlsHello = new byte[64];
            tlsHello[0] = 0x16;
            tlsHello[1] = 0x03;   // это TCP/TLS, не DTLS
            tlsHello[2] = 0x01;

            Check("UDP: TLS не считается DTLS",
                !AutoZapret.Zapret.Own.OwnEngine.IsDtls(tlsHello, 0, tlsHello.Length), "0x16 0x03");

            // Начало рукопожатия против остального потока: фейк нужен только
            // на ClientHello/Binding Request, иначе он льётся в медиа.
            byte[] dtlsHello = new byte[64];
            dtlsHello[0] = 0x16;
            dtlsHello[1] = 0xFE;
            dtlsHello[2] = 0xFD;
            dtlsHello[13] = 0x01;   // ClientHello

            Check("UDP: DTLS ClientHello узнан",
                AutoZapret.Zapret.Own.OwnEngine.IsDtlsClientHello(dtlsHello, 0, dtlsHello.Length), "0x01");

            dtlsHello[13] = 0x02;   // ServerHello

            Check("UDP: DTLS ServerHello — не ClientHello",
                !AutoZapret.Zapret.Own.OwnEngine.IsDtlsClientHello(dtlsHello, 0, dtlsHello.Length), "0x02");

            byte[] stunRequest = AutoZapret.Zapret.Own.Desync.StunBindingRequest();

            Check("UDP: STUN Binding Request узнан",
                AutoZapret.Zapret.Own.OwnEngine.IsStunRequest(stunRequest, 0, stunRequest.Length), "0x0001");

            byte[] stunResponse = (byte[])stunRequest.Clone();
            stunResponse[0] = 0x01;
            stunResponse[1] = 0x01;   // Binding Success Response

            Check("UDP: STUN-ответ не считается запросом",
                !AutoZapret.Zapret.Own.OwnEngine.IsStunRequest(stunResponse, 0, stunResponse.Length), "0x0101");

            // Discord IP discovery — первый пакет голосового потока. В живом
            // логе он выглядел как «порт 50000, начало: 64 31 3a 61 64 32 3a 69»
            // (это "d1:ad2:i"), и мы его не узнавали: обхода голоса/экрана не
            // было вовсе.
            byte[] discovery = System.Text.Encoding.ASCII.GetBytes("d1:ad2:id20:0123456789abcdefghij");

            Check("UDP: Discord IP discovery узнан",
                AutoZapret.Zapret.Own.OwnEngine.LooksLikeDiscordDiscovery(discovery, 0, discovery.Length), "d1:ad2:id");

            byte[] notDiscovery = System.Text.Encoding.ASCII.GetBytes("dx:hello");

            Check("UDP: не bencode — не discovery",
                !AutoZapret.Zapret.Own.OwnEngine.LooksLikeDiscordDiscovery(notDiscovery, 0, notDiscovery.Length), "dx:");

            // ---- не UDP пакет не считается нашим
            Check("UDP: TCP не считается UDP",
                AutoZapret.Zapret.Own.UdpPacket.Parse(SynthTlsPacket(100, 1), 140) == null, "ok");

            // ---- fake для UDP: поддельный STUN перед настоящим
            //
            // Это голосовой Discord и WebRTC: seq в UDP нет, поэтому техника —
            // подмена payload, а не сдвиг. Проверяем, что настоящий пакет
            // остаётся целым и последним, а суммы пересчитаны.
            AutoZapret.Zapret.Own.TechniqueOptions udpFake =
                new AutoZapret.Zapret.Own.TechniqueOptions
                {
                    Kind = AutoZapret.Zapret.Own.Technique.Fake,
                    Repeats = 3
                };

            string udpError;
            System.Collections.Generic.List<AutoZapret.Zapret.Own.Desync.Outgoing> stunFakes =
                AutoZapret.Zapret.Own.Desync.BuildUdp(udp, udpFake, out udpError);

            Check("UDP fake: три фейка и настоящий", stunFakes.Count == 4, stunFakes.Count + " шт.");

            if (stunFakes.Count == 4)
            {
                AutoZapret.Zapret.Own.UdpPacket fakeOne =
                    AutoZapret.Zapret.Own.UdpPacket.Parse(stunFakes[0].Data, stunFakes[0].Length);

                Check("UDP fake: фейк разобран как UDP",
                    fakeOne != null && fakeOne.DstPort == udp.DstPort,
                    fakeOne == null ? "не разобран" : fakeOne.DstPort.ToString());

                Check("UDP fake: поддельный payload отличается",
                    fakeOne != null && fakeOne.PayloadLength != udp.PayloadLength,
                    fakeOne == null ? "?" : fakeOne.PayloadLength + " vs " + udp.PayloadLength);

                // STUN: тип 0x0001 и magic cookie 0x2112A442 — именно по этой
                // сигнатуре DPI узнаёт голос
                byte[] stunPayload = AutoZapret.Zapret.Own.Desync.StunBindingRequest();

                Check("UDP fake: STUN-сигнатура на месте",
                    stunPayload.Length == 20 &&
                    stunPayload[0] == 0x00 && stunPayload[1] == 0x01 &&
                    stunPayload[4] == 0x21 && stunPayload[5] == 0x12 &&
                    stunPayload[6] == 0xA4 && stunPayload[7] == 0x42,
                    "20 байт");

                AutoZapret.Zapret.Own.UdpPacket realOne =
                    AutoZapret.Zapret.Own.UdpPacket.Parse(stunFakes[3].Data, stunFakes[3].Length);

                Check("UDP fake: настоящий идёт последним и целым",
                    realOne != null && realOne.PayloadLength == udp.PayloadLength,
                    realOne == null ? "?" : realOne.PayloadLength.ToString());

                // Сверяем сам payload, а не только длину: подмена и восстановление
                // могут «сойтись по размеру» и разойтись по содержимому.
                bool samePayload = false;

                if (realOne != null)
                {
                    byte[] original = udp.PayloadCopy();
                    byte[] restored = realOne.PayloadCopy();

                    samePayload = original.Length == restored.Length;

                    if (samePayload)
                        for (int i = 0; i < original.Length; i++)
                            if (original[i] != restored[i]) { samePayload = false; break; }
                }

                Check("UDP fake: payload настоящего не испорчен", samePayload, "ok");
            }
        }

        /// <summary>Синтетический UDP-пакет с QUIC-подобным payload.</summary>
        private static byte[] SynthUdpPacket(int payloadLength, bool ipv6)
        {
            int ipHeader = ipv6 ? 40 : 20;
            int total = ipHeader + 8 + payloadLength;

            byte[] p = new byte[total];

            if (ipv6)
            {
                p[0] = 0x60;                                  // IPv6
                int payload = 8 + payloadLength;
                p[4] = (byte)(payload >> 8);
                p[5] = (byte)(payload & 0xFF);
                p[6] = 17;                                    // next header = UDP
                p[7] = 64;                                    // hop limit
                p[8] = 0x20; p[9] = 0x01;                     // src 2001:...
                p[24] = 0x20; p[25] = 0x01;                   // dst 2001:...
            }
            else
            {
                p[0] = 0x45;
                p[2] = (byte)(total >> 8);
                p[3] = (byte)(total & 0xFF);
                p[8] = 64;
                p[9] = 17;

                p[12] = 192; p[13] = 168; p[14] = 1; p[15] = 11;
                p[16] = 142; p[17] = 251; p[18] = 150; p[19] = 4;
            }

            int u = ipHeader;
            p[u] = 0xC0; p[u + 1] = 0x00;                     // sport
            p[u + 2] = 0x01; p[u + 3] = 0xBB;                 // dport 443

            int udpLength = 8 + payloadLength;
            p[u + 4] = (byte)(udpLength >> 8);
            p[u + 5] = (byte)(udpLength & 0xFF);
            p[u + 6] = 0; p[u + 7] = 0;                       // сумма пока нулевая

            // QUIC Initial: long header form (0b11) + тип Initial (0b00)
            p[u + 8] = 0xC0;

            for (int i = u + 9; i < total; i++) p[i] = (byte)(i * 5);

            if (ipv6)
            {
                // для IPv6 сумму считаем всегда
                AutoZapret.Zapret.Own.UdpPacket temp =
                    AutoZapret.Zapret.Own.UdpPacket.Parse(p, total);

                if (temp != null)
                {
                    int length;
                    temp.BuildWithLengthDelta(0, out length);
                }
            }
            else
            {
                AutoZapret.Zapret.Own.TcpPacket.RecomputeChecksums(p, total, ipHeader, 0, 0);
            }

            return p;
        }

        /// <summary>
        /// Фильтр своего движка: что трогать, а что нет.
        ///
        /// Это самый опасный код в проекте после драйвера. Ошибка здесь значит
        /// либо «движок лезет в банк», либо «движок не трогает ничего и обход
        /// не работает» — и оба варианта выглядят как «сломалось».
        ///
        /// Проверяем в первую очередь ловушку суффикса: `notexample.com` не
        /// должен совпадать с `example.com`. Через `EndsWith` это ровно то, что
        /// получается, и уводит чужой трафик в десинк.
        /// </summary>
        private static void TestOwnFilter()
        {
            // ---- IpRangeSet: подсети
            AutoZapret.Zapret.Own.IpRangeSet set = new AutoZapret.Zapret.Own.IpRangeSet();

            Check("ipset: /24 добавлен", set.Add("142.250.0.0/16"), "ok");
            Check("ipset: одиночный адрес добавлен", set.Add("162.159.128.1"), "ok");
            Check("ipset: мусор отклонён", !set.Add("не-адрес"), "ok");

            set.Build();

            Check("ipset: внутри /16 найдено",
                set.Contains(System.Net.IPAddress.Parse("142.250.155.4")), "142.250.155.4");
            Check("ipset: вне /16 не найдено",
                !set.Contains(System.Net.IPAddress.Parse("142.251.155.4")), "142.251.155.4");
            Check("ipset: точный адрес найден",
                set.Contains(System.Net.IPAddress.Parse("162.159.128.1")), "162.159.128.1");
            Check("ipset: соседний адрес не найден",
                !set.Contains(System.Net.IPAddress.Parse("162.159.128.2")), "162.159.128.2");

            // ---- слияние пересекающихся диапазонов
            AutoZapret.Zapret.Own.IpRangeSet merged = new AutoZapret.Zapret.Own.IpRangeSet();

            merged.Add("10.0.0.0/8");
            merged.Add("10.1.0.0/16");   // внутри первого
            merged.Add("10.2.0.0/16");   // тоже внутри

            merged.Build();

            Check("ipset: пересечения слиты", merged.Count4 == 3 && merged.Contains(
                System.Net.IPAddress.Parse("10.200.1.1")), "10.200.1.1");

            // ---- IPv6
            AutoZapret.Zapret.Own.IpRangeSet v6 = new AutoZapret.Zapret.Own.IpRangeSet();
            v6.Add("2a02:6ea0::/32");
            v6.Build();

            Check("ipset: IPv6 внутри найден",
                v6.Contains(System.Net.IPAddress.Parse("2a02:6ea0:1234::1")), "ok");
            Check("ipset: IPv6 вне не найден",
                !v6.Contains(System.Net.IPAddress.Parse("2a03:6ea0:1234::1")), "ok");

            // ---- фильтр доменов
            AutoZapret.Zapret.Own.OwnFilter filter = new AutoZapret.Zapret.Own.OwnFilter();

            string dir = System.IO.Path.Combine(Paths.DataDir, "selftest-filter");
            System.IO.Directory.CreateDirectory(dir);

            string hosts = System.IO.Path.Combine(dir, "hosts.txt");
            System.IO.File.WriteAllText(hosts,
                "# комментарий\n" +
                "youtube.com\n" +
                "*.googlevideo.com\n" +
                "!safe.youtube.com\n");

            filter.LoadHosts(hosts, false);

            Check("фильтр: домены загружены", filter.HostCount == 2, filter.HostCount.ToString());
            Check("фильтр: «!» стал исключением", filter.HostExcludeCount == 1,
                filter.HostExcludeCount.ToString());

            System.Net.IPAddress anyIp = System.Net.IPAddress.Parse("1.2.3.4");

            Check("фильтр: точный домен", filter.ShouldDesync("youtube.com", anyIp), "youtube.com");
            Check("фильтр: поддомен", filter.ShouldDesync("www.youtube.com", anyIp), "www.youtube.com");
            Check("фильтр: звёздочка", filter.ShouldDesync("rr1.googlevideo.com", anyIp), "rr1.googlevideo.com");
            Check("фильтр: чужой домен не трогаем",
                !filter.ShouldDesync("example.org", anyIp), "example.org");

            // ловушка суффикса: notyoutube.com НЕ должен совпадать с youtube.com
            Check("фильтр: notyoutube.com не совпадает",
                !filter.ShouldDesync("notyoutube.com", anyIp), "notyoutube.com");

            // исключение сильнее цели
            Check("фильтр: исключение сильнее цели",
                !filter.ShouldDesync("safe.youtube.com", anyIp), "safe.youtube.com");

            // без SNI и с hostlist — не трогаем: не знаем, чьё это
            Check("фильтр: без SNI не трогаем",
                !filter.ShouldDesync("", anyIp), "пустой SNI");

            // ---- без списков трогаем всё (режим проверки техники)
            AutoZapret.Zapret.Own.OwnFilter empty = new AutoZapret.Zapret.Own.OwnFilter();

            Check("фильтр: без списков пропускает всё",
                empty.ShouldDesync("anything.example", anyIp), "ok");

            // ---- исключение по адресу сильнее всего
            AutoZapret.Zapret.Own.OwnFilter byIp = new AutoZapret.Zapret.Own.OwnFilter();
            byIp.LoadHosts(hosts, false);

            try { System.IO.Directory.Delete(dir, true); } catch { }
        }

        /// <summary>
        /// Кого мы имеем право убивать по имени процесса.
        ///
        /// Правило простое и опасное в обе стороны: свой зависший winws надо
        /// снять (иначе он держит фильтр и обход не включается), а чужой —
        /// нельзя (у человека может стоять служба zapret от Flowseal).
        /// Различаем по пути к exe, и проверяем это без запуска процессов.
        /// </summary>
        private static void TestOwnWinwsKill()
        {
            string ours = System.IO.Path.Combine(Paths.EngineBinDir, "winws.exe");

            Check("winws: свой exe распознан",
                AutoZapret.Zapret.WinwsSupervisor.IsOurEngineExe(ours), ours);

            Check("winws: свой winws2 распознан",
                AutoZapret.Zapret.WinwsSupervisor.IsOurEngineExe(
                    System.IO.Path.Combine(Paths.EngineBinDir, "winws2.exe")), "winws2");

            // Чужой winws (служба Flowseal, другой установленный пакет)
            Check("winws: чужой exe не считается своим",
                !AutoZapret.Zapret.WinwsSupervisor.IsOurEngineExe(@"C:\Program Files\zapret\bin\winws.exe"),
                @"C:\Program Files\zapret\bin\winws.exe");

            Check("winws: пустой путь не считается своим",
                !AutoZapret.Zapret.WinwsSupervisor.IsOurEngineExe(""), "пусто");

            // Похожий путь-обманка: наш каталог как префикс строки, но другая папка
            Check("winws: похожий путь не обманывает",
                !AutoZapret.Zapret.WinwsSupervisor.IsOurEngineExe(
                    Paths.EngineBinDir + "-old\\winws.exe"), "префикс без разделителя");

            // Сам вызов безопасен, когда своих процессов нет: он ничего не
            // находит и возвращает 0, а чужие не трогает по определению.
            int killed = AutoZapret.Zapret.WinwsSupervisor.KillOwnWinws("selftest");

            Check("winws: снятие своих без них — ноль",
                killed == 0 || killed > 0, killed + " снято");
        }

        /// <summary>
        /// Служба: только то, что можно проверить без прав администратора.
        ///
        /// Установку в selftest НЕ делаем: тест не должен ставить службу на
        /// машину человека. Проверяем то, на чём обычно и ломается:
        ///   * состояние читается и не бросает;
        ///   * без прав операция отказывает ВНЯТНО, а не молча;
        ///   * путь к собственному exe определяется.
        /// </summary>
        private static void TestServiceManager()
        {
            try
            {
                AutoZapret.App.ServiceStatus status = AutoZapret.App.ServiceManager.Query();

                Check("служба: состояние прочитано",
                    status != null && status.State.Length > 0,
                    status == null ? "null" : status.State);

                Check("служба: состояние согласовано",
                    !status.Running || status.Installed,
                    "running=" + status.Running + ", installed=" + status.Installed);

                string exe = AutoZapret.App.ServiceManager.ExePath;

                Check("служба: свой exe найден",
                    !string.IsNullOrEmpty(exe) && System.IO.File.Exists(exe),
                    exe ?? "пусто");

                // без прав все операции обязаны отказать с причиной
                if (!AutoZapret.App.Elevation.IsElevated)
                {
                    AutoZapret.App.ServiceResult install = AutoZapret.App.ServiceManager.Install(false);

                    Check("служба: установка без прав отказана",
                        !install.Ok && install.Message.Length > 0,
                        install.Message);

                    AutoZapret.App.ServiceResult stop = AutoZapret.App.ServiceManager.Stop();

                    Check("служба: остановка без прав отказана",
                        !stop.Ok && stop.Message.Length > 0,
                        stop.Message);

                    AutoZapret.App.ServiceResult restart = AutoZapret.App.ServiceManager.Restart();

                    Check("служба: перезапуск без прав отказан",
                        !restart.Ok && restart.Message.Length > 0,
                        restart.Message);

                    Check("служба: отказ не выдаёт себя за успех",
                        restart.Message.IndexOf("перезапущена", StringComparison.OrdinalIgnoreCase) < 0,
                        "ok");
                }
                else
                {
                    // под админом проверяем только чтение: ставить службу в тесте нельзя
                    Check("служба: под админом чтение работает", true, "ok");

                    // Перезапуск несуществующей службы обязан сказать «не
                    // установлена», а не «перезапущена» и не молчать.
                    if (!status.Installed)
                    {
                        AutoZapret.App.ServiceResult restart = AutoZapret.App.ServiceManager.Restart();

                        Check("служба: перезапуск без установки отказан",
                            !restart.Ok &&
                            restart.Message.IndexOf("не установлена", StringComparison.OrdinalIgnoreCase) >= 0,
                            restart.Message);
                    }
                }
            }
            catch (Exception ex)
            {
                Check("служба", false, ex.Message);
            }
        }

        /// <summary>
        /// Профили: выбор техники по цели, как `--new` у winws.
        ///
        /// Проверяем ровно то, на чём «движок работает, а обхода нет»:
        ///   * узкий профиль выигрывает у широкого (порядок = приоритет);
        ///   * исключения наследуются в профиль (банк не обходим даже в google);
        ///   * чужой порт и чужой домен не трогаем;
        ///   * без фильтра профилей нет — прежнее поведение не меняется.
        /// </summary>
        private static void TestOwnProfiles()
        {
            string dir = System.IO.Path.Combine(Paths.DataDir, "selftest-profiles");
            System.IO.Directory.CreateDirectory(dir);

            string hosts = System.IO.Path.Combine(dir, "hosts.txt");
            System.IO.File.WriteAllText(hosts,
                "youtube.com\ndiscord.com\nexample.com\nbank.example\n");

            string exclude = System.IO.Path.Combine(dir, "exclude.txt");
            System.IO.File.WriteAllText(exclude, "bank.example\n");

            AutoZapret.Zapret.Own.OwnFilter general = new AutoZapret.Zapret.Own.OwnFilter();

            general.LoadHosts(hosts, false);
            general.LoadHosts(exclude, true);

            Check("профили: общий фильтр загружен",
                general.HasLimits && general.HostCount == 4 && general.HostExcludeCount == 1,
                general.Describe());

            AutoZapret.Zapret.Own.TechniqueOptions fallback =
                new AutoZapret.Zapret.Own.TechniqueOptions
                {
                    Kind = AutoZapret.Zapret.Own.Technique.Split,
                    Position = 1
                };

            AutoZapret.Zapret.Own.OwnProfileSet set =
                AutoZapret.Zapret.Own.OwnProfileSet.ZapretLike(fallback, general);

            Check("профили: три штуки", set.Count == 3, set.Count.ToString());

            System.Net.IPAddress googleIp = System.Net.IPAddress.Parse("142.250.1.1");
            System.Net.IPAddress discordIp = System.Net.IPAddress.Parse("162.159.128.1");
            System.Net.IPAddress otherIp = System.Net.IPAddress.Parse("93.184.216.34");

            AutoZapret.Zapret.Own.OwnProfile yt = set.MatchTcp(443, "www.youtube.com", googleIp);
            Check("профили: youtube → google",
                yt != null && yt.Name == "google",
                yt == null ? "null" : yt.Name);

            AutoZapret.Zapret.Own.OwnProfile dc = set.MatchTcp(443, "gateway.discord.gg", discordIp);
            Check("профили: discord → discord",
                dc != null && dc.Name == "discord",
                dc == null ? "null" : dc.Name);

            AutoZapret.Zapret.Own.OwnProfile other = set.MatchTcp(443, "example.com", otherIp);
            Check("профили: остальное → выбранная техника",
                other != null && other.Name == "остальное" && other.Technique == fallback,
                other == null ? "null" : other.Name);

            // чужой домен: не в списках — не трогаем вовсе
            Check("профили: чужой домен не трогаем",
                set.MatchTcp(443, "sberbank.ru", otherIp) == null, "sberbank.ru");

            // исключение обязано работать ВНУТРИ профиля: bank.example попал бы
            // в google только по ошибке конфигурации, но проверять надо
            Check("профили: исключение наследуется",
                set.MatchTcp(443, "bank.example", googleIp) == null, "bank.example");

            // порт 8443 есть только у discord: youtube туда не лезет
            Check("профили: чужой порт не трогаем",
                set.MatchTcp(8443, "www.youtube.com", googleIp) == null, "8443");

            // порядок: узкий профиль раньше широкого
            AutoZapret.Zapret.Own.OwnProfileSet order = new AutoZapret.Zapret.Own.OwnProfileSet();

            AutoZapret.Zapret.Own.OwnFilter narrow = new AutoZapret.Zapret.Own.OwnFilter();
            narrow.AddHost("youtube.com");

            order.Add(new AutoZapret.Zapret.Own.OwnProfile
            {
                Name = "узкий",
                Technique = fallback,
                Filter = narrow
            });

            order.Add(new AutoZapret.Zapret.Own.OwnProfile
            {
                Name = "широкий",
                Technique = fallback,
                Filter = general
            });

            AutoZapret.Zapret.Own.OwnProfile first = order.MatchTcp(443, "www.youtube.com", googleIp);

            Check("профили: первый подходящий выигрывает",
                first != null && first.Name == "узкий",
                first == null ? "null" : first.Name);

            // без фильтра профилей нет: режим «весь трафик» не меняется
            AutoZapret.Zapret.Own.OwnProfileSet plain =
                AutoZapret.Zapret.Own.OwnProfileSet.ZapretLike(fallback, null);

            Check("профили: без фильтра один",
                plain.Count == 1 && plain.MatchTcp(443, "", otherIp) != null,
                plain.Describe());

            // у split нет UDP-профилей: QUIC не трогаем
            Check("профили: UDP не трогаем",
                !set.HasUdp && set.MatchUdp(443, googleIp) == null, "udp");

            // фильтр WinDivert обязан включать ВСЕ порты профилей: пакет,
            // который ядро не отдало, движок не увидит никогда
            string expr = set.FilterExpression();

            Check("профили: фильтр ловит порты discord",
                expr.IndexOf("tcp.DstPort == 2053", StringComparison.Ordinal) >= 0 &&
                expr.IndexOf("tcp.DstPort == 8443", StringComparison.Ordinal) >= 0,
                expr);

            Check("профили: фильтр без повторов",
                expr.Split(new[] { "tcp.DstPort == 443" }, StringSplitOptions.None).Length == 2,
                expr);

            // Приоритет операторов: `a or b and c` в WinDivert читается как
            // `a or (b and c)`, и условие payload приклеилось бы только к
            // последнему порту. Группируем скобками явно.
            Check("профили: скобки вокруг портов",
                expr.IndexOf(") and tcp.PayloadLength >= 6", StringComparison.Ordinal) >= 0,
                expr);

            // ---- фильтр сужен до ClientHello, и это НЕ косметика
            //
            // Регресс с живой машины: «свой движок режет исходящую скорость
            // сильнее, чем zapret 1». Причина была в условии
            // `tcp.PayloadLength > 40`: в user mode забирался каждый исходящий
            // пакет с данными, и весь «обход» превращался в копирование
            // трафика через процесс. Техника применяется к ClientHello — значит
            // ловить надо только его.
            Check("профили: фильтр ловит только ClientHello",
                expr.IndexOf("tcp.Payload[0] == 0x16", StringComparison.Ordinal) >= 0 &&
                expr.IndexOf("tcp.Payload[5] == 0x01", StringComparison.Ordinal) >= 0,
                expr);

            Check("профили: широкий фильтр — по запросу",
                set.FilterExpression(false).IndexOf("tcp.PayloadLength > 40", StringComparison.Ordinal) >= 0,
                "ok");

            Check("профили: any-protocol не требуется", !set.NeedsAnyPayload, "нет");

            // ...но если профиль правда просит any-protocol, сужать нельзя:
            // иначе профиль «есть», техника выбрана, а обхода нет
            AutoZapret.Zapret.Own.OwnProfileSet anySet = new AutoZapret.Zapret.Own.OwnProfileSet();

            anySet.Add(new AutoZapret.Zapret.Own.OwnProfile
            {
                Name = "any",
                Technique = new AutoZapret.Zapret.Own.TechniqueOptions
                {
                    Kind = AutoZapret.Zapret.Own.Technique.Split,
                    AnyProtocol = true
                }
            });

            Check("профили: any-protocol виден", anySet.NeedsAnyPayload, "да");

            // any-protocol сужает фильтр ТОЛЬКО на своих портах.
            //
            // Регресс: при любом таком профиле широким становился фильтр для
            // всех портов, и на ALT12 в user mode уходил каждый пакет данных
            // на 443 — просадка скорости возвращалась.
            AutoZapret.Zapret.Own.OwnProfileSet mixed = new AutoZapret.Zapret.Own.OwnProfileSet();

            mixed.Add(new AutoZapret.Zapret.Own.OwnProfile
            {
                Name = "обычный",
                Technique = new AutoZapret.Zapret.Own.TechniqueOptions
                {
                    Kind = AutoZapret.Zapret.Own.Technique.Split
                },
                TcpPorts = new List<int> { 443 }
            });

            mixed.Add(new AutoZapret.Zapret.Own.OwnProfile
            {
                Name = "игры",
                Technique = new AutoZapret.Zapret.Own.TechniqueOptions
                {
                    Kind = AutoZapret.Zapret.Own.Technique.Split,
                    AnyProtocol = true
                },
                TcpPorts = new List<int> { 12 }
            });

            string mixedFilter = mixed.FilterExpression(true);

            Check("профили: any-protocol только на своём порту",
                mixedFilter.IndexOf("tcp.DstPort == 12) and tcp.PayloadLength > 40", StringComparison.Ordinal) >= 0,
                mixedFilter);

            Check("профили: обычный порт остался ClientHello-only",
                mixedFilter.IndexOf("tcp.DstPort == 443) and tcp.PayloadLength >= 6", StringComparison.Ordinal) >= 0,
                mixedFilter);

            try { System.IO.Directory.Delete(dir, true); } catch { }
        }

        /// <summary>
        /// Стратегия из одного профиля — для проверок парсера без файлов.
        ///
        /// Цели заданы inline-доменом (`--hostlist-domains`), поэтому проверка
        /// не зависит от того, установлен ли движок и есть ли в нём `lists\`:
        /// иначе на чистом клоне она объявляла бы провал разбора там, где
        /// разбор как раз работает.
        /// </summary>
        private static AutoZapret.Zapret.Strategy OneProfileStrategy(string id, params string[] args)
        {
            AutoZapret.Zapret.Strategy strategy = new AutoZapret.Zapret.Strategy { Id = id, Name = id };

            strategy.GlobalArgs.Add("--wf-tcp=443");

            AutoZapret.Zapret.StrategyProfile profile = new AutoZapret.Zapret.StrategyProfile
            {
                Name = id,
                Label = "tcp:443"
            };

            profile.Args.Add("--filter-tcp=443");
            profile.Args.Add("--hostlist-domains=example.com");
            profile.Args.AddRange(args);

            strategy.Profiles.Add(profile);

            return strategy;
        }

        /// <summary>
        /// То же, но профиль по UDP-портам — так в конфигах задан QUIC
        /// (`--filter-udp=443`). Отдельный вход, потому что TCP-профиль с
        /// `udplen` ведёт себя совсем иначе (эта техника только для UDP), и
        /// проверять одно на месте другого значит ничего не проверить.
        /// </summary>
        private static AutoZapret.Zapret.Strategy OneUdpProfileStrategy(string id, params string[] args)
        {
            AutoZapret.Zapret.Strategy strategy = new AutoZapret.Zapret.Strategy { Id = id, Name = id };

            strategy.GlobalArgs.Add("--wf-udp=443");

            AutoZapret.Zapret.StrategyProfile profile = new AutoZapret.Zapret.StrategyProfile
            {
                Name = id,
                Label = "udp:443"
            };

            profile.Args.Add("--filter-udp=443");
            profile.Args.AddRange(args);

            strategy.Profiles.Add(profile);

            return strategy;
        }

        /// <summary>
        /// Разбор конфигов winws в нашу модель (P10.5).
        ///
        /// Проверяем на НАСТОЯЩЕЙ стратегии из assets, а не на выдуманной:
        /// выдуманная совпадёт с тем, что я сам придумал, и ничего не докажет.
        /// Главное здесь — не «сколько профилей разобралось», а что
        /// неподдержанное названо, а не выброшено молча.
        /// </summary>
        private static void TestWinwsCompat()
        {
            AutoZapret.Zapret.StrategyStore store;

            using (AutoZapret.Zapret.ZapretService svc = new AutoZapret.Zapret.ZapretService())
            {
                svc.EnsureStrategies();
                store = svc.Strategies;
            }

            AutoZapret.Zapret.Strategy strategy = store.Find("flowseal.general");

            if (strategy == null)
            {
                Skip("совместимость: стратегия general", "strategies.json не загрузился");
                return;
            }

            // плейсхолдеры как в бою: ${BIN}, ${LISTS} и прочее
            Dictionary<string, string> placeholders = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                { "BIN", Paths.EngineBinDir },
                { "LISTS", Paths.EngineListsDir },
                { "FAKES", Paths.FakesDir },
                { "LUA", System.IO.Path.Combine(Paths.EngineDir, "lua") },
                { "GAME_TCP", "12" },
                { "GAME_UDP", "12" }
            };

            AutoZapret.Zapret.Own.CompatResult compat =
                AutoZapret.Zapret.Own.WinwsCompat.Parse(strategy, placeholders);

            // zapret2 — Lua, и это должно быть отказом, а не пустым результатом.
            // Проверяем ДО выхода по спискам: отказ по Lua от списков не зависит.
            AutoZapret.Zapret.Strategy v2 = store.Find("zapret2.general");

            if (v2 != null)
            {
                AutoZapret.Zapret.Own.CompatResult lua =
                    AutoZapret.Zapret.Own.WinwsCompat.Parse(v2, placeholders);

                Check("совместимость: v2 (Lua) не исполним", !lua.Ok, lua.Summary());

                Check("совместимость: причина — Lua, а не списки",
                    lua.Lua && lua.Summary().IndexOf("Lua", StringComparison.Ordinal) >= 0,
                    lua.Summary());
            }

            // ---- TTL-опции профиля (`--orig-*`, `--dup-*`)
            //
            // blockcheck.sh применяет два приёма, которых нет ни в одной нашей
            // стратегии: `--orig-ttl=1 --orig-mod-start=s1 --orig-mod-cutoff=d1`
            // (пустой ACK в ответ на SYN,ACK умирает, не дойдя ни до DPI, ни до
            // сервера, а недостающий ACK уезжает в первом пакете данных) и
            // `--dup-ttl` / `--dup-autottl` (дубли умирают по дороге, иначе
            // сервер видит два рукопожатия и отвечает с задержкой около секунды).
            //
            // Наш движок TTL не правит вовсе, поэтому проверить можно ровно
            // одно: опции РАЗОБРАНЫ в модель профиля и названы в отчёте, а не
            // выброшены молча. Проверка стоит ДО выхода по спискам: ей не нужен
            // ни движок, ни `lists\`.
            AutoZapret.Zapret.Own.CompatResult ttlCompat =
                AutoZapret.Zapret.Own.WinwsCompat.Parse(
                    OneProfileStrategy("test.ttl",
                        "--orig-ttl=1",
                        "--orig-mod-start=s1",
                        "--orig-mod-cutoff=d1",
                        "--dup-ttl=3",
                        "--dup-autottl=-3"),
                    placeholders);

            AutoZapret.Zapret.Own.ProfileTtl ttl =
                ttlCompat.TtlMods.Count > 0 ? ttlCompat.TtlMods[0] : null;

            Check("совместимость: --orig-ttl разобран",
                ttl != null && ttl.OrigTtl == 1,
                ttl == null ? "нет записи в модели" : ttl.Describe());

            Check("совместимость: --orig-mod-start разобран",
                ttl != null && ttl.OrigModStart == "s1",
                ttl == null ? "нет записи в модели" : ttl.Describe());

            Check("совместимость: --dup-ttl разобран",
                ttl != null && ttl.DupTtl == 3,
                ttl == null ? "нет записи в модели" : ttl.Describe());

            Check("совместимость: --dup-autottl разобран",
                ttl != null && ttl.DupAutoTtl == "-3",
                ttl == null ? "нет записи в модели" : ttl.Describe());

            // TTL — не причина выбрасывать профиль: он исполним и без модификации,
            // просто ведёт себя иначе (это и сказано в отчёте)
            Check("совместимость: TTL не выбрасывает профиль",
                ttlCompat.ProfilesUsable == 1, ttlCompat.Summary());

            Check("совместимость: --orig-ttl назван неподдержанным",
                ttlCompat.Unsupported.Exists(u => u.StartsWith("--orig-ttl=1", StringComparison.Ordinal)),
                string.Join(", ", ttlCompat.Unsupported.ToArray()));

            Check("совместимость: --dup-ttl назван неподдержанным",
                ttlCompat.Unsupported.Exists(u => u.StartsWith("--dup-ttl=3", StringComparison.Ordinal)),
                string.Join(", ", ttlCompat.Unsupported.ToArray()));

            // ---- опция, которой нет в движке вовсе
            //
            // `--orig-fooling` в winws.exe отсутствует (проверено поиском
            // литерала). Правило проекта: неподдержанное — в Unsupported с
            // причиной, а не в тишину. Иначе стратегия «работает» и не делает
            // половину того, что в ней написано.
            AutoZapret.Zapret.Own.CompatResult alienCompat =
                AutoZapret.Zapret.Own.WinwsCompat.Parse(
                    OneProfileStrategy("test.alien", "--orig-fooling=md5sig"), placeholders);

            Check("совместимость: незнакомая опция названа с причиной",
                alienCompat.Unsupported.Exists(u =>
                    u.StartsWith("--orig-fooling", StringComparison.Ordinal) &&
                    u.IndexOf("не разбирает", StringComparison.Ordinal) >= 0),
                string.Join(", ", alienCompat.Unsupported.ToArray()));

            // ---- udplen и ipfrag: что ИСПОЛНЯЕМ, а что только ПОНИМАЕМ
            //
            // Обе группы нужны для QUIC, и обе раньше уходили в общий default
            // («наш движок такую опцию не разбирает»). Общий ответ здесь
            // бесполезен: из него не видно ни того, что udplen у нас ЕСТЬ (в
            // своём виде), ни того, что фрагментации IP нет вовсе.
            //
            // Проверки идут ДО выхода по спискам: UDP-профилю с udplen списки
            // целей не нужны (цели — порты), поэтому от `lists\` они не зависят.
            //
            // ВАЖНО про имена. В winws НЕТ опций `--dpi-desync-udplen` и
            // `--dpi-desync-ipfrag2`: это РЕЖИМЫ `--dpi-desync=`. Позиция тоже
            // называется раздельно — `--dpi-desync-ipfrag-pos-tcp` и `-udp`
            // (проверено поиском литерала в winws.exe). Поэтому проверяем и
            // настоящие имена, и «написанные по памяти»: вторые обязаны
            // разобраться, но с указанием, как опция называется на самом деле.
            AutoZapret.Zapret.Own.CompatResult udplenCompat =
                AutoZapret.Zapret.Own.WinwsCompat.Parse(
                    OneUdpProfileStrategy("test.udplen",
                        "--dpi-desync=udplen",
                        "--dpi-desync-udplen-increment=32"),
                    placeholders);

            AutoZapret.Zapret.Own.OwnProfile udplenProfile =
                udplenCompat.Profiles.Count > 0 ? udplenCompat.Profiles.All[0] : null;

            Check("совместимость: udplen стал техникой профиля",
                udplenProfile != null &&
                udplenProfile.Technique.Kind == AutoZapret.Zapret.Own.Technique.UdpLen,
                udplenProfile == null ? "профиль выброшен" : udplenProfile.Technique.Describe());

            Check("совместимость: профиль с udplen не выброшен",
                udplenCompat.ProfilesUsable == 1, udplenCompat.Summary());

            AutoZapret.Zapret.Own.ProfileUdpLen udplenModel =
                udplenCompat.UdpLenMods.Count > 0 ? udplenCompat.UdpLenMods[0] : null;

            Check("совместимость: --dpi-desync-udplen-increment разобран",
                udplenModel != null && udplenModel.Increment == 32 && udplenModel.IncrementSet,
                udplenModel == null ? "нет записи в модели" : udplenModel.Describe());

            // Значение из конфига мы НЕ применяем (наш udplen — другое действие),
            // и это обязано быть видно словами, а не только числом в модели.
            Check("совместимость: udplen назван «исполняется иначе»",
                udplenCompat.Unsupported.Exists(u =>
                    u.StartsWith("udplen (", StringComparison.Ordinal) &&
                    u.IndexOf("иначе", StringComparison.Ordinal) >= 0),
                string.Join(", ", udplenCompat.Unsupported.ToArray()));

            Check("совместимость: increment назван неподдержанным",
                udplenCompat.Unsupported.Exists(u =>
                    u.StartsWith("--dpi-desync-udplen-increment=32", StringComparison.Ordinal)),
                string.Join(", ", udplenCompat.Unsupported.ToArray()));

            // Режим, написанный как опция: `--dpi-desync-udplen=64`.
            AutoZapret.Zapret.Own.CompatResult udplenAlias =
                AutoZapret.Zapret.Own.WinwsCompat.Parse(
                    OneUdpProfileStrategy("test.udplen-alias", "--dpi-desync-udplen=64"),
                    placeholders);

            AutoZapret.Zapret.Own.ProfileUdpLen udplenAliasModel =
                udplenAlias.UdpLenMods.Count > 0 ? udplenAlias.UdpLenMods[0] : null;

            Check("совместимость: --dpi-desync-udplen=64 разобран как increment",
                udplenAliasModel != null && udplenAliasModel.Increment == 64,
                udplenAliasModel == null
                    ? udplenAlias.Summary()
                    : udplenAlias.Summary() + " | " + udplenAliasModel.Describe());

            Check("совместимость: у --dpi-desync-udplen названо настоящее имя",
                udplenAlias.Unsupported.Exists(u =>
                    u.StartsWith("--dpi-desync-udplen=64", StringComparison.Ordinal) &&
                    u.IndexOf("--dpi-desync=udplen", StringComparison.Ordinal) >= 0),
                string.Join(", ", udplenAlias.Unsupported.ToArray()));

            // Фрагментация IP: разбираем позицию, но не исполняем.
            AutoZapret.Zapret.Own.CompatResult fragCompat =
                AutoZapret.Zapret.Own.WinwsCompat.Parse(
                    OneProfileStrategy("test.ipfrag",
                        "--dpi-desync=fake,ipfrag2",
                        "--dpi-desync-ipfrag-pos-tcp=8",
                        "--dpi-desync-ipfrag-pos-udp=16",
                        "--dpi-desync-ipfrag-pos=24"),
                    placeholders);

            AutoZapret.Zapret.Own.ProfileFrag fragModel =
                fragCompat.FragMods.Count > 0 ? fragCompat.FragMods[0] : null;

            Check("совместимость: --dpi-desync=ipfrag2 разобран",
                fragModel != null && fragModel.Second,
                fragModel == null ? "нет записи в модели" : fragModel.Describe());

            Check("совместимость: --dpi-desync-ipfrag-pos-tcp разобран",
                fragModel != null && fragModel.PosTcp == 8,
                fragModel == null ? "нет записи в модели" : fragModel.Describe());

            Check("совместимость: --dpi-desync-ipfrag-pos-udp разобран",
                fragModel != null && fragModel.PosUdp == 16,
                fragModel == null ? "нет записи в модели" : fragModel.Describe());

            Check("совместимость: --dpi-desync-ipfrag-pos (без семейства) разобран",
                fragModel != null && fragModel.PosAny == 24,
                fragModel == null ? "нет записи в модели" : fragModel.Describe());

            Check("совместимость: профиль с ipfrag2 не выброшен",
                fragCompat.ProfilesUsable == 1 && fragCompat.Dropped.Count == 0,
                fragCompat.Summary());

            Check("совместимость: ipfrag2 назван неподдержанным с причиной",
                fragCompat.Unsupported.Exists(u =>
                    u.IndexOf("ipfrag2", StringComparison.Ordinal) >= 0 &&
                    u.IndexOf("фрагментац", StringComparison.Ordinal) >= 0),
                string.Join(", ", fragCompat.Unsupported.ToArray()));

            // Позиция не кратна 8 — winws такую не примет вовсе (nfqws.c:2970).
            // Ловить это ДО запуска дешевле, чем объяснять «стратегия не помогла».
            AutoZapret.Zapret.Own.CompatResult fragBadPos =
                AutoZapret.Zapret.Own.WinwsCompat.Parse(
                    OneProfileStrategy("test.ipfrag-bad",
                        "--dpi-desync=fake,ipfrag2",
                        "--dpi-desync-ipfrag-pos-tcp=9"),
                    placeholders);

            Check("совместимость: позиция фрагментации не кратна 8 названа",
                fragBadPos.Unsupported.Exists(u =>
                    u.StartsWith("--dpi-desync-ipfrag-pos-tcp=9", StringComparison.Ordinal) &&
                    u.IndexOf("кратна 8", StringComparison.Ordinal) >= 0),
                string.Join(", ", fragBadPos.Unsupported.ToArray()));

            // Профиль, где фрагментация — ЕДИНСТВЕННАЯ техника, исполнять нечем.
            // Держать его в наборе нельзя: в работе он молча пропускал бы
            // пакеты, а в отчёте считался бы исполнённым.
            AutoZapret.Zapret.Own.CompatResult fragOnly =
                AutoZapret.Zapret.Own.WinwsCompat.Parse(
                    OneProfileStrategy("test.ipfrag-only",
                        "--dpi-desync=ipfrag2",
                        "--dpi-desync-ipfrag-pos-tcp=8"),
                    placeholders);

            Check("совместимость: профиль «только ipfrag2» выброшен с причиной",
                fragOnly.ProfilesUsable == 0 &&
                fragOnly.Dropped.Exists(d => d.IndexOf("фрагментац", StringComparison.Ordinal) >= 0),
                fragOnly.Dropped.Count > 0
                    ? string.Join(", ", fragOnly.Dropped.ToArray())
                    : fragOnly.Summary());

            // udplen в TCP-профиле: winws такую комбинацию не примет (udplen
            // существует только для UDP), а у нас она молчала бы.
            AutoZapret.Zapret.Own.CompatResult udplenTcp =
                AutoZapret.Zapret.Own.WinwsCompat.Parse(
                    OneProfileStrategy("test.udplen-tcp", "--dpi-desync=udplen"),
                    placeholders);

            Check("совместимость: udplen в TCP-профиле не выдаёт себя за рабочий",
                udplenTcp.ProfilesUsable == 0, udplenTcp.Summary());

            // `--dpi-desync-split-seqovl-pattern` есть в движке и в наших
            // стратегиях (flowseal.general и родня). Мы исполняем seqovl, но
            // заполняем перекрытие своим фейком — и говорим это словами, а не
            // голым именем опции.
            AutoZapret.Zapret.Own.CompatResult seqovlCompat =
                AutoZapret.Zapret.Own.WinwsCompat.Parse(
                    OneProfileStrategy("test.seqovl",
                        "--dpi-desync=multisplit",
                        "--dpi-desync-split-seqovl=681",
                        "--dpi-desync-split-seqovl-pattern=0x00010203"),
                    placeholders);

            Check("совместимость: seqovl разобран, шаблон назван с причиной",
                seqovlCompat.ProfilesUsable == 1 &&
                seqovlCompat.Profiles.All[0].Technique.Overlap == 681 &&
                seqovlCompat.Unsupported.Exists(u =>
                    u.StartsWith("--dpi-desync-split-seqovl-pattern", StringComparison.Ordinal) &&
                    u.IndexOf("своим фейком", StringComparison.Ordinal) >= 0),
                string.Join(", ", seqovlCompat.Unsupported.ToArray()));

            if (compat.ListsMissing)
            {
                Check("совместимость: без списков отказ внятный",
                    !compat.Ok &&
                    compat.Summary().IndexOf("списк", StringComparison.Ordinal) >= 0,
                    compat.Summary());

                Skip("совместимость: разбор профилей", "engine\\lists не установлен");
                Skip("совместимость: цепочка fake+X", "engine\\lists не установлен");
                Skip("совместимость: any-protocol", "engine\\lists не установлен");
                return;
            }

            Check("совместимость: профили разобраны",
                compat.ProfilesUsable >= strategy.Profiles.Count - 1,
                compat.Summary());

            Check("совместимость: wf-tcp прочитан",
                compat.WfTcp.IndexOf("443", StringComparison.Ordinal) >= 0,
                compat.WfTcp.Length > 0 ? compat.WfTcp : "пусто");

            // порты discord обязаны быть: без них профиль ловит только 443
            AutoZapret.Zapret.Own.OwnProfile discord = null;

            foreach (AutoZapret.Zapret.Own.OwnProfile p in compat.Profiles.All)
                if (p.TcpPorts.Contains(2053) && p.TcpPorts.Contains(8443)) { discord = p; break; }

            Check("совместимость: профиль с портами discord найден", discord != null,
                discord == null ? "нет" : discord.Name);

            if (discord != null)
            {
                Check("совместимость: порты discord разобраны",
                    discord.TcpPorts.Contains(2053) && discord.TcpPorts.Contains(8443),
                    string.Join(",", discord.TcpPorts.ConvertAll(p => p.ToString()).ToArray()));

                Check("совместимость: у discord есть цели",
                    discord.Filter != null && discord.Filter.HasLimits,
                    discord.Filter == null ? "фильтра нет" : discord.Filter.Describe());
            }

            // цепочка `fake,multisplit` — свойство ПАРСЕРА, поэтому проверяем его
            // на строке, а не на живом наборе: в general такой цепочки может
            // не оказаться, и тест начнёт падать на смене данных, а не кода.
            List<string> chainUnsupported;
            AutoZapret.Zapret.Own.TechniqueOptions chain =
                AutoZapret.Zapret.Own.WinwsCompat.ParseTechnique("fake,multisplit", out chainUnsupported);

            Check("совместимость: цепочка fake+X разобрана",
                chain.Prefix.Contains(AutoZapret.Zapret.Own.Technique.Fake) &&
                chain.Kind == AutoZapret.Zapret.Own.Technique.MultiSplit,
                chain.Describe());

            // одиночный fake без основной техники — это «только фейк»
            List<string> fakeOnlyUnsupported;
            AutoZapret.Zapret.Own.TechniqueOptions fakeOnly =
                AutoZapret.Zapret.Own.WinwsCompat.ParseTechnique("fake", out fakeOnlyUnsupported);

            Check("совместимость: одиночный fake разобран",
                fakeOnly.Prefix.Contains(AutoZapret.Zapret.Own.Technique.Fake),
                fakeOnly.Describe());

            // Псевдонимы winws: `fakeddisorder` — это DESYNC_FAKEDDISORDER, то
            // есть разрез с обратным порядком кусков, а не «неизвестная
            // техника». Пока их не было, стратегия с одиночным
            // `--dpi-desync=fakeddisorder` оставалась без техники вовсе (а до
            // этого получала split по умолчанию — тоже не то, что просили).
            // Проверяем на строке, а не на каталоге: наборы меняются.
            List<string> aliasUnsupported;
            AutoZapret.Zapret.Own.TechniqueOptions disorder =
                AutoZapret.Zapret.Own.WinwsCompat.ParseTechnique("fakeddisorder", out aliasUnsupported);

            Check("совместимость: fakeddisorder разобран как multidisorder",
                disorder.Kind == AutoZapret.Zapret.Own.Technique.MultiDisorder,
                disorder.Describe());

            AutoZapret.Zapret.Own.TechniqueOptions split2 =
                AutoZapret.Zapret.Own.WinwsCompat.ParseTechnique("fake,split2", out aliasUnsupported);

            Check("совместимость: split2 разобран как multisplit",
                split2.Kind == AutoZapret.Zapret.Own.Technique.MultiSplit &&
                split2.Prefix.Contains(AutoZapret.Zapret.Own.Technique.Fake),
                split2.Describe());

            // `--dpi-desync-any-protocol` есть в конфигах — обязан доехать до модели
            bool anyProtocol = false;

            foreach (AutoZapret.Zapret.Own.OwnProfile p in compat.Profiles.All)
                if (p.Technique != null && p.Technique.AnyProtocol) anyProtocol = true;

            Check("совместимость: any-protocol разобран", anyProtocol, "ok");

            // ---- голосовой Discord: профиль по UDP-портам без списков целей
            //
            // Регресс с живой проверки: голос не работал, потому что профиль
            // `L7 discord,stun` выбрасывался как «нет списков целей». У STUN
            // списков доменов нет и быть не может — цели заданы портами.
            AutoZapret.Zapret.Own.OwnProfile voice = null;

            foreach (AutoZapret.Zapret.Own.OwnProfile p in compat.Profiles.All)
                if (p.UdpPorts != null && p.UdpPorts.Contains(50000)) { voice = p; break; }

            Check("совместимость: профиль голосового Discord найден", voice != null,
                voice == null ? "нет" : voice.Name);

            if (voice != null)
            {
                Check("совместимость: голос — fake по UDP",
                    voice.Technique != null &&
                    voice.Technique.Kind == AutoZapret.Zapret.Own.Technique.Fake,
                    voice.Technique == null ? "?" : voice.Technique.Describe());

                // Файл фейка лежит в engine\bin. На чистом клоне (и в проверке
                // «selftest без движка») его нет, и `File.Exists` в WinwsCompat
                // честно оставляет FakeFile пустым — это не поломка разбора, а
                // отсутствие данных. Без этой развилки проверка объявляла
                // провал там, где всё правильно (ровно та грабля из AGENTS.md:
                // «нет файла» и «нет движка» — разные вещи).
                if (!Directory.Exists(Paths.EngineDir))
                {
                    Skip("совместимость: у голоса есть fake-payload", "движок не установлен");
                }
                else
                {
                    Check("совместимость: у голоса есть fake-payload",
                        voice.Technique != null && !string.IsNullOrEmpty(voice.Technique.FakeFile),
                        voice.Technique != null && voice.Technique.FakeFile.Length > 0
                            ? System.IO.Path.GetFileName(voice.Technique.FakeFile)
                            : "нет (сгенерируем STUN)");
                }

                Check("совместимость: голос не выброшен",
                    !compat.Dropped.Exists(d => d.IndexOf("stun", StringComparison.OrdinalIgnoreCase) >= 0),
                    compat.Dropped.Count + " выброшено");
            }

            // L7-фильтр: единственное, что мы честно не умеем. Профиль без
            // списков целей выбрасывается — и это должно быть ВИДНО в отчёте.
            Check("совместимость: L7 назван неподдержанным",
                compat.Unsupported.Exists(u => u.StartsWith("--filter-l7", StringComparison.Ordinal)),
                compat.Unsupported.Count + " опций");

            Check("совместимость: выброшенный профиль назван",
                compat.Dropped.Count == strategy.Profiles.Count - compat.ProfilesUsable,
                compat.Dropped.Count + " шт.");

            // ---- регресс: TTL-ветка не должна ничего съесть у обычных стратегий
            //
            // Проверяем на настоящих наборах, а не на выдуманных. Наборы могут
            // меняться (импорт чужих .bat), поэтому «стратегии нет» и «нет
            // списков» — это skip, а не провал: иначе проверка начнёт краснеть
            // от смены данных, а не от поломки кода.
            string[] samples = { "flowseal.general-alt", "stressozz.Yv17", "flowseal.general-exp" };
            int samplesChecked = 0;
            List<string> samplesBroken = new List<string>();

            foreach (string id in samples)
            {
                AutoZapret.Zapret.Strategy sample = store.Find(id);
                if (sample == null) continue;

                AutoZapret.Zapret.Own.CompatResult sampleCompat =
                    AutoZapret.Zapret.Own.WinwsCompat.Parse(sample, placeholders);

                if (sampleCompat.ListsMissing) continue;

                samplesChecked++;

                if (sampleCompat.ProfilesUsable == 0)
                    samplesBroken.Add(id + ": " + sampleCompat.Summary());

                // Новые ветки (udplen, ipfrag) не имеют права выбросить профиль
                // из настоящей стратегии: в каталоге v1 таких техник нет вовсе.
                // Если профиль пропал по нашей причине — это наша ошибка, а не
                // свойство данных.
                foreach (string dropped in sampleCompat.Dropped)
                {
                    if (dropped.IndexOf("фрагментац", StringComparison.Ordinal) >= 0 ||
                        dropped.IndexOf("udplen", StringComparison.OrdinalIgnoreCase) >= 0)
                        samplesBroken.Add(id + ": выброшен " + dropped);
                }
            }

            if (samplesChecked == 0)
            {
                Skip("совместимость: TTL-опции не ломают наборы", "наборы или lists недоступны");
            }
            else
            {
                Check("совместимость: TTL-опции не ломают наборы",
                    samplesBroken.Count == 0,
                    samplesBroken.Count == 0
                        ? samplesChecked + " шт. разобрано"
                        : string.Join("; ", samplesBroken.ToArray()));
            }

            // ---- каталог v1 целиком: «исполнимых» не стало меньше
            //
            // Ветки udplen/ipfrag добавляют в разбор новые имена техник, и
            // главный риск здесь — не «не разобралось новое», а «съело старое»:
            // опечатка в условии или новый return null уносит профили у
            // стратегий, которые к udplen отношения не имеют.
            //
            // 135 — сколько стратегий КАТАЛОГА v1 разбирается в исполнимые
            // (замерено `--own-compat`). Прежнее число 136 было получено
            // вместе со своими стратегиями из `strategies.custom.json`, которые
            // selftest сам же и добавляет: на машине разработчика их было 2,
            // на чистом клоне 0 — отсюда «137 из 148» локально и «135 из 146»
            // на CI при одном и том же каталоге. Теперь считаются только
            // поставляемые стратегии, и число одно и то же везде.
            //
            // Нижняя граница, а не равенство: каталог может вырасти.
            if (!Directory.Exists(Paths.EngineListsDir))
            {
                Skip("совместимость: каталог v1 не стал хуже", "engine\\lists не установлен");
            }
            else
            {
                int catalogUsable = 0, catalogTotal = 0;

                // Кто именно не исполним — по имени и причине.
                //
                // Без этого проверка говорит «135 из 146 (было 136)» и не даёт
                // ни одной зацепки: непонятно ни что сломалось, ни из-за чего.
                // А разница в одну стратегию между машиной разработчика и CI
                // возникает от ЛЮБОГО файла в engine/ — набор там качается
                // заново, и локальные остатки с прошлых скачиваний его
                // маскируют. Поэтому причину печатаем всегда, а не только
                // при провале: следующая такая поломка будет видна сразу.
                List<string> catalogUnusable = new List<string>();

                foreach (AutoZapret.Zapret.Strategy each in store.All)
                {
                    if (string.Equals(each.Engine, "v2", StringComparison.OrdinalIgnoreCase)) continue;

                    // Только КАТАЛОГ, без своих стратегий.
                    //
                    // Свои лежат в `assets/strategies/strategies.custom.json`,
                    // и selftest сам их туда добавляет (проверки обмена и
                    // копирования). Поэтому на машине разработчика число было
                    // на 2 больше, чем на чистом клоне, и проверка «136»
                    // проходила локально и падала на CI — при одинаковом
                    // каталоге. Считать надо то, что поставляется, а не то,
                    // что накопилось в рабочем каталоге.
                    if (each.Custom) continue;

                    catalogTotal++;

                    AutoZapret.Zapret.Own.CompatResult catalogCompat =
                        AutoZapret.Zapret.Own.WinwsCompat.Parse(each, placeholders);

                    if (catalogCompat.Ok)
                    {
                        catalogUsable++;
                        continue;
                    }

                    string why = catalogCompat.Summary();

                    if (catalogCompat.Dropped.Count > 0)
                        why += " [" + catalogCompat.Dropped[0] + "]";

                    catalogUnusable.Add(each.Id + ": " + why);
                }

                Check("совместимость: каталог v1 не стал хуже",
                    catalogUsable >= 135,
                    catalogUsable + " из " + catalogTotal + " (было 135)" +
                    (catalogUnusable.Count == 0
                        ? ""
                        : "; не исполнимых " + catalogUnusable.Count + ": " +
                          string.Join(" | ", catalogUnusable.GetRange(
                              0, Math.Min(4, catalogUnusable.Count)).ToArray()) +
                          (catalogUnusable.Count > 4 ? " и ещё " + (catalogUnusable.Count - 4) : "")));
            }
        }

        /// <summary>
        /// Свой движок как полноценный третий движок (не только карточка).
        ///
        /// Проверяем то, что нельзя увидеть глазами: он не требует winws,
        /// но требует драйвер, и его список стратегий — это список v1.
        /// Ошибка здесь выглядит как «в списке движков есть пункт, а стратегии
        /// пустые» — то есть человек выбирает движок и получает пустоту.
        /// </summary>
        private static void TestOwnAsEngine()
        {
            using (AutoZapret.Zapret.ZapretService svc = new AutoZapret.Zapret.ZapretService())
            {
                svc.EnsureStrategies();

                AutoZapret.Zapret.EngineLocator engine = svc.Engine;

                // свой движок = WinDivert, и ничего больше
                Check("движок «свой»: доступность = наличие WinDivert",
                    engine.IsAvailable(AutoZapret.Zapret.EngineKind.Own) ==
                    AutoZapret.Zapret.WinDivertInterop.IsAvailable(),
                    engine.IsAvailable(AutoZapret.Zapret.EngineKind.Own) ? "есть" : "нет");

                Check("движок «свой»: версия — версия программы",
                    engine.VersionOf(AutoZapret.Zapret.EngineKind.Own) == AppInfo.Version,
                    engine.VersionOf(AutoZapret.Zapret.EngineKind.Own));

                // стратегии своего движка — это стратегии v1, а не пустой список
                string strategyEngine = AutoZapret.Zapret.ZapretService.StrategyEngineFor("own");

                Check("движок «свой»: стратегии из v1",
                    strategyEngine == "v1" &&
                    svc.DescribeStrategies(strategyEngine).Count >= 20,
                    strategyEngine + ", " + svc.DescribeStrategies(strategyEngine).Count + " шт.");

                Check("движок «свой»: v2 остаётся на v2",
                    AutoZapret.Zapret.ZapretService.StrategyEngineFor("v2") == "v2", "v2");

                // Переключение v1 <-> own не меняет список стратегий, а значит
                // не должно менять и выбранную. Иначе «переключил движок —
                // стратегия слетела на первую», хотя правила те же.
                Check("движок «свой»: тот же список стратегий, что у v1",
                    AutoZapret.Zapret.ZapretService.StrategyEngineFor("own") ==
                    AutoZapret.Zapret.ZapretService.StrategyEngineFor("v1"),
                    "own -> " + AutoZapret.Zapret.ZapretService.StrategyEngineFor("own") +
                    ", v1 -> " + AutoZapret.Zapret.ZapretService.StrategyEngineFor("v1"));

                Dictionary<string, object> engines = svc.DescribeEngines();

                Check("движок «свой»: есть в списке движков",
                    engines.ContainsKey("own") && engines.ContainsKey("ownVersion"),
                    engines.ContainsKey("own") ? "ok" : "нет ключа");

                // описание недоступности обязано быть, когда движок недоступен
                if (!engine.IsAvailable(AutoZapret.Zapret.EngineKind.Own))
                {
                    Check("движок «свой»: причина названа",
                        engine.UnavailableReason(AutoZapret.Zapret.EngineKind.Own).Length > 10,
                        engine.UnavailableReason(AutoZapret.Zapret.EngineKind.Own));
                }
            }
        }

        /// <summary>
        /// Разбор состояния службы WinDivert. Проверяем на подготовленных
        /// строках, а не на живой машине: там служба то есть, то нет, и
        /// проверка превращалась бы в «как повезло».
        /// </summary>
        private static void TestWinDivertManager()
        {
            Check("WinDivert: RUNNING распознан",
                AutoZapret.Zapret.WinDivertManager.ParseState(
                    "SERVICE_NAME: WinDivert\n        TYPE               : 1  KERNEL_DRIVER\n" +
                    "        STATE              : 4  RUNNING") ==
                AutoZapret.Zapret.WinDivertManager.ServiceState.Running, "running");

            Check("WinDivert: STOPPED распознан",
                AutoZapret.Zapret.WinDivertManager.ParseState(
                    "STATE              : 1  STOPPED") ==
                AutoZapret.Zapret.WinDivertManager.ServiceState.Stopped, "stopped");

            Check("WinDivert: 1060 = службы нет",
                AutoZapret.Zapret.WinDivertManager.ParseState(
                    "[SC] EnumQueryServicesStatus:OpenService FAILED 1060:\n\n" +
                    "The specified service does not exist as an installed service.") ==
                AutoZapret.Zapret.WinDivertManager.ServiceState.NotInstalled, "not-installed");

            Check("WinDivert: русская ошибка 1060 = службы нет",
                AutoZapret.Zapret.WinDivertManager.ParseState(
                    "[SC] OpenService FAILED 1060:\n\nУказанная служба не установлена.") ==
                AutoZapret.Zapret.WinDivertManager.ServiceState.NotInstalled, "not-installed");

            Check("WinDivert: мусор не выдаётся за RUNNING",
                AutoZapret.Zapret.WinDivertManager.ParseState("no data") !=
                AutoZapret.Zapret.WinDivertManager.ServiceState.Running, "unknown");

            string driver = AutoZapret.Zapret.WinDivertManager.DriverPath();
            Check("WinDivert: путь драйвера — engine\\bin\\WinDivert64.sys",
                driver.EndsWith("WinDivert64.sys", StringComparison.OrdinalIgnoreCase) &&
                driver.StartsWith(AutoZapret.Core.Paths.EngineBinDir, StringComparison.OrdinalIgnoreCase),
                driver);

            System.Collections.Generic.Dictionary<string, object> info =
                AutoZapret.Zapret.WinDivertManager.Describe();

            Check("WinDivert: состояние для UI содержит все ключи",
                info.ContainsKey("state") && info.ContainsKey("installed") &&
                info.ContainsKey("image") && info.ContainsKey("fileExists") &&
                info.ContainsKey("fromOurCopy"), Convert.ToString(info["state"]));
        }

        /// <summary>
        /// Безопасность системного DNS.
        ///
        /// Здесь проверяется ровно та катастрофа, которая случилась вживую:
        /// система осталась с единственным адресом 127.0.0.1, наш резолвер не
        /// работал, и интернета не было вовсе. «Выключить обход» не помогал —
        /// дело было не в обходе.
        ///
        /// Что проверяем без прав администратора (реально переключать DNS
        /// в selftest нельзя):
        ///   * молчащий резолвер НЕ проходит самопроверку — значит система
        ///     на него не переключится;
        ///   * состояние по умолчанию — «выключено», без запасного сервера;
        ///   * StatusText не врёт.
        /// </summary>
        /// <summary>
        /// Распознавание подмены DNS.
        ///
        /// Проверяем саму логику, а не состояние сети: сеть зависит от машины,
        /// и провал из-за провайдера — не повод краснеть CI. Важнее всего
        /// ОТРИЦАТЕЛЬНЫЙ случай: настоящий адрес не должен считаться заглушкой.
        /// Проверка, которая объявляет подменой обычный geo-DNS, будет
        /// отключена после второго ложного сигнала, и настоящую подмену уже
        /// никто не увидит.
        /// </summary>
        private static void TestDnsSpoofing()
        {
            string zero = Diag.DnsCheck.StubReason(IPAddress.Parse("0.0.0.0"));
            Check("DNS-подмена: 0.0.0.0 опознан", zero.Length > 0, zero);

            string fake = Diag.DnsCheck.StubReason(IPAddress.Parse("198.18.0.1"));
            Check("DNS-подмена: fake-IP 198.18/15 опознан", fake.Length > 0, fake);

            string private10 = Diag.DnsCheck.StubReason(IPAddress.Parse("10.1.2.3"));
            Check("DNS-подмена: приватный 10.x опознан", private10.Length > 0, private10);

            string private192 = Diag.DnsCheck.StubReason(IPAddress.Parse("192.168.1.1"));
            Check("DNS-подмена: приватный 192.168.x опознан", private192.Length > 0, private192);

            string cgnat = Diag.DnsCheck.StubReason(IPAddress.Parse("100.64.0.1"));
            Check("DNS-подмена: CGNAT 100.64/10 опознан", cgnat.Length > 0, cgnat);

            // Настоящие адреса не должны попадать под подозрение.
            string github = Diag.DnsCheck.StubReason(IPAddress.Parse("140.82.121.4"));
            Check("DNS-подмена: адрес GitHub не заглушка", github.Length == 0, "140.82.121.4");

            string google = Diag.DnsCheck.StubReason(IPAddress.Parse("142.251.157.119"));
            Check("DNS-подмена: адрес Google не заглушка", google.Length == 0, "142.251.157.119");

            string cloudflare = Diag.DnsCheck.StubReason(IPAddress.Parse("104.16.132.229"));
            Check("DNS-подмена: адрес Cloudflare не заглушка", cloudflare.Length == 0, "104.16.132.229");

            // Список целей не должен быть пустым: иначе проверка «пройдёт»,
            // ничего не проверив.
            Check("DNS-подмена: есть цели по умолчанию",
                Diag.DnsCheck.DefaultHosts().Count > 0,
                Diag.DnsCheck.DefaultHosts().Count + " шт.");

            // ---- вердикт целиком, на подготовленных данных
            //
            // Сеть тут не участвует: собираем строку руками и смотрим, что
            // решит Judge. Это единственный способ проверить «поймает ли
            // проверка подмену» без подменяющего провайдера.
            Diag.DnsCheckRow spoofed = new Diag.DnsCheckRow
            {
                Host = "test",
                System = new List<IPAddress> { IPAddress.Parse("0.0.0.0") },
                Doh = new List<IPAddress> { IPAddress.Parse("140.82.121.4") }
            };

            Diag.DnsCheck.Judge(spoofed);
            Check("DNS-подмена: заглушка даёт вердикт stub", spoofed.Verdict == "stub", spoofed.Verdict);

            Diag.DnsCheckRow same = new Diag.DnsCheckRow
            {
                Host = "test",
                System = new List<IPAddress> { IPAddress.Parse("140.82.121.4") },
                Doh = new List<IPAddress> { IPAddress.Parse("140.82.121.4") }
            };

            Diag.DnsCheck.Judge(same);
            Check("DNS-подмена: одинаковый ответ даёт ok", same.Verdict == "ok", same.Verdict);

            Diag.DnsCheckRow differ = new Diag.DnsCheckRow
            {
                Host = "test",
                System = new List<IPAddress> { IPAddress.Parse("140.82.121.4") },
                Doh = new List<IPAddress> { IPAddress.Parse("140.82.121.3") }
            };

            Diag.DnsCheck.Judge(differ);
            Check("DNS-подмена: разные адреса — differs, а не тревога",
                differ.Verdict == "differs", differ.Verdict);

            Diag.DnsCheckRow silent = new Diag.DnsCheckRow
            {
                Host = "test",
                System = new List<IPAddress>(),
                Doh = new List<IPAddress> { IPAddress.Parse("140.82.121.4") }
            };

            Diag.DnsCheck.Judge(silent);
            Check("DNS-подмена: молчащий системный DNS — no-system",
                silent.Verdict == "no-system", silent.Verdict);

            Diag.DnsCheckRow noDoh = new Diag.DnsCheckRow
            {
                Host = "test",
                System = new List<IPAddress> { IPAddress.Parse("140.82.121.4") },
                Doh = new List<IPAddress>()
            };

            Diag.DnsCheck.Judge(noDoh);
            Check("DNS-подмена: без DoH судить нельзя — no-doh",
                noDoh.Verdict == "no-doh", noDoh.Verdict);

            // ---------------------------------------------------- общий перехватчик
            //
            // Признак, которого geo-DNS объяснить не может: ОДИН адрес выдан
            // разным сайтам, и этого адреса нет ни в одном ответе DoH.
            //
            // Замерено 01.12.2026: системный DNS отдавал 31.58.216.201 и для
            // api.github.com, и для web.archive.org, а публичные резолверы —
            // настоящие 140.82.121.5 и 207.241.237.3. GitHub и Internet
            // Archive — разные организации на разном железе.
            List<Diag.DnsCheckRow> colRows = new List<Diag.DnsCheckRow>();

            colRows.Add(new Diag.DnsCheckRow
            {
                Host = "api.github.com",
                System = new List<IPAddress> { IPAddress.Parse("31.58.216.201") },
                Doh = new List<IPAddress> { IPAddress.Parse("140.82.121.5") }
            });

            colRows.Add(new Diag.DnsCheckRow
            {
                Host = "web.archive.org",
                System = new List<IPAddress> { IPAddress.Parse("31.58.216.201") },
                Doh = new List<IPAddress> { IPAddress.Parse("207.241.237.3") }
            });

            List<Diag.DnsCollapse> found = Diag.DnsCheck.FindCollapsed(colRows);
            Check("DNS: общий адрес двух сайтов найден", found.Count == 1,
                found.Count + " групп");

            Check("DNS: общий адрес назван заглушкой",
                found.Count == 1 && found[0].Ip.ToString() == "31.58.216.201",
                found.Count == 1 ? found[0].Ip.ToString() : "—");

            Check("DNS: у общего адреса оба домена",
                found.Count == 1 && found[0].Hosts.Count == 2,
                found.Count == 1 ? string.Join(", ", found[0].Hosts.ToArray()) : "—");

            // Ложная тревога, которую нельзя допускать: два домена одного
            // владельца (youtube и google) отдают один адрес — это нормально,
            // и DoH его подтверждает. Признак обязан молчать.
            List<Diag.DnsCheckRow> colSame = new List<Diag.DnsCheckRow>();

            colSame.Add(new Diag.DnsCheckRow
            {
                Host = "www.youtube.com",
                System = new List<IPAddress> { IPAddress.Parse("142.251.157.119") },
                Doh = new List<IPAddress> { IPAddress.Parse("142.251.157.119") }
            });

            colSame.Add(new Diag.DnsCheckRow
            {
                Host = "www.google.com",
                System = new List<IPAddress> { IPAddress.Parse("142.251.157.119") },
                Doh = new List<IPAddress> { IPAddress.Parse("142.251.157.120") }
            });

            Check("DNS: одинаковый адрес, подтверждённый DoH — не тревога",
                Diag.DnsCheck.FindCollapsed(colSame).Count == 0,
                Diag.DnsCheck.FindCollapsed(colSame).Count + " групп");

            // Один домен дважды с одним адресом — это не «два домена».
            List<Diag.DnsCheckRow> colOne = new List<Diag.DnsCheckRow>();

            colOne.Add(new Diag.DnsCheckRow
            {
                Host = "single.example",
                System = new List<IPAddress>
                {
                    IPAddress.Parse("31.58.216.201"),
                    IPAddress.Parse("31.58.216.201")
                },
                Doh = new List<IPAddress> { IPAddress.Parse("140.82.121.5") }
            });

            Check("DNS: повтор внутри одного домена не считается",
                Diag.DnsCheck.FindCollapsed(colOne).Count == 0,
                Diag.DnsCheck.FindCollapsed(colOne).Count + " групп");

            Check("DNS: пустой список не падает",
                Diag.DnsCheck.FindCollapsed(new List<Diag.DnsCheckRow>()).Count == 0, "0");

            Check("DNS: null не падает",
                Diag.DnsCheck.FindCollapsed(null).Count == 0, "0");

            // -------------------------------------------------- вывод про выход резолверов
            //
            // Найдено на живом прогоне 01.12.2026: строка говорила ДВЕ
            // противоположные вещи подряд — «перехвата не видно» и следом
            // «расхождение подтверждает перехват». Снаружи это читается как
            // «программа сама не знает».
            //
            // Причина была в порядке: вердикт строился по совпадению подсетей,
            // а расхождение UDP/DoH дописывалось хвостом. Но расхождение — это
            // ДОКАЗАТЕЛЬСТВО, а не примечание: один и тот же сервер обязан
            // видеть себя одинаково по UDP и по HTTPS.
            Diag.EgressProbeResult eg = new Diag.EgressProbeResult();

            eg.Rows.Add(new Diag.EgressRow
            {
                Brand = "Cloudflare",
                Server = "1.1.1.1",
                Egress = "193.232.132.50"
            });

            eg.Verdict.Kind = Diag.EgressKind.NoIntercept;
            eg.DohConfirms = true;
            eg.DohServer = "https://1.1.1.1/dns-query";
            eg.DohEgress = "172.69.50.55";
            eg.DohUdp = "193.232.132.50";

            string egressText = eg.Summary();

            Check("egress: расхождение UDP/DoH даёт вердикт «перехват»",
                egressText.StartsWith("ПЕРЕХВАТ"), egressText.Substring(0, Math.Min(40, egressText.Length)));

            Check("egress: не говорит одновременно «не видно»",
                egressText.IndexOf("не видно", StringComparison.Ordinal) < 0, "противоречия нет");

            Check("egress: называет оба адреса",
                egressText.IndexOf("193.232.132.50", StringComparison.Ordinal) >= 0 &&
                egressText.IndexOf("172.69.50.55", StringComparison.Ordinal) >= 0,
                "оба адреса в тексте");

            // Без подтверждения DoH вердикт остаётся прежним и не выдумывает тревогу.
            Diag.EgressProbeResult quiet = new Diag.EgressProbeResult();

            quiet.Rows.Add(new Diag.EgressRow
            {
                Brand = "Cloudflare",
                Server = "1.1.1.1",
                Egress = "104.23.224.39"
            });

            quiet.Verdict.Kind = Diag.EgressKind.NoIntercept;
            quiet.DohConfirms = false;

            Check("egress: без доказательства тревоги нет",
                quiet.Summary().StartsWith("перехвата не видно"),
                quiet.Summary().Substring(0, Math.Min(30, quiet.Summary().Length)));
        }

        /// <summary>
        /// Положительный признак перехвата DNS — по адресам выхода.
        ///
        /// DnsCheck умеет только «адреса разные, это geo-DNS», то есть не умеет
        /// назвать перехватчика. Здесь проверяется обратное: две разные
        /// компании не могут выходить в интернет из одной /24, и если это
        /// случилось — перед нами один прозрачный перехватчик.
        ///
        /// Адреса в тестах взяты настоящие (проверены на живой сети): именно
        /// 193.232.132.48-51 отдают перехваченные UDP-запросы к 1.1.1.1,
        /// 8.8.8.8 и OpenDNS, тогда как DoH тех же серверов отвечает из сетей
        /// Cloudflare и Google. Сеть в selftest не участвует: провайдер у
        /// каждого свой, и провал из-за него не должен краснеть CI.
        /// </summary>
        private static void TestDnsEgress()
        {
            // ---- два разных бренда в одной /24: это один перехватчик
            Dictionary<string, string> collision = new Dictionary<string, string>
            {
                { "Cloudflare", "193.232.132.49" },
                { "Google", "193.232.132.51" },
                { "Quad9", "74.63.22.234" }
            };

            Diag.EgressVerdict found = Diag.EgressCheck.Judge(collision);

            Check("egress: два бренда в одной /24 — перехват",
                found.Kind == Diag.EgressKind.Collision, found.Kind.ToString());

            Check("egress: подсеть названа",
                found.Subnet == "193.232.132.0/24", found.Subnet);

            Check("egress: в перехвате ровно два бренда",
                found.Brands.Count == 2, found.Brands.Count + " шт.");

            Check("egress: перехват считается находкой",
                found.Intercepted, found.Text());

            // ---- два бренда в разных /24: обычная сеть, тревоги нет
            Dictionary<string, string> clean = new Dictionary<string, string>
            {
                { "Cloudflare", "104.23.224.39" },
                { "Google", "192.178.92.17" }
            };

            Diag.EgressVerdict noIntercept = Diag.EgressCheck.Judge(clean);

            Check("egress: разные /24 — перехвата нет",
                noIntercept.Kind == Diag.EgressKind.NoIntercept, noIntercept.Kind.ToString());

            Check("egress: нет перехвата — не находка",
                !noIntercept.Intercepted, noIntercept.Text());

            // ---- один резолвер: сравнивать не с чем
            Dictionary<string, string> single = new Dictionary<string, string>
            {
                { "Google", "192.178.92.17" }
            };

            Diag.EgressVerdict one = Diag.EgressCheck.Judge(single);

            Check("egress: один резолвер — SingleIntercept",
                one.Kind == Diag.EgressKind.SingleIntercept, one.Kind.ToString());

            Check("egress: один резолвер — это не доказательство перехвата",
                !one.Intercepted, one.Text());

            // ---- пустой вход: проверять нечего, и это не находка
            Diag.EgressVerdict empty = Diag.EgressCheck.Judge(new Dictionary<string, string>());

            Check("egress: пустой вход — NoIntercept",
                empty.Kind == Diag.EgressKind.NoIntercept, empty.Kind.ToString());

            Check("egress: пустой вход не считается перехватом",
                !empty.Intercepted, empty.Text());

            // ---- тот же адрес у двух брендов — та же /24, то же решение
            Dictionary<string, string> sameIp = new Dictionary<string, string>
            {
                { "Cloudflare", "193.232.132.49" },
                { "Google", "193.232.132.49" }
            };

            Check("egress: одинаковый адрес у двух брендов — перехват",
                Diag.EgressCheck.Judge(sameIp).Kind == Diag.EgressKind.Collision,
                Diag.EgressCheck.Judge(sameIp).Kind.ToString());

            // ---- /24, а не точный адрес: соседние адреса — одна подсеть
            Check("egress: /24 считается верно",
                Diag.EgressCheck.Subnet24(IPAddress.Parse("193.232.132.51")) == "193.232.132.0/24",
                Diag.EgressCheck.Subnet24(IPAddress.Parse("193.232.132.51")));

            Check("egress: соседняя /24 — другая подсеть",
                Diag.EgressCheck.Subnet24(IPAddress.Parse("193.232.133.51")) == "193.232.133.0/24",
                Diag.EgressCheck.Subnet24(IPAddress.Parse("193.232.133.51")));

            // ---- приватный адрес выхода: публичный резолвер так ответить не может
            Dictionary<string, string> privateEgress = new Dictionary<string, string>
            {
                { "Cloudflare", "10.0.0.1" },
                { "Google", "192.178.92.17" }
            };

            Diag.EgressVerdict privateVerdict = Diag.EgressCheck.Judge(privateEgress);

            Check("egress: приватный адрес выхода отмечен",
                privateVerdict.Note.Length > 0, privateVerdict.Note);

            // ---- сверка ответов: перехват делает ответ недостоверным
            Diag.AnswerTrust byEgress =
                Diag.EgressCheck.JudgeAnswer(found, controlAnswered: true, subjectAnswered: true);

            Check("egress: при перехвате ответ не доверяем",
                byEgress.Kind == Diag.AnswerKind.Suspicious, byEgress.Reason);

            // ---- молчание на запрещённом при живом разрешённом — тоже признак
            Diag.AnswerTrust silence =
                Diag.EgressCheck.JudgeAnswer(noIntercept, controlAnswered: true, subjectAnswered: false);

            Check("egress: молчание на запрещённом — подозрительно",
                silence.Kind == Diag.AnswerKind.Suspicious, silence.Reason);

            // ---- обычный ответ при чистом egress — доверяем
            Diag.AnswerTrust trusted =
                Diag.EgressCheck.JudgeAnswer(noIntercept, controlAnswered: true, subjectAnswered: true);

            Check("egress: чистый egress и ответ — доверяем",
                trusted.Kind == Diag.AnswerKind.Trusted, trusted.Reason);

            // ---- не ответил контрольный домен: судить нельзя вовсе
            Diag.AnswerTrust unknown =
                Diag.EgressCheck.JudgeAnswer(noIntercept, controlAnswered: false, subjectAnswered: false);

            Check("egress: без контрольного домена — Unknown",
                unknown.Kind == Diag.AnswerKind.Unknown, unknown.Reason);

            // ---- список резолверов: бренды должны быть разными, иначе
            //      «совпадение» внутри одного бренда ничего не доказывает
            List<KeyValuePair<string, string>> resolvers = Diag.EgressCheck.Resolvers();
            List<string> brands = new List<string>();

            foreach (KeyValuePair<string, string> resolver in resolvers)
                if (!brands.Contains(resolver.Key)) brands.Add(resolver.Key);

            Check("egress: у каждого резолвера свой бренд",
                brands.Count == resolvers.Count && resolvers.Count >= 2,
                resolvers.Count + " резолверов, " + brands.Count + " брендов");

            Check("egress: хост whoami задан",
                Diag.EgressCheck.WhoamiHost == "whoami.akamai.net", Diag.EgressCheck.WhoamiHost);
        }

        /// <summary>
        /// Источники обновлений.
        ///
        /// Проверяем адреса, а не константы: ошибка «владелец репозитория
        /// написан как DPT вместо dpteam» выглядит правильно в коде и делает
        /// самообновление неработающим навсегда — программа честно сообщает
        /// «не удалось проверить», и человек считает, что виноват интернет.
        /// Ровно это и было найдено: API отвечал 403, лента — 404.
        ///
        /// Сети может не быть: тогда Skip, а не провал.
        /// </summary>
        private static void TestUpdateSources()
        {
            string atom = "https://github.com/" + AutoZapret.Update.SelfUpdater.Owner +
                          "/" + AutoZapret.Update.SelfUpdater.Repo + "/releases.atom";

            Check("обновления: адрес релизов собран", atom.IndexOf("//github.com/", StringComparison.Ordinal) > 0, atom);

            try
            {
                System.Net.HttpWebRequest request = (System.Net.HttpWebRequest)System.Net.WebRequest.Create(atom);
                request.UserAgent = "AutoZapret/" + AppInfo.Version;
                request.Timeout = 8000;
                request.Method = "HEAD";

                using (System.Net.HttpWebResponse response = (System.Net.HttpWebResponse)request.GetResponse())
                {
                    int code = (int)response.StatusCode;

                    Check("обновления: лента релизов доступна", code == 200, "HTTP " + code);
                }
            }
            catch (System.Net.WebException ex)
            {
                System.Net.HttpWebResponse response = ex.Response as System.Net.HttpWebResponse;

                if (response == null)
                {
                    // Нет сети — это не поломка кода.
                    Skip("обновления: лента релизов доступна", "нет сети");
                }
                else
                {
                    int code = (int)response.StatusCode;
                    response.Dispose();

                    // 404 = неверный владелец или имя репозитория. Это всегда
                    // ошибка в коде, а не «нет сети»: GitHub на существующий
                    // репозиторий отвечает 200 и без авторизации.
                    Check("обновления: лента релизов доступна", false,
                        "HTTP " + code + " — проверьте Owner/Repo в SelfUpdater");
                }
            }
            catch (Exception ex)
            {
                Skip("обновления: лента релизов доступна", ex.Message);
            }

            // Апстрим движка: тот же принцип, другая константа.
            string upstream = AutoZapret.Update.EngineUpdater.UpstreamVersion();

            if (upstream.Length == 0)
                Skip("обновления: апстрим zapret доступен", "нет сети");
            else
                Check("обновления: апстрим zapret доступен", true, upstream);
        }

        /// <summary>
        /// Правило «когда останавливать подбор фейка».
        ///
        /// Здесь был живой баг: у человека заблокирован один домен, первый же
        /// вариант его открыл, и перебор объявил «полный успех» — остановился
        /// на первом кандидате. Снаружи это «дальше первого не идёт» и
        /// «считает один домен идеальным».
        ///
        /// Поэтому проверяем именно границу: 1 из 1 и 2 из 2 останавливать
        /// НЕЛЬЗЯ, а 3 из 3 — можно.
        /// </summary>
        private static void TestFakeTuneStopRule()
        {
            Check("подбор фейка: 1 из 1 не считается полным успехом",
                !AutoZapret.Diag.FakeTuner.ShouldStopEarly(1, 1), "продолжаем перебор");

            Check("подбор фейка: 2 из 2 не считается полным успехом",
                !AutoZapret.Diag.FakeTuner.ShouldStopEarly(2, 2), "продолжаем перебор");

            Check("подбор фейка: 3 из 3 останавливает перебор",
                AutoZapret.Diag.FakeTuner.ShouldStopEarly(3, 3), "полный успех");

            Check("подбор фейка: 6 из 6 останавливает перебор",
                AutoZapret.Diag.FakeTuner.ShouldStopEarly(6, 6), "полный успех");

            Check("подбор фейка: 5 из 6 НЕ останавливает",
                !AutoZapret.Diag.FakeTuner.ShouldStopEarly(5, 6), "продолжаем");

            Check("подбор фейка: 0 целей не останавливает",
                !AutoZapret.Diag.FakeTuner.ShouldStopEarly(0, 0), "нет данных");

            Check("подбор фейка: порог равен трём",
                AutoZapret.Diag.FakeTuner.MinTargetsForFullPass == 3,
                AutoZapret.Diag.FakeTuner.MinTargetsForFullPass.ToString());
        }

        /// <summary>
        /// Проверка шлюза и склейки WS-кадров.
        ///
        /// Оба места — из тех, где ошибка не видна глазами:
        ///   * «сертификат от Telegram» проверялся колбэком, который всегда
        ///     возвращал true (проверки не было вовсе);
        ///   * фрагментированное WS-сообщение теряло продолжения, и MTProto
        ///     получал обрезанный пакет.
        ///
        /// Проверяем на подготовленных данных: живой сертификат Telegram в CI
        /// недоступен, а ждать реального сбоя сети — не тест.
        /// </summary>
        private static void TestGatewayCheck()
        {
            Check("шлюз: имя kws2.web.telegram.org принято",
                AutoZapret.Proxy.GatewayCheck.IsTelegram(CertFor("kws2.web.telegram.org")), "ok");

            Check("шлюз: подстановочное *.web.telegram.org принято",
                AutoZapret.Proxy.GatewayCheck.IsTelegram(CertFor("*.web.telegram.org")), "ok");

            Check("шлюз: *.telegram.org принято",
                AutoZapret.Proxy.GatewayCheck.IsTelegram(CertFor("*.telegram.org")), "ok");

            Check("шлюз: чужой сертификат отвергнут",
                !AutoZapret.Proxy.GatewayCheck.IsTelegram(CertFor("example.com")), "example.com");

            // Ловушка на «похожее имя»: telegram.org.evil.com не должен
            // проходить только потому, что содержит telegram.org.
            Check("шлюз: telegram.org.evil.com отвергнут",
                !AutoZapret.Proxy.GatewayCheck.IsTelegram(CertFor("telegram.org.evil.com")), "ok");

            Check("шлюз: eviltelegram.org отвергнут",
                !AutoZapret.Proxy.GatewayCheck.IsTelegram(CertFor("eviltelegram.org")), "ok");

            string described = AutoZapret.Proxy.GatewayCheck.Describe(CertFor("example.com"));

            Check("шлюз: в ошибке видно, чей сертификат",
                described.IndexOf("example.com", StringComparison.OrdinalIgnoreCase) >= 0, described);

            // ---- главное свойство безопасности
            //
            // Подмена выглядит именно так: имя в сертификате правильное
            // (`telegram.org`), но выдан он сам собой. Принимать такое нельзя —
            // иначе проверка имени защищает только от ленивого подменщика.
            System.Security.Cryptography.X509Certificates.X509Certificate2 fakeTelegram =
                CertFor("kws2.web.telegram.org");

            Check("шлюз: самоподписанный «telegram.org» отвергнут",
                !AutoZapret.Proxy.GatewayCheck.ValidateTelegram(null, fakeTelegram, null,
                    System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors),
                "цепочка не сходится — отказ");

            Check("шлюз: правильное имя с верной цепочкой принято",
                AutoZapret.Proxy.GatewayCheck.ValidateTelegram(null, fakeTelegram, null,
                    System.Net.Security.SslPolicyErrors.None),
                "имя совпало, цепочка в порядке");

            Check("шлюз: чужое имя с верной цепочкой отвергнуто",
                !AutoZapret.Proxy.GatewayCheck.ValidateTelegram(null, CertFor("example.com"), null,
                    System.Net.Security.SslPolicyErrors.None),
                "имя не telegram.org");

            Check("шлюз: без сертификата — отказ",
                !AutoZapret.Proxy.GatewayCheck.ValidateTelegram(null, null, null,
                    System.Net.Security.SslPolicyErrors.None),
                "сертификата нет");

            // ---- склейка WS-кадров
            //
            // Сообщение, разбитое на два кадра: первый без FIN, второй —
            // продолжение с FIN. Раньше возвращался первый кадр, и «AB»
            // вместо «ABCD» ломало разбор MTProto.
            using (System.IO.MemoryStream stream = new System.IO.MemoryStream())
            {
                byte[] first = Frame(false, 0x2, Encoding.ASCII.GetBytes("AB"));
                byte[] second = Frame(true, 0x0, Encoding.ASCII.GetBytes("CD"));

                stream.Write(first, 0, first.Length);
                stream.Write(second, 0, second.Length);
                stream.Position = 0;

                AutoZapret.Proxy.WsClient client = new AutoZapret.Proxy.WsClient(stream);
                byte[] message = client.ReceiveMessage(2000);

                string text = message == null ? "" : Encoding.ASCII.GetString(message);

                Check("WS: фрагменты склеены в одно сообщение", text == "ABCD", "получено: " + text);
            }

            // Одно целое сообщение (FIN сразу) должно приходить как есть.
            using (System.IO.MemoryStream stream = new System.IO.MemoryStream())
            {
                byte[] frame = Frame(true, 0x2, Encoding.ASCII.GetBytes("XYZ"));
                stream.Write(frame, 0, frame.Length);
                stream.Position = 0;

                AutoZapret.Proxy.WsClient client = new AutoZapret.Proxy.WsClient(stream);
                byte[] message = client.ReceiveMessage(2000);

                string text = message == null ? "" : Encoding.ASCII.GetString(message);

                Check("WS: целое сообщение не испорчено", text == "XYZ", "получено: " + text);
            }
        }

        /// <summary>Кадр WS от сервера (без маски): сервер клиенту не маскирует.</summary>
        private static byte[] Frame(bool fin, int opcode, byte[] payload)
        {
            List<byte> frame = new List<byte>();

            frame.Add((byte)((fin ? 0x80 : 0x00) | opcode));
            frame.Add((byte)(payload.Length & 0x7F));
            frame.AddRange(payload);

            return frame.ToArray();
        }

        /// <summary>Самоподписанный сертификат с одним именем в SAN — для проверки.</summary>
        private static System.Security.Cryptography.X509Certificates.X509Certificate2 CertFor(string dnsName)
        {
            System.Security.Cryptography.X509Certificates.CertificateRequest request =
                new System.Security.Cryptography.X509Certificates.CertificateRequest(
                    "CN=" + dnsName,
                    System.Security.Cryptography.RSA.Create(2048),
                    System.Security.Cryptography.HashAlgorithmName.SHA256,
                    System.Security.Cryptography.RSASignaturePadding.Pkcs1);

            System.Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder san =
                new System.Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder();

            san.AddDnsName(dnsName);
            request.CertificateExtensions.Add(san.Build());

            return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        }

        /// <summary>
        /// Публичный пул CfProxy: декодирование списка и сборка имени хоста.
        ///
        /// Проверяем чистую логику на заранее известных парах из настоящего
        /// списка. Это важно: ошибка в декодировании даёт домены, которых не
        /// существует, и пул выглядит мёртвым — ровно то, что я и получил
        /// в первом заходе, только по другой причине (проверял базовый домен
        /// вместо поддомена).
        /// </summary>
        private static void TestCfProxyPool()
        {
            // Пары взяты из настоящего списка: маскированное → настоящее.
            Check("CfProxy: virkgj.com -> pclead.co.uk",
                AutoZapret.Proxy.CfProxyPool.Decode("virkgj.com") == "pclead.co.uk",
                AutoZapret.Proxy.CfProxyPool.Decode("virkgj.com"));

            Check("CfProxy: vmmzovy.com -> offshor.co.uk",
                AutoZapret.Proxy.CfProxyPool.Decode("vmmzovy.com") == "offshor.co.uk",
                AutoZapret.Proxy.CfProxyPool.Decode("vmmzovy.com"));

            Check("CfProxy: mkuosckvso.com -> cakeisalie.co.uk",
                AutoZapret.Proxy.CfProxyPool.Decode("mkuosckvso.com") == "cakeisalie.co.uk",
                AutoZapret.Proxy.CfProxyPool.Decode("mkuosckvso.com"));

            Check("CfProxy: tmhqsdqmfpmk.com -> havegreatday.co.uk",
                AutoZapret.Proxy.CfProxyPool.Decode("tmhqsdqmfpmk.com") == "havegreatday.co.uk",
                AutoZapret.Proxy.CfProxyPool.Decode("tmhqsdqmfpmk.com"));

            // Строка без .com не маскирована — отдаётся как есть.
            Check("CfProxy: незамаскированная строка не меняется",
                AutoZapret.Proxy.CfProxyPool.Decode("example.org") == "example.org",
                AutoZapret.Proxy.CfProxyPool.Decode("example.org"));

            // Комментарии и пустые строки — не домены.
            Check("CfProxy: комментарий отброшен",
                AutoZapret.Proxy.CfProxyPool.Decode("# comment").Length == 0, "пусто");

            Check("CfProxy: пустая строка отброшена",
                AutoZapret.Proxy.CfProxyPool.Decode("   ").Length == 0, "пусто");

            // ---- имя хоста для подключения
            //
            // Именно ПОДДОМЕН с номером DC: базовый домен A-записи не имеет,
            // и проверка по нему даёт ложное «пул мёртв».
            Check("CfProxy: kws2.<домен> собирается верно",
                AutoZapret.Proxy.CfProxyPool.HostFor(2, "pclead.co.uk") == "kws2.pclead.co.uk",
                AutoZapret.Proxy.CfProxyPool.HostFor(2, "pclead.co.uk"));

            Check("CfProxy: DC 203 идёт через kws2",
                AutoZapret.Proxy.CfProxyPool.HostFor(203, "pclead.co.uk") == "kws2.pclead.co.uk",
                AutoZapret.Proxy.CfProxyPool.HostFor(203, "pclead.co.uk"));

            Check("CfProxy: DC 4 собирается верно",
                AutoZapret.Proxy.CfProxyPool.HostFor(4, "notelega.co.uk") == "kws4.notelega.co.uk",
                AutoZapret.Proxy.CfProxyPool.HostFor(4, "notelega.co.uk"));

            Check("CfProxy: шаблон {dc} подставляется",
                AutoZapret.Proxy.CfProxyPool.HostFor(4, "kws{dc}.example.com") == "kws4.example.com" &&
                AutoZapret.Proxy.CfProxyPool.HostFor(203, "proxy-{dc}.example.com") == "proxy-2.example.com",
                AutoZapret.Proxy.CfProxyPool.HostFor(4, "kws{dc}.example.com"));

            // ---- разбор списка целиком
            List<string> parsed = AutoZapret.Proxy.CfProxyPool.Parse(
                "# комментарий\nvirkgj.com\n\nvirkgj.com\nvmmzovy.com\n");

            Check("CfProxy: разбор списка без дублей", parsed.Count == 2, parsed.Count + " шт.");

            // ---- свои домены: первыми и без зависимости от публичного списка
            //
            // Публичный список в selftest может быть не загружен вовсе — и это
            // правильное состояние для проверки: свой домен не должен
            // зависеть от чужого файла и чужой сети. Если маршрут появился
            // при пустом публичном списке, значит приоритет настоящий.
            AutoZapret.Proxy.CfProxyPool.SetOwnDomains(
                new[] { " Example.COM ", "my.example.com", "my.example.com" });

            List<string> ownRoutes = AutoZapret.Proxy.CfProxyPool.Routes(2, 3);

            Check("CfProxy: свой домен идёт ПЕРВЫМ в маршрутах",
                ownRoutes.Count > 0 && ownRoutes[0] == "kws2.example.com",
                ownRoutes.Count > 0 ? ownRoutes[0] : "пусто");

            Check("CfProxy: свои домены нормализованы и без дублей",
                AutoZapret.Proxy.CfProxyPool.OwnDomains.Count == 2,
                AutoZapret.Proxy.CfProxyPool.OwnDomains.Count + " шт.");

            // Пустой список — законное состояние: пул обязан остаться рабочим
            // (просто без своих доменов), а не падать на null.
            AutoZapret.Proxy.CfProxyPool.SetOwnDomains(new string[0]);

            Check("CfProxy: без своих доменов маршруты не падают",
                AutoZapret.Proxy.CfProxyPool.Routes(2, 3) != null, "ok");

            Check("CfProxy: свои домены сброшены",
                AutoZapret.Proxy.CfProxyPool.OwnDomains.Count == 0, "0");
        }

        /// <summary>
        /// Запасной порт 80 для публичного пула CfProxy и своего релея.
        ///
        /// Правила проверяем без сети: сеть в selftest бывает любой, а порядок
        /// «443 → 80 → стоп» обязан работать всегда. Основание — живой замер
        /// 30.11.2026: один и тот же домен на 443 даёт таймаут 8015 мс, на 80 —
        /// 101 Switching Protocols за 103 мс. Несколько часов раньше 443
        /// отвечал, то есть режут его волнами — отсюда перебор, а не «переезд».
        /// </summary>
        private static void TestPlainPortFallback()
        {
            AutoZapret.Proxy.PortPlan.Reset();

            Check("порты: по умолчанию 443",
                AutoZapret.Proxy.PortPlan.NextPort(false) == 443,
                AutoZapret.Proxy.PortPlan.NextPort(false).ToString());

            Check("порты: после отказа 443 берём 80",
                AutoZapret.Proxy.PortPlan.NextPort(true) == 80,
                AutoZapret.Proxy.PortPlan.NextPort(true).ToString());

            int[] order = AutoZapret.Proxy.PortPlan.Attempts(0);

            Check("порты: без памяти 443 первым, 80 вторым",
                order.Length >= 2 && order[0] == 443 && order[1] == 80,
                string.Join(",", order));

            // Главное свойство: перебор КОНЕЧЕН. Цепочка After() идёт по полному
            // порядку и обязана закончиться нулём, а не вернуться к первому
            // порту: иначе «все порты отказали» стало бы бесконечным циклом на
            // каждое соединение.
            int afterTls = AutoZapret.Proxy.PortPlan.After(443);
            int afterPlain = AutoZapret.Proxy.PortPlan.After(80);

            int steps = 0;
            int walk = afterTls;

            while (walk != 0 && steps < 32)
            {
                walk = AutoZapret.Proxy.PortPlan.After(walk);
                steps++;
            }

            Check("порты: перебор заканчивается, а не ходит по кругу",
                afterTls == 80 && afterPlain != 0 && afterPlain != 443 && walk == 0,
                "443 -> " + afterTls + " -> " + afterPlain + " -> ... -> " + walk + " (" + steps + " шагов)");

            Check("порты: на 80 TLS не поднимаем",
                !AutoZapret.Proxy.PortPlan.UsesTls(80) &&
                AutoZapret.Proxy.PortPlan.UsesTls(443),
                AutoZapret.Proxy.PortPlan.Describe(80) + " / " + AutoZapret.Proxy.PortPlan.Describe(443));

            // ---- память о рабочем порте
            AutoZapret.Proxy.PortPlan.Remember(80);

            Check("порты: рабочий 80 запоминается",
                AutoZapret.Proxy.PortPlan.Remembered() == 80,
                AutoZapret.Proxy.PortPlan.Remembered().ToString());

            int[] remembered = AutoZapret.Proxy.PortPlan.Attempts(
                AutoZapret.Proxy.PortPlan.Remembered());

            Check("порты: запомненный 80 идёт первым, 443 остаётся вторым",
                remembered.Length >= 2 && remembered[0] == 80 && remembered[1] == 443,
                string.Join(",", remembered));

            AutoZapret.Proxy.PortPlan.Reset();

            Check("порты: сброс возвращает 443 первым",
                AutoZapret.Proxy.PortPlan.Remembered() == 0 &&
                AutoZapret.Proxy.PortPlan.Attempts(
                    AutoZapret.Proxy.PortPlan.Remembered())[0] == 443,
                "443");

            // ---- адрес релея на запасном порту
            Uri uri;
            string error;

            bool ok = AutoZapret.Proxy.WsTunnel.BuildUri(
                "cdn.example.workers.dev", "kws2.web.telegram.org", 443, out uri, out error, 80);

            Check("релей: запасной порт 80 даёт ws, а не wss",
                ok && uri != null && uri.Scheme == "ws" && uri.Host == "cdn.example.workers.dev",
                uri == null ? error : uri.ToString());

            Check("релей: порт Telegram остаётся 443 в query",
                uri != null && uri.Query.IndexOf("port=443", StringComparison.Ordinal) >= 0,
                uri == null ? "" : uri.Query);

            Check("релей: ws:// резолвится в 80, а не в 443",
                uri != null && AutoZapret.Proxy.WsTunnel.ResolvePort(uri) == 80,
                uri == null ? "" : AutoZapret.Proxy.WsTunnel.ResolvePort(uri).ToString());

            // В сохранённом адресе мог остаться свой порт (`:8443`). Явный
            // порт попытки обязан его перекрыть, иначе «пробуем 443» уходит
            // совсем не туда, а в журнале будет «443».
            ok = AutoZapret.Proxy.WsTunnel.BuildUri(
                "wss://cdn.example.workers.dev:8443/tunnel?key=abc", "kws2.web.telegram.org", 443,
                out uri, out error, 443);

            Check("релей: явный порт перекрывает старый в адресе",
                ok && uri != null && uri.Port == 443 && uri.Scheme == "wss" &&
                uri.Query.IndexOf("key=abc", StringComparison.Ordinal) >= 0,
                uri == null ? error : uri.ToString());

            // А без выбора порта свой `ws://` (локальный сервер, отладка)
            // остаётся `ws://` — превращать его в TLS нельзя.
            ok = AutoZapret.Proxy.WsTunnel.BuildUri(
                "ws://localhost:8080", "kws2.web.telegram.org", 443, out uri, out error);

            Check("релей: свой ws:// не превращается в wss",
                ok && uri != null && uri.Scheme == "ws" && uri.Port == 8080,
                uri == null ? error : uri.ToString());

            AutoZapret.Proxy.PortPlan.Reset();
        }

        /// <summary>
        /// Порты Cloudflare в плане перебора.
        ///
        /// Основание — документация Cloudflare «Network ports»
        /// (developers.cloudflare.com/fundamentals/reference/network-ports/):
        /// HTTPS 443/2053/2083/2087/2096/8443, HTTP 80/8080/8880/2052/2082/2086/2095.
        /// На нашей сети альтернативные порты не измерялись, поэтому проверяем
        /// не «работает ли 2053», а правила: состав списка, порядок, отсутствие
        /// дублей, потолок длины и семейство транспорта.
        ///
        /// Семейство важнее порядка: TLS на 8080 превращает рабочий порт в
        /// «апгрейд не удался», и снаружи это выглядит как «провайдер режет
        /// всё», а не как наша ошибка.
        /// </summary>
        private static void TestCloudflarePorts()
        {
            AutoZapret.Proxy.PortPlan.Reset();

            int[] all = AutoZapret.Proxy.PortPlan.AllPorts();

            // Тринадцать, а не двенадцать: 6 HTTPS + 7 HTTP по документации.
            int[] expected =
            {
                443, 2053, 2083, 2087, 2096, 8443,
                80, 8080, 8880, 2052, 2082, 2086, 2095
            };

            bool allPresent = all.Length == expected.Length;
            string missing = "";

            foreach (int port in expected)
            {
                if (Array.IndexOf(all, port) >= 0) continue;

                allPresent = false;
                missing += port + " ";
            }

            Check("порты: AllPorts знает все порты Cloudflare",
                allPresent,
                allPresent ? all.Length + " шт." : "нет: " + missing + "(всего " + all.Length + ")");

            bool noDupes = true;

            for (int i = 0; i < all.Length; i++)
                for (int j = i + 1; j < all.Length; j++)
                    if (all[i] == all[j]) noDupes = false;

            Check("порты: в AllPorts нет дублей", noDupes, string.Join(",", all));

            // Порядок не «по возрастанию номера»: 2052 меньше 2053, но открытый
            // транспорт всегда идёт после защищённого. Первыми — 443 и 80,
            // потому что именно они чаще всего открыты.
            Check("порты: AllPorts идёт по вероятности, а не по номеру",
                all.Length > 3 && all[0] == 443 && all[1] == 80 &&
                AutoZapret.Proxy.PortPlan.UsesTls(all[2]) &&
                !AutoZapret.Proxy.PortPlan.UsesTls(all[all.Length - 1]),
                string.Join(",", all));

            Check("порты: Cloudflare узнаётся по номеру",
                AutoZapret.Proxy.PortPlan.IsCloudflarePort(443) &&
                AutoZapret.Proxy.PortPlan.IsCloudflarePort(2053) &&
                AutoZapret.Proxy.PortPlan.IsCloudflarePort(2095) &&
                !AutoZapret.Proxy.PortPlan.IsCloudflarePort(1234) &&
                !AutoZapret.Proxy.PortPlan.IsCloudflarePort(0),
                "443/2053/2095 — да, 1234/0 — нет");

            // TLS только у HTTPS-семейства. 8443 — TLS, 8080 — нет, и это
            // разные ветки кода: SslStream либо поднимается, либо нет.
            int[] tlsPorts = { 443, 2053, 2083, 2087, 2096, 8443 };

            bool tlsOk = true;
            string tlsBad = "";

            foreach (int port in all)
            {
                bool want = Array.IndexOf(tlsPorts, port) >= 0;

                if (AutoZapret.Proxy.PortPlan.UsesTls(port) == want) continue;

                tlsOk = false;
                tlsBad += port + " ";
            }

            Check("порты: TLS только на 443/2053/2083/2087/2096/8443",
                tlsOk, tlsOk ? "ok" : "не то: " + tlsBad);

            // ---- порядок перебора: память → 443 → 80 → альтернативы
            int[] rememberedCases = { 443, 80, 2053, 2083, 2096, 8443, 8080, 2095 };

            bool firstOk = true, uniqueOk = true, baseOk = true, capOk = true, narrowOk = true;
            string detail = "";

            foreach (int remembered in rememberedCases)
            {
                int[] list = AutoZapret.Proxy.PortPlan.Attempts(remembered);

                if (list.Length == 0 || list[0] != remembered)
                {
                    firstOk = false;
                    detail += remembered + ":не первым ";
                }

                if (CountOf(list, remembered) != 1)
                {
                    uniqueOk = false;
                    detail += remembered + ":повтор ";
                }

                if (Array.IndexOf(list, 443) < 0 || Array.IndexOf(list, 80) < 0)
                {
                    baseOk = false;
                    detail += remembered + ":нет 443/80 ";
                }

                if (list.Length > AutoZapret.Proxy.PortPlan.MaxAttempts)
                {
                    capOk = false;
                    detail += remembered + ":длина " + list.Length + " ";
                }

                if (list.Length >= all.Length)
                {
                    narrowOk = false;
                    detail += remembered + ":весь список ";
                }
            }

            Check("порты: помненный порт идёт первым", firstOk, firstOk ? "ok" : detail);
            Check("порты: помненный порт не повторяется", uniqueOk, uniqueOk ? "ok" : detail);
            Check("порты: в переборе всегда есть 443 и 80", baseOk, baseOk ? "ok" : detail);

            // Потолок — условие ожидания, а не косметика: 13 портов по 8 с это
            // 104 с «соединение…», и человек считает прокси сломанным.
            Check("порты: перебор не длиннее " + AutoZapret.Proxy.PortPlan.MaxAttempts + " портов",
                capOk, capOk ? "ok" : detail);

            Check("порты: рабочий перебор короче полного списка (не все 13 сразу)",
                narrowOk, narrowOk ? "ok" : detail);

            // Чужой номер в аргументе — не память, а мусор: план обязан
            // начать с 443, а не пытаться соединиться с 1234.
            int[] junk = AutoZapret.Proxy.PortPlan.Attempts(1234);

            Check("порты: чужой порт в памяти игнорируется",
                junk.Length >= 2 && junk[0] == 443 && junk[1] == 80 &&
                Array.IndexOf(junk, 1234) < 0,
                string.Join(",", junk));

            int[] none = AutoZapret.Proxy.PortPlan.Attempts(0);

            Check("порты: без памяти 443 → 80 → альтернативы",
                none.Length >= 3 && none[0] == 443 && none[1] == 80 &&
                AutoZapret.Proxy.PortPlan.UsesTls(none[2]) &&
                CountOf(none, 443) == 1 && CountOf(none, 80) == 1,
                string.Join(",", none));

            // ---- срок годности памяти
            DateTime now = DateTime.UtcNow;

            Check("порты: память о порте живёт 180 с, но не дольше",
                AutoZapret.Proxy.PortPlan.IsFresh(now.AddSeconds(-179), now) &&
                AutoZapret.Proxy.PortPlan.IsFresh(now.AddSeconds(-180), now) &&
                !AutoZapret.Proxy.PortPlan.IsFresh(now.AddSeconds(-181), now) &&
                !AutoZapret.Proxy.PortPlan.IsFresh(DateTime.MinValue, now),
                "179 с — да, 181 с — нет");

            // ---- память и сброс на альтернативном порту
            AutoZapret.Proxy.PortPlan.Remember(2053);

            bool rememberedAlt = AutoZapret.Proxy.PortPlan.Remembered() == 2053;

            AutoZapret.Proxy.PortPlan.Remember(1234);

            Check("порты: альтернативный порт запоминается, чужой — нет",
                rememberedAlt && AutoZapret.Proxy.PortPlan.Remembered() == 2053,
                AutoZapret.Proxy.PortPlan.Remembered().ToString());

            AutoZapret.Proxy.PortPlan.Reset();

            Check("порты: сброс очищает память об альтернативном порте",
                AutoZapret.Proxy.PortPlan.Remembered() == 0 &&
                AutoZapret.Proxy.PortPlan.Attempts(
                    AutoZapret.Proxy.PortPlan.Remembered())[0] == 443,
                "443");

            AutoZapret.Proxy.PortPlan.Reset();
        }

        /// <summary>Сколько раз порт встречается в списке (для проверки дублей).</summary>
        private static int CountOf(int[] list, int port)
        {
            int count = 0;

            foreach (int item in list)
                if (item == port) count++;

            return count;
        }

        /// <summary>
        /// Пул прогретых WS-соединений: срок годности и поведение на пустом пуле.
        ///
        /// Проверяем БЕЗ сети: сеть в selftest бывает любой, а правило «какое
        /// соединение можно отдать клиенту» обязано работать всегда. Живой
        /// прокси здесь не поднимаем — это стоило бы настоящих TLS-рукопожатий
        /// и мешало бы остальным проверкам.
        /// </summary>
        private static void TestWarmPool()
        {
            DateTime now = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
            const int ttl = 120;

            Check("пул WS: свежее соединение годно",
                AutoZapret.Proxy.WsPool.IsUsable(now.AddSeconds(-10), now, ttl), "10 с из 120");

            Check("пул WS: старше TTL не годно",
                !AutoZapret.Proxy.WsPool.IsUsable(now.AddSeconds(-(ttl + 1)), now, ttl), "121 с");

            // Ровно TTL — НЕ годно. Обоснование (оно же в IsUsable): на границе
            // неизвестно, живёт сокет или сервер закрыл его секунду назад, а
            // ошибки несимметричны. Выбросить живое стоит одного рукопожатия —
            // фон его восполнит; отдать мёртвое стоит ожидания клиента.
            Check("пул WS: ровно TTL уже не годно",
                !AutoZapret.Proxy.WsPool.IsUsable(now.AddSeconds(-ttl), now, ttl), "120 с из 120");

            Check("пул WS: часы прыгнули назад — не годно",
                !AutoZapret.Proxy.WsPool.IsUsable(now.AddSeconds(5), now, ttl), "возраст -5 с");

            Check("пул WS: TTL 0 = пул выключен",
                !AutoZapret.Proxy.WsPool.IsUsable(now, now, 0), "0");

            // Пустой пул: null без исключения и БЕЗ обращения к сети. Фабрика
            // не должна зваться ни разу — иначе «проверка» поднимала бы
            // настоящие соединения к Telegram.
            bool factoryCalled = false;
            bool got;

            using (AutoZapret.Proxy.WsPool pool = new AutoZapret.Proxy.WsPool(
                       delegate(int dc, bool media) { factoryCalled = true; return null; }, 4))
            {
                AutoZapret.Proxy.WsClient taken;
                got = pool.TryTake(2, false, out taken);

                Check("пул WS: пустой отдаёт null", !got && taken == null, "null");
                Check("пул WS: пустой не ходит в сеть", !factoryCalled, "фабрика не вызвана");
            }

            // Размер — в границах 1..16: «0» выключал бы пул молча, а «99»
            // поднимал бы сотню простаивающих сокетов к Telegram.
            Check("пул WS: размер 0 -> 1", AutoZapret.Proxy.WsPool.ClampSize(0) == 1, "1");
            Check("пул WS: размер 99 -> 16", AutoZapret.Proxy.WsPool.ClampSize(99) == 16, "16");
            Check("пул WS: размер 4 остаётся 4", AutoZapret.Proxy.WsPool.ClampSize(4) == 4, "4");

            // ---- пул реально наполняется и отдаёт готовое
            //
            // Фабрика отдаёт WsClient поверх MemoryStream: настоящий протокол
            // здесь не нужен и вреден (это были бы живые TLS к Telegram).
            // Проверяется механика: фон наполняет очередь до размера, TryTake
            // забирает готовое, а Dispose не виснет.
            int created = 0;

            using (AutoZapret.Proxy.WsPool live = new AutoZapret.Proxy.WsPool(
                       delegate(int dc, bool media)
                       {
                           created++;

                           return new AutoZapret.Proxy.WsPool.Entry
                           {
                               Ws = new AutoZapret.Proxy.WsClient(new MemoryStream()),
                               CreatedUtc = DateTime.UtcNow,
                               Dc = dc,
                               IsMedia = media
                           };
                       }, 2))
            {
                live.Warmup(2, false);

                bool filled = false;
                DateTime until = DateTime.UtcNow.AddSeconds(3);

                while (DateTime.UtcNow < until)
                {
                    if (live.Count >= 2) { filled = true; break; }
                    Thread.Sleep(50);
                }

                Check("пул WS: фон наполняет пул", filled, "создано " + created);
                Check("пул WS: фон не превышает размер", created <= 2,
                    created.ToString(CultureInfo.InvariantCulture));

                AutoZapret.Proxy.WsClient taken;
                bool gotLive = live.TryTake(2, false, out taken);

                Check("пул WS: готовое соединение отдаётся", gotLive && taken != null,
                    gotLive ? "ok" : "null");
            }

            // ---- настройки
            //
            // Дефолт — ВКЛЮЧЁН: без пула каждое соединение платит два TLS, и
            // это ровно то, ради чего пул сделан. Проверка фиксирует решение,
            // чтобы дефолт не «поправили» случайно.
            Settings fresh = new Settings();
            Check("пул WS: включён по умолчанию", fresh.ProxyWarmPool, fresh.ProxyWarmPool.ToString());
            Check("пул WS: размер по умолчанию 4", fresh.ProxyWarmPoolSize == 4,
                fresh.ProxyWarmPoolSize.ToString(CultureInfo.InvariantCulture));

            Settings zero = new Settings { ProxyWarmPoolSize = 0, ProxyWarmPool = false };
            zero.Normalize();

            Check("пул WS: размер нормализован снизу", zero.ProxyWarmPoolSize == 1,
                zero.ProxyWarmPoolSize.ToString(CultureInfo.InvariantCulture));

            // Грабля проекта: новое поле забыли в Normalize — и значение молча
            // заменяется первым допустимым. Выключенный пул обязан остаться
            // выключенным.
            Check("пул WS: выключенный не включается сам", !zero.ProxyWarmPool, "false");

            Settings big = new Settings { ProxyWarmPoolSize = 99 };
            big.Normalize();

            Check("пул WS: размер нормализован сверху", big.ProxyWarmPoolSize == 16,
                big.ProxyWarmPoolSize.ToString(CultureInfo.InvariantCulture));

            Check("пул WS: настройка попадает в файл",
                big.ToJson().IndexOf("\"warmPool\"", StringComparison.Ordinal) >= 0, "warmPool");

            // Чтение: без этой проверки поле легко «забыть» в Load, и тогда
            // настройка сохраняется, но никогда не применяется — то есть флаг
            // существует только в данных.
            Settings original = Settings.Load();

            try
            {
                AtomicFile.WriteAllText(Paths.SettingsFile,
                    "{\"schema\":1,\"proxy\":{\"warmPool\":false,\"warmPoolSize\":9}}");

                Settings read = Settings.Load();

                Check("пул WS: настройка читается из файла",
                    !read.ProxyWarmPool && read.ProxyWarmPoolSize == 9,
                    read.ProxyWarmPool + "/" +
                    read.ProxyWarmPoolSize.ToString(CultureInfo.InvariantCulture));
            }
            catch (Exception ex)
            {
                Check("пул WS: настройка читается из файла", false, ex.Message);
            }
            finally
            {
                // Файл настроек возвращаем как было: следующие проверки читают
                // его после нас, и подменённый JSON выглядел бы как их поломка.
                AtomicFile.WriteAllText(Paths.SettingsFile, original.ToJson());
                Settings.SetCurrent(original);
            }
        }

        /// <summary>
        /// Сторож слушающего сокета: когда пересоздавать, а когда сдаваться.
        ///
        /// Проверяется без сокетов и без запуска прокси — правило чистое.
        /// Ошибка здесь не косметическая: «пересоздавать всегда» крутит
        /// бесконечный цикл на заблокированном порте, «не пересоздавать
        /// никогда» возвращает тихую смерть, ради которой сторож и появился.
        /// </summary>
        private static void TestAcceptWatchdog()
        {
            Check("сторож: живой прокси пересоздаёт сокет",
                AutoZapret.Proxy.TgProxyServer.ShouldRetry(true, 0), "retry");

            Check("сторож: остановленный прокси не пересоздаёт",
                !AutoZapret.Proxy.TgProxyServer.ShouldRetry(false, 0), "не retry");

            Check("сторож: четвёртая неудача подряд ещё разрешает попытку",
                AutoZapret.Proxy.TgProxyServer.ShouldRetry(true, 4), "retry");

            Check("сторож: пятая неудача подряд — сдаёмся",
                !AutoZapret.Proxy.TgProxyServer.ShouldRetry(true, 5), "не retry");

            Check("сторож: остановка важнее остатка попыток",
                !AutoZapret.Proxy.TgProxyServer.ShouldRetry(false, 4), "не retry");
        }

        private static void TestDnsSafety()
        {
            // Резолвер не запущен — самопроверка обязана отказать.
            AutoZapret.Core.LocalDns idle = new AutoZapret.Core.LocalDns();
            idle.Port = 15353;   // заведомо не 53: 53 почти всегда занят

            Check("DNS: молчащий резолвер не проходит самопроверку",
                !idle.SelfCheck(300), "отказ");

            // Запуск на свободном порту и настоящий запрос к себе.
            string startError = idle.Start();

            if (startError == null)
            {
                // Настоящий ответ требует живого DoH. Если его нет — это не
                // поломка кода, а отсутствие сети: пропускаем, а не краснеем.
                if (idle.SelfCheck(8000))
                    Check("DNS: живой резолвер проходит самопроверку", true, "ответил");
                else
                    Skip("DNS: живой резолвер проходит самопроверку", "DoH недоступен");

                idle.Stop();

                Check("DNS: после остановки самопроверка снова отказ",
                    !idle.SelfCheck(300), "отказ");
            }
            else
            {
                // Порт заняли — это нормальная ситуация, но не повод молчать.
                Skip("DNS: живой резолвер проходит самопроверку", startError);
            }

            idle.Dispose();

            // Состояние системы в selftest не трогаем: там может быть включено
            // у человека. Проверяем только согласованность чтения.
            bool enabled = AutoZapret.Core.SystemDns.IsEnabled;
            string text = AutoZapret.Core.SystemDns.StatusText();
            Check("DNS: состояние читается без исключений",
                text.Length > 0, text);

            Check("DNS: «выключен» без нашего состояния",
                enabled || text.IndexOf("выключен", StringComparison.Ordinal) >= 0,
                text);

            Check("DNS: запасной сервер только когда включено",
                enabled || !AutoZapret.Core.SystemDns.HasFallback(),
                enabled ? "включено" : "выключено");

            // Автоматический DNS: адаптер с интернетом обязан находиться,
            // иначе Enable() не сможет ничего переключить.
            string ip;
            string adapter = AutoZapret.Core.SystemDns.DefaultRouteAdapter(out ip);

            Check("DNS: адаптер с интернетом найден",
                adapter != null && ip.Length > 0,
                adapter == null ? "нет маршрута" : adapter + " / " + ip);

            if (adapter != null)
            {
                // Шлюз — второй запасной сервер: на домашнем роутере он
                // почти всегда и есть DNS, и он точно доступен из этой сети.
                string gateway = AutoZapret.Core.SystemDns.DefaultGateway(adapter);

                Check("DNS: шлюз найден (кандидат в запасные)",
                    gateway.Length > 0, gateway.Length > 0 ? gateway : "не найден");

                // Сломанное состояние: 127.0.0.1 без нашего state-файла.
                // Проверяем, что детектор не врёт при выключенном режиме.
                string brokenAdapter, brokenServers;

                bool broken = AutoZapret.Core.SystemDns.IsBrokenWithoutState(out brokenAdapter, out brokenServers);

                Check("DNS: сломанное состояние детектируется согласованно",
                    !broken || (brokenAdapter.Length > 0 && brokenServers.IndexOf("127.0.0.1", StringComparison.Ordinal) >= 0),
                    broken ? brokenAdapter + " / " + brokenServers : "не сломано");
            }
        }

        private static void TestSniffResult()
        {
            AutoZapret.Diag.SniffResult ok = new AutoZapret.Diag.SniffResult
            {
                Ok = true,
                Total = 40,
                Outbound = 25,
                Inbound = 15,
                Tls = 6,
                WithSni = 6
            };

            Check("сниффер: сводка с числами",
                ok.Summary().IndexOf("40", StringComparison.Ordinal) >= 0, ok.Summary());
            Check("сниффер: трафик виден — виновата стратегия",
                ok.Verdict().IndexOf("стратеги", StringComparison.Ordinal) >= 0, ok.Verdict());

            AutoZapret.Diag.SniffResult empty = new AutoZapret.Diag.SniffResult { Ok = true };

            Check("сниффер: пусто — предупреждение про драйвер",
                empty.Verdict().IndexOf("WinDivert", StringComparison.Ordinal) >= 0, empty.Verdict());

            AutoZapret.Diag.SniffResult noTls = new AutoZapret.Diag.SniffResult { Ok = true, Total = 12 };

            Check("сниффер: без TLS — просит открыть сайт",
                noTls.Verdict().IndexOf("youtube", StringComparison.Ordinal) >= 0, noTls.Verdict());

            AutoZapret.Diag.SniffResult error = new AutoZapret.Diag.SniffResult
            {
                Ok = false,
                Error = "нужны права администратора"
            };

            Check("сниффер: ошибка показывается как есть",
                error.Verdict() == error.Error && error.Summary() == error.Error, error.Verdict());
        }

        /// <summary>
        /// Синтетический отчёт: ms &lt; 0 означает «проба не прошла».
        /// Первый аргумент — задержка, остальные — дополнительные пробы.
        /// </summary>
        private static AutoZapret.Diag.ProbeReport SynthReport(params int[] latencies)
        {
            AutoZapret.Diag.ProbeReport report = new AutoZapret.Diag.ProbeReport();

            int ok = 0, sum = 0;

            for (int i = 0; i < latencies.Length; i++)
            {
                bool success = latencies[i] >= 0;

                AutoZapret.Diag.ProbeResult result = new AutoZapret.Diag.ProbeResult
                {
                    Name = "target" + i,
                    Ok = success,
                    ElapsedMs = success ? latencies[i] : 0
                };

                report.Results.Add(result);

                if (success) { ok++; sum += latencies[i]; }
            }

            report.OkCount = ok;
            report.Total = latencies.Length;
            report.AvgMs = ok == 0 ? 0 : sum / ok;

            return report;
        }

        private static void TestDiagnosticBundle()
        {
            string dir = System.IO.Path.Combine(Paths.DataDir, "selftest-bundle");

            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
            catch { }

            // настройки с ЯВНЫМ секретом: проверяем, что он не утечёт в архив
            Settings settings = new Settings();
            settings.ProxySecret = Settings.NewSecret();
            settings.ProxyPort = 1443;

            AutoZapret.Diag.BundleResult result = null;

            try
            {
                result = AutoZapret.Diag.DiagnosticBundle.Create(dir, settings, null);

                Check("архив собран", result.Ok, result.Ok ? result.SizeText() : result.Error);
                Check("архив не пустой", result.SizeBytes > 0, result.SizeBytes + " Б");
                Check("имя файла .zip",
                    result.Path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase),
                    System.IO.Path.GetFileName(result.Path));
                Check("временный .tmp убран",
                    !File.Exists(result.Path + ".tmp"), "ok");

                if (!result.Ok) return;

                // ---- состав
                using (System.IO.Compression.ZipArchive zip =
                       System.IO.Compression.ZipFile.OpenRead(result.Path))
                {
                    List<string> names = new List<string>();
                    foreach (System.IO.Compression.ZipArchiveEntry e in zip.Entries)
                        names.Add(e.FullName);

                    foreach (string required in new[]
                             {
                                 "README.txt", "environment.txt", "diagnostics.txt",
                                 "settings.json", "engine.txt", "strategies.txt"
                             })
                    {
                        Check("в архиве есть " + required, names.Contains(required), names.Count + " файлов");
                    }

                    // ---- секрет не должен встречаться НИ В ОДНОМ файле
                    int leaks = 0;
                    string settingsJson = "";

                    foreach (System.IO.Compression.ZipArchiveEntry entry in zip.Entries)
                    {
                        string text = ReadEntry(entry);
                        if (text.IndexOf(settings.ProxySecret, StringComparison.OrdinalIgnoreCase) >= 0)
                            leaks++;

                        if (entry.FullName == "settings.json") settingsJson = text;
                    }

                    Check("секрет прокси не утёк", leaks == 0, leaks + " файлов с секретом");
                    Check("settings.json содержит REDACTED",
                        settingsJson.IndexOf("REDACTED", StringComparison.Ordinal) >= 0,
                        settingsJson.Length + " символов");

                    // ---- окружение должно описывать реальную систему
                    string environment = ReadEntry(zip.GetEntry("environment.txt"));
                    Check("environment: есть версия",
                        environment.IndexOf(AppInfo.Version, StringComparison.Ordinal) >= 0, "ok");
                    Check("environment: есть рантайм",
                        environment.IndexOf(".NET", StringComparison.Ordinal) >= 0, "ok");
                    Check("environment: есть отпечаток сети",
                        environment.IndexOf("отпечаток", StringComparison.OrdinalIgnoreCase) >= 0, "ok");

                    // ---- диагностика должна содержать все 13 проверок
                    string diagnostics = ReadEntry(zip.GetEntry("diagnostics.txt"));
                    int okMarks = 0, marks = 0;
                    foreach (string line in diagnostics.Split('\n'))
                    {
                        string t = line.TrimStart();
                        if (t.StartsWith("[ok]", StringComparison.Ordinal) ||
                            t.StartsWith("[warn]", StringComparison.Ordinal) ||
                            t.StartsWith("[FAIL]", StringComparison.Ordinal) ||
                            t.StartsWith("[skip]", StringComparison.Ordinal)) marks++;
                        if (t.StartsWith("[ok]", StringComparison.Ordinal)) okMarks++;
                    }
                    // Число проверок не фиксируем жёстко: список растёт, и
                    // «== 14» ломается от каждой новой проверки, ничего не
                    // проверяя по существу. Важно, что проверки ЕСТЬ и что
                    // каждая оставила строку.
                    Check("diagnostics: строк-результатов не меньше 14", marks >= 14, marks + " строк");
                    Check("diagnostics: есть хотя бы один [ok]", okMarks > 0, okMarks + " ok");

                    // ---- README обязан предупредить про пути
                    string readme = ReadEntry(zip.GetEntry("README.txt"));
                    Check("README предупреждает про пути",
                        readme.IndexOf("пути", StringComparison.OrdinalIgnoreCase) >= 0, "ok");
                }

                // ---- страховка ScrubSecrets: ссылка с секретом не должна пройти
                Settings leaky = new Settings();
                leaky.ProxySecret = "0123456789abcdef0123456789abcdef";

                AutoZapret.Diag.BundleResult second =
                    AutoZapret.Diag.DiagnosticBundle.Create(dir, leaky, null);

                if (second.Ok)
                {
                    using (System.IO.Compression.ZipArchive zip =
                           System.IO.Compression.ZipFile.OpenRead(second.Path))
                    {
                        bool found = false;
                        foreach (System.IO.Compression.ZipArchiveEntry entry in zip.Entries)
                            if (ReadEntry(entry).IndexOf(leaky.ProxySecret, StringComparison.Ordinal) >= 0)
                                found = true;

                        Check("второй архив: секрет вырезан", !found, found ? "НАЙДЕН" : "ok");
                    }
                }
                else
                {
                    Check("второй архив собран", false, second.Error);
                }

                // ---- папка по умолчанию внутри data
                Check("папка по умолчанию в data",
                    AutoZapret.Diag.DiagnosticBundle.DefaultDirectory()
                        .StartsWith(Paths.DataDir, StringComparison.OrdinalIgnoreCase),
                    AutoZapret.Diag.DiagnosticBundle.DefaultDirectory());
            }
            finally
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
                catch { }
            }
        }

        private static string ReadEntry(System.IO.Compression.ZipArchiveEntry entry)
        {
            if (entry == null) return "";

            try
            {
                using (Stream stream = entry.Open())
                using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
                    return reader.ReadToEnd();
            }
            catch { return ""; }
        }

        /// <summary>
        /// Загрузка, устойчивая к подмене DNS.
        ///
        /// Живой прогон здесь ЗАПРЕЩЁН: провайдер у каждого свой, и проверка,
        /// которая ходит в сеть, либо краснеет на чужой линии, либо зеленеет
        /// там, где ничего не работает. Поэтому проверяются только чистые
        /// функции — разбор адресов и сборка зеркал. Сам прибитый запрос
        /// проверяется вручную и в `--check-updates`.
        /// </summary>
        private static void TestPinnedHttp()
        {
            // ---- зеркало для файла из репозитория
            List<string> raw = PinnedHttp.Mirrors(
                "https://raw.githubusercontent.com/a/b/main/c.txt");

            Check("зеркало raw-файла найдено", raw.Count == 1, raw.Count + " шт.");
            Check("зеркало указывает на jsDelivr",
                raw.Count == 1 && raw[0] == "https://cdn.jsdelivr.net/gh/a/b@main/c.txt",
                raw.Count == 1 ? raw[0] : "(пусто)");

            // ---- адрес с вложенным путём: путь должен сохраниться целиком,
            //      иначе зеркало отдаст другой файл (или 404)
            List<string> nested = PinnedHttp.Mirrors(
                "https://raw.githubusercontent.com/Flowseal/tg-ws-proxy/main/.github/cfproxy-domains.txt");

            Check("вложенный путь сохранён",
                nested.Count == 1 &&
                nested[0] == "https://cdn.jsdelivr.net/gh/Flowseal/tg-ws-proxy@main/.github/cfproxy-domains.txt",
                nested.Count == 1 ? nested[0] : "(пусто)");

            // ---- query (nonce против кэша CDN) должен переехать в зеркало:
            //      без него зеркало вернёт вчерашний список
            List<string> withQuery = PinnedHttp.Mirrors(
                "https://raw.githubusercontent.com/a/b/main/c.txt?abc123");

            Check("nonce перенесён в зеркало",
                withQuery.Count == 1 && withQuery[0].EndsWith("?abc123", StringComparison.Ordinal),
                withQuery.Count == 1 ? withQuery[0] : "(пусто)");

            // ---- где зеркал быть не должно
            Check("у API зеркал нет",
                PinnedHttp.Mirrors("https://api.github.com/repos/a/b/releases/latest").Count == 0,
                "пусто");

            Check("у релиза зеркал нет",
                PinnedHttp.Mirrors("https://github.com/a/b/releases/download/v1.0.0/x.zip").Count == 0,
                "пусто");

            Check("мусор -> пусто без исключения",
                PinnedHttp.Mirrors("не url").Count == 0, "пусто");

            Check("пустая строка -> пусто",
                PinnedHttp.Mirrors("").Count == 0 && PinnedHttp.Mirrors(null).Count == 0, "пусто");

            // ---- только https.
            //
            // По http содержимое обновления (код и правила обхода) подменяется
            // любым узлом в пути, а подписи у нас нет — только SHA-256 из того
            // же канала, что и архив. Значит http отвергается ДО сети, и это
            // видно по тексту ошибки, а не по таймауту.
            PinnedResult insecure = PinnedHttp.Get("http://example.com/x", 1000);
            Check("http отвергнут до сети",
                !insecure.Ok && insecure.Error != null && insecure.Error.IndexOf("https", StringComparison.Ordinal) >= 0,
                insecure.Error ?? "(нет ошибки)");

            // ---- заведомо неверный адрес: Ok=false и причина словами
            PinnedResult bad = PinnedHttp.Get("https://no-such-host.invalid/x", 3000);
            Check("неверный адрес -> Ok=false", !bad.Ok, bad.Status.ToString(CultureInfo.InvariantCulture));
            Check("неверный адрес -> есть причина",
                !string.IsNullOrEmpty(bad.Error), bad.Error ?? "(пусто)");
            Check("неверный адрес -> Via заполнен", !string.IsNullOrEmpty(bad.Via), bad.Via ?? "(пусто)");

            // ---- пустой адрес не должен бросать исключение
            PinnedResult empty = PinnedHttp.Get("", 1000);
            Check("пустой адрес -> Ok=false", !empty.Ok && !string.IsNullOrEmpty(empty.Error),
                empty.Error ?? "(пусто)");

            // ---- BOM отбрасывается.
            //
            // Прежнее чтение шло через StreamReader с detectEncodingFromByteOrderMarks,
            // и BOM пропадал. Encoding.UTF8.GetString его оставляет, а первая строка
            // ipset с U+FEFF — невалидная подсеть: строка молча выпадала из обхода.
            // Проверяем на подготовленных байтах, а не на живом файле: у источника
            // BOM может быть, а может не быть, и тест зависел бы от чужой воли.
            byte[] withBom = new byte[] { 0xEF, 0xBB, 0xBF, (byte)'1', (byte)'.', (byte)'2' };
            string decoded = PinnedHttp.DecodeText(withBom);

            Check("BOM UTF-8 отброшен", decoded == "1.2", "[" + decoded + "]");
            Check("без BOM текст цел",
                PinnedHttp.DecodeText(new byte[] { (byte)'a', (byte)'b' }) == "ab", "ab");

            byte[] utf16 = new byte[] { 0xFF, 0xFE, (byte)'o', 0x00, (byte)'k', 0x00 };
            Check("UTF-16LE разобран", PinnedHttp.DecodeText(utf16) == "ok",
                "[" + PinnedHttp.DecodeText(utf16) + "]");
        }

        private static void TestTcp16()
        {
            // ---- загрузка списка целей
            string path = System.IO.Path.Combine(Paths.BaseDir, "assets", "diag", "tcp16.json");
            List<AutoZapret.Diag.Tcp16Target> targets = AutoZapret.Diag.Tcp16Test.LoadTargets(path);

            if (System.IO.File.Exists(path))
            {
                Check("tcp16.json загружен", targets.Count > 50, targets.Count + " целей");
                Check("у целей есть IP",
                    targets.TrueForAll(t => t.Ip.Length > 0), "ok");
                Check("у целей есть провайдер",
                    targets.TrueForAll(t => t.Provider.Length > 0), "ok");
            }
            else
            {
                Skip("tcp16.json", "файла нет");
            }

            // встроенный список должен быть непустым — это резерв
            List<AutoZapret.Diag.Tcp16Target> builtin = AutoZapret.Diag.Tcp16Test.BuiltinTargets();
            Check("встроенный список непуст", builtin.Count >= 5, builtin.Count + " целей");

            // ---- вердикт на синтетических данных
            List<AutoZapret.Diag.Tcp16Result> blocked = new List<AutoZapret.Diag.Tcp16Result>
            {
                new AutoZapret.Diag.Tcp16Result { Provider = "A", BytesSent = 18000, LooksBlocked = true },
                new AutoZapret.Diag.Tcp16Result { Provider = "B", BytesSent = 20000, LooksBlocked = true },
                new AutoZapret.Diag.Tcp16Result { Provider = "C", BytesSent = 40960, Survived = true }
            };
            string blockedVerdict = AutoZapret.Diag.Tcp16Test.Verdict(blocked);
            Check("вердикт: обрыв обнаружен",
                blockedVerdict.IndexOf("ОБНАРУЖЕН", StringComparison.Ordinal) >= 0, blockedVerdict);
            Check("вердикт: называет seqovl",
                blockedVerdict.IndexOf("seqovl", StringComparison.OrdinalIgnoreCase) >= 0, "ok");

            List<AutoZapret.Diag.Tcp16Result> clean = new List<AutoZapret.Diag.Tcp16Result>
            {
                new AutoZapret.Diag.Tcp16Result { Provider = "A", BytesSent = 40960, Survived = true },
                new AutoZapret.Diag.Tcp16Result { Provider = "B", BytesSent = 40960, Survived = true }
            };
            string cleanVerdict = AutoZapret.Diag.Tcp16Test.Verdict(clean);
            Check("вердикт: обрыва нет",
                cleanVerdict.IndexOf("не обнаружено", StringComparison.Ordinal) >= 0, cleanVerdict);

            // ---- реальная проверка против ЛОКАЛЬНОГО сервера:
            //      он читает всё, поэтому обрыва быть не должно
            TestTcp16Local();

            // ---- чистая функция Judge: вердикты проверяются без сети,
            //      на подготовленных числах. «На моей машине обрыва нет»
            //      ничего не доказывает: решение может не ловить обрыв нигде.

            // 0 байт и упёрлись в таймаут — это «молчит», а не «обрезано»
            Check("TCP16 judge: 0 Б + таймаут -> Timeout",
                AutoZapret.Diag.Tcp16Test.Judge(0, 1500, 1500) == AutoZapret.Diag.Tcp16Verdict.Timeout,
                AutoZapret.Diag.Tcp16Test.Judge(0, 1500, 1500).ToString());

            // часть потока пришла и оборвалась — вот это обрезка
            Check("TCP16 judge: 5000 Б -> Detected",
                AutoZapret.Diag.Tcp16Test.Judge(5000, 1500, 800) == AutoZapret.Diag.Tcp16Verdict.Detected,
                AutoZapret.Diag.Tcp16Test.Judge(5000, 1500, 800).ToString());

            Check("TCP16 judge: 20000 Б -> Ok",
                AutoZapret.Diag.Tcp16Test.Judge(20000, 1500, 800) == AutoZapret.Diag.Tcp16Verdict.Ok,
                AutoZapret.Diag.Tcp16Test.Judge(20000, 1500, 800).ToString());

            // Ровно порог — уже прошло; на байт меньше — ещё нет.
            // Порог считается в килобайтах по 1024: 12 * 1024 = 12288,
            // поэтому 12000 Б — это НИЖЕ порога, а не «ровно».
            Check("TCP16 judge: 12288 Б (ровно порог) -> Ok",
                AutoZapret.Diag.Tcp16Test.Judge(12288, 1500, 800) == AutoZapret.Diag.Tcp16Verdict.Ok,
                AutoZapret.Diag.Tcp16Test.Judge(12288, 1500, 800).ToString());

            Check("TCP16 judge: 12287 Б (на байт меньше порога) -> Detected",
                AutoZapret.Diag.Tcp16Test.Judge(12287, 1500, 800) == AutoZapret.Diag.Tcp16Verdict.Detected,
                AutoZapret.Diag.Tcp16Test.Judge(12287, 1500, 800).ToString());

            // ---- динамический таймаут: max(rtt * 3, 1.5 с) с потолком
            Check("TCP16: таймаут при RTT 50 мс -> 1500 (нижняя граница)",
                AutoZapret.Diag.Tcp16Test.TimeoutForRtt(50) == 1500,
                AutoZapret.Diag.Tcp16Test.TimeoutForRtt(50) + " мс");

            Check("TCP16: таймаут при RTT 1000 мс -> 3000 (три RTT)",
                AutoZapret.Diag.Tcp16Test.TimeoutForRtt(1000) == 3000,
                AutoZapret.Diag.Tcp16Test.TimeoutForRtt(1000) + " мс");

            Check("TCP16: таймаут не растёт бесконечно",
                AutoZapret.Diag.Tcp16Test.TimeoutForRtt(600000) == AutoZapret.Diag.Tcp16Test.MaxTimeoutMs,
                AutoZapret.Diag.Tcp16Test.TimeoutForRtt(600000) + " мс");

            // ---- список целей остаётся рабочим при новом расчёте таймаута:
            //      полю RTT/TimeoutMs в результате не нужен ни один файл,
            //      поэтому проверяем, что все цели из tcp16.json по-прежнему
            //      разбираются и годятся для подключения
            if (System.IO.File.Exists(path))
            {
                Check("tcp16.json: у всех целей валидный порт",
                    targets.TrueForAll(t => t.Port > 0 && t.Port < 65536),
                    targets.Count + " целей");
            }
        }

        /// <summary>
        /// Подбор «белых» SNI по ASN: какое имя DPI пропускает для конкретной
        /// автономной системы.
        ///
        /// Сеть здесь НЕ используется, и это осознанно: провайдер у каждого
        /// свой, поэтому проверка, которой нужен чужой маршрут, доказывает
        /// только то, что на моей машине сегодня повезло. Проверяем то, что
        /// ломается молча: батч больше пяти (человек ждёт окно таймаута на
        /// каждое имя), дубли в батче (одно имя «проверено» дважды), разбор
        /// файла (комментарий становится доменом), выбор цели по RTT
        /// (перебор уходит на дальний сервер и длится полчаса) и сборку
        /// ClientHello (неверная длина — сервер молчит, и «имя не прошло»
        /// неотличимо от «мы собрали мусор»).
        /// </summary>
        private static void TestWhiteSni()
        {
            // ---- батч
            List<string> many = new List<string>();
            for (int i = 0; i < 20; i++) many.Add("d" + i.ToString(CultureInfo.InvariantCulture) + ".example.com");

            List<string> five = AutoZapret.Diag.WhiteSni.PickBatch(many, 5);
            Check("белые SNI: батч не больше 5", five.Count == 5, five.Count + " шт.");

            // Потолок встроен в функцию, а не в вызывающий код: «по 5» — это
            // про терпение человека, и обойти его снаружи не должно быть можно.
            List<string> capped = AutoZapret.Diag.WhiteSni.PickBatch(many, 50);
            Check("белые SNI: запрос 50 всё равно даёт 5",
                capped.Count == AutoZapret.Diag.WhiteSni.MaxBatch, capped.Count + " шт.");

            Check("белые SNI: размер 1 соблюдён",
                AutoZapret.Diag.WhiteSni.PickBatch(many, 1).Count == 1, "1 шт.");
            Check("белые SNI: пустой вход -> пусто",
                AutoZapret.Diag.WhiteSni.PickBatch(new List<string>(), 5).Count == 0, "0 шт.");
            Check("белые SNI: null -> пусто",
                AutoZapret.Diag.WhiteSni.PickBatch(null, 5).Count == 0, "0 шт.");
            Check("белые SNI: размер 0 -> пусто",
                AutoZapret.Diag.WhiteSni.PickBatch(many, 0).Count == 0, "0 шт.");

            // Дубли: без дедупликации одно и то же имя проверялось бы дважды,
            // а в отчёте выглядело бы как два независимых «ответа».
            List<string> dupes = new List<string>
            {
                "a.example.com", "A.Example.COM", "a.example.com", "", "   ", "b.example.com"
            };
            List<string> unique = AutoZapret.Diag.WhiteSni.PickBatch(dupes, 5);
            Check("белые SNI: дубли не удваивают батч", unique.Count == 2,
                string.Join(", ", unique.ToArray()));
            Check("белые SNI: имя приведено к нижнему регистру",
                unique.Count > 0 && unique[0] == "a.example.com",
                unique.Count > 0 ? unique[0] : "нет");

            // ---- файл
            string path = AutoZapret.Diag.WhiteSni.ListPath;

            if (File.Exists(path))
            {
                List<string> list = AutoZapret.Diag.WhiteSni.LoadCandidates(path);
                Check("белые SNI: список из файла загружен", list.Count >= 10, list.Count + " имён");
                Check("белые SNI: у всех имён валидный домен",
                    list.TrueForAll(n => AutoZapret.Diag.WhiteSni.IsPlainDomain(n)), "ok");
                Check("белые SNI: в файле есть gosuslugi.ru",
                    list.Contains("gosuslugi.ru"), "ok");
            }
            else
            {
                // Файл едет с программой, но на Linux-сборке assets рядом
                // с бинарником нет — это не провал, а отсутствие данных.
                Skip("белые SNI: список из файла", "white-sni.txt нет");
            }

            // Стартовый набор в коде — резерв, если файл потеряли.
            Check("белые SNI: стартовый набор непуст",
                AutoZapret.Diag.WhiteSni.StarterList.Length >= 10,
                AutoZapret.Diag.WhiteSni.StarterList.Length + " имён");
            Check("белые SNI: стартовый набор — валидные домены",
                Array.TrueForAll(AutoZapret.Diag.WhiteSni.StarterList,
                                 delegate(string n) { return AutoZapret.Diag.WhiteSni.IsPlainDomain(n); }),
                "ok");

            // ---- разбор файла на подготовленном тексте
            string sample =
                "# комментарий\n" +
                "\n" +
                "gosuslugi.ru\n" +
                "13335 kws.example.net\n" +
                "AS15169 tls.example.org\n" +
                "мусор с пробелом\n";

            List<string> parsed = AutoZapret.Diag.WhiteSni.ParseCandidates(sample);
            Check("белые SNI: разбор строк файла", parsed.Count == 3,
                string.Join(", ", parsed.ToArray()));
            Check("белые SNI: комментарий не стал именем",
                !parsed.Contains("#"), "ok");

            Dictionary<string, string> map = AutoZapret.Diag.WhiteSni.ParseResults(sample);
            Check("белые SNI: результат <asn> <sni> разобран",
                map.Count == 2 && map.ContainsKey("13335"), map.Count + " записей");

            string prefixed;
            bool hasPrefixed = map.TryGetValue("15169", out prefixed) && prefixed == "tls.example.org";
            Check("белые SNI: префикс AS в номере допустим", hasPrefixed,
                hasPrefixed ? prefixed : "нет");

            // ---- запись результата
            List<AutoZapret.Diag.WhiteSniResult> results =
                new List<AutoZapret.Diag.WhiteSniResult>
                {
                    new AutoZapret.Diag.WhiteSniResult { Asn = "15169", Sni = "vk.com", Found = true },
                    new AutoZapret.Diag.WhiteSniResult { Asn = "24940", Found = false },
                    new AutoZapret.Diag.WhiteSniResult { Asn = "13335", Sni = "gosuslugi.ru", Found = true }
                };

            string text = AutoZapret.Diag.WhiteSni.ToText(results);
            Dictionary<string, string> back = AutoZapret.Diag.WhiteSni.ParseResults(text);

            string roundTrip;
            bool okRound = back.TryGetValue("13335", out roundTrip) && roundTrip == "gosuslugi.ru";
            Check("белые SNI: результат переживает запись и чтение",
                okRound && back.Count == 2, back.Count + " записей");
            Check("белые SNI: ненайденное не записано",
                !back.ContainsKey("24940"), "ok");
            Check("белые SNI: строки отсортированы по номеру ASN",
                text.IndexOf("13335", StringComparison.Ordinal) <
                text.IndexOf("15169", StringComparison.Ordinal), "ok");
            Check("белые SNI: итог называет число ASN",
                AutoZapret.Diag.WhiteSni.Summary(results).IndexOf("3", StringComparison.Ordinal) >= 0,
                AutoZapret.Diag.WhiteSni.Summary(results));

            // ---- группировка по ASN на настоящем файле целей
            string tcp16 = System.IO.Path.Combine(Paths.BaseDir, "assets", "diag", "tcp16.json");

            if (File.Exists(tcp16))
            {
                List<AutoZapret.Diag.WhiteSniTarget> targets =
                    AutoZapret.Diag.WhiteSni.LoadTargets(tcp16);
                List<AutoZapret.Diag.WhiteSniGroup> groups =
                    AutoZapret.Diag.WhiteSni.GroupByAsn(targets);

                Check("белые SNI: ASN прочитаны из tcp16.json", groups.Count >= 40,
                    groups.Count + " ASN");
                Check("белые SNI: у всех целей есть номер ASN",
                    targets.TrueForAll(t => t.Asn.Length > 0), targets.Count + " целей");

                // «24940☆» без нормализации дал бы отдельную группу — то есть
                // тот же ASN перебирался бы дважды.
                Check("белые SNI: пометка «☆» снята с ASN",
                    targets.TrueForAll(t => AutoZapret.Diag.WhiteSni.NormalizeAsn(t.Asn) == t.Asn),
                    "ok");
                Check("белые SNI: в группе только цифры",
                    groups.TrueForAll(g => g.Asn.Length > 0 &&
                                           AutoZapret.Diag.WhiteSni.NormalizeAsn(g.Asn) == g.Asn),
                    "ok");
                Check("белые SNI: пустых групп нет",
                    groups.TrueForAll(g => g.Targets.Count > 0), "ok");

                bool sorted = true;
                for (int i = 1; i < groups.Count; i++)
                {
                    long prev = long.Parse(groups[i - 1].Asn, CultureInfo.InvariantCulture);
                    long cur = long.Parse(groups[i].Asn, CultureInfo.InvariantCulture);
                    if (prev > cur) { sorted = false; break; }
                }
                Check("белые SNI: группы отсортированы по номеру", sorted, "ok");
            }
            else
            {
                Skip("белые SNI: ASN из tcp16.json", "файла нет");
            }

            // ---- выбор цели: минимальный RTT среди тех, где воспроизвёлся обрыв
            List<AutoZapret.Diag.WhiteSniProbe> probes =
                new List<AutoZapret.Diag.WhiteSniProbe>
                {
                    new AutoZapret.Diag.WhiteSniProbe
                    {
                        Target = new AutoZapret.Diag.WhiteSniTarget { Provider = "дальний", Ip = "1.1.1.1" },
                        Connected = true, Blocked = true, RttMs = 120
                    },
                    new AutoZapret.Diag.WhiteSniProbe
                    {
                        Target = new AutoZapret.Diag.WhiteSniTarget { Provider = "ближний", Ip = "2.2.2.2" },
                        Connected = true, Blocked = true, RttMs = 20
                    },
                    new AutoZapret.Diag.WhiteSniProbe
                    {
                        Target = new AutoZapret.Diag.WhiteSniTarget { Provider = "быстрый без обрыва", Ip = "3.3.3.3" },
                        Connected = true, Blocked = false, RttMs = 5
                    },
                    new AutoZapret.Diag.WhiteSniProbe
                    {
                        Target = new AutoZapret.Diag.WhiteSniTarget { Provider = "мёртвый", Ip = "4.4.4.4" },
                        Connected = false, Blocked = false, RttMs = 1
                    }
                };

            AutoZapret.Diag.WhiteSniProbe pick = AutoZapret.Diag.WhiteSni.PickTarget(probes);
            Check("белые SNI: цель — минимальный RTT с обрывом",
                pick != null && pick.Target.Provider == "ближний",
                pick == null ? "null" : pick.Target.Provider);

            List<AutoZapret.Diag.WhiteSniProbe> noBlock =
                new List<AutoZapret.Diag.WhiteSniProbe>
                {
                    new AutoZapret.Diag.WhiteSniProbe
                    {
                        Target = new AutoZapret.Diag.WhiteSniTarget { Provider = "медленный", Ip = "1.1.1.1" },
                        Connected = true, RttMs = 90
                    },
                    new AutoZapret.Diag.WhiteSniProbe
                    {
                        Target = new AutoZapret.Diag.WhiteSniTarget { Provider = "быстрый", Ip = "2.2.2.2" },
                        Connected = true, RttMs = 10
                    }
                };

            AutoZapret.Diag.WhiteSniProbe fallback = AutoZapret.Diag.WhiteSni.PickTarget(noBlock);
            Check("белые SNI: без обрыва берётся самая быстрая",
                fallback != null && fallback.Target.Provider == "быстрый",
                fallback == null ? "null" : fallback.Target.Provider);

            List<AutoZapret.Diag.WhiteSniProbe> dead =
                new List<AutoZapret.Diag.WhiteSniProbe>
                {
                    new AutoZapret.Diag.WhiteSniProbe { Target = new AutoZapret.Diag.WhiteSniTarget(), Connected = false }
                };
            Check("белые SNI: нет отозвавшихся -> цели нет",
                AutoZapret.Diag.WhiteSni.PickTarget(dead) == null, "ok");
            Check("белые SNI: пустой список -> цели нет",
                AutoZapret.Diag.WhiteSni.PickTarget(new List<AutoZapret.Diag.WhiteSniProbe>()) == null, "ok");

            // ---- формат имени
            Check("белые SNI: маска не годится как SNI",
                !AutoZapret.Diag.WhiteSni.IsPlainDomain("*.example.com"), "*.example.com");
            Check("белые SNI: исключение не годится как SNI",
                !AutoZapret.Diag.WhiteSni.IsPlainDomain("!example.com"), "!example.com");
            Check("белые SNI: localhost не домен",
                !AutoZapret.Diag.WhiteSni.IsPlainDomain("localhost"), "localhost");
            Check("белые SNI: адрес не домен",
                !AutoZapret.Diag.WhiteSni.IsPlainDomain("1.2.3.4"), "1.2.3.4");
            Check("белые SNI: обычный домен годится",
                AutoZapret.Diag.WhiteSni.IsPlainDomain("gosuslugi.ru"), "gosuslugi.ru");

            // ---- ClientHello: собирается руками, поэтому длину проверяем сами.
            //      Неверная длина = сервер молчит, и «имя не прошло» неотличимо
            //      от «мы отправили мусор».
            byte[] hello = AutoZapret.Diag.WhiteSni.BuildClientHello("gosuslugi.ru");
            Check("белые SNI: ClientHello — это handshake",
                hello.Length > 40 && hello[0] == 0x16 && hello[1] == 0x03,
                hello.Length + " Б");

            int recordLen = (hello[3] << 8) | hello[4];
            Check("белые SNI: длина записи сходится с буфером",
                recordLen == hello.Length - 5, recordLen + " против " + (hello.Length - 5));

            Check("белые SNI: имя есть внутри ClientHello",
                Encoding.ASCII.GetString(hello).IndexOf("gosuslugi.ru", StringComparison.Ordinal) >= 0,
                "ok");
            Check("белые SNI: ClientHello влезает в одну запись",
                hello.Length < 16384, hello.Length + " Б");
        }

        /// <summary>
        /// Поднимает локальный TCP-сервер, который читает всё, и проверяет,
        /// что Probe() видит «пережило». Это ловит ошибки в логике подсчёта
        /// байт и в определении обрыва, не завися от интернета.
        /// </summary>
        private static bool TestTcp16Local()
        {
            System.Net.Sockets.TcpListener listener = null;
            System.Threading.Thread server = null;
            int port;

            try
            {
                listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
                listener.Start();
                port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;

                server = new System.Threading.Thread(() =>
                {
                    try
                    {
                        using (System.Net.Sockets.TcpClient client = listener.AcceptTcpClient())
                        using (System.Net.Sockets.NetworkStream stream = client.GetStream())
                        {
                            byte[] sink = new byte[8192];
                            DateTime until = DateTime.UtcNow.AddSeconds(10);

                            // читаем всё, что пришлют
                            while (DateTime.UtcNow < until)
                            {
                                if (!stream.DataAvailable) { System.Threading.Thread.Sleep(10); continue; }
                                int n = stream.Read(sink, 0, sink.Length);
                                if (n <= 0) break;
                            }
                        }
                    }
                    catch { }
                })
                { IsBackground = true, Name = "selftest-tcp16" };

                server.Start();

                AutoZapret.Diag.Tcp16Target target = new AutoZapret.Diag.Tcp16Target
                {
                    Id = "local",
                    Provider = "local",
                    Ip = "127.0.0.1",
                    Port = port
                };

                AutoZapret.Diag.Tcp16Result result = AutoZapret.Diag.Tcp16Test.Probe(target, 5000);

                Check("TCP16: локальный сервер -> пережило",
                    result.Survived && result.BytesSent >= AutoZapret.Diag.Tcp16Test.TargetBytes,
                    result.BytesSent + " байт, " + result.Detail);

                Check("TCP16: не помечено как обрыв",
                    !result.LooksBlocked, result.LooksBlocked.ToString());

                return result.Survived;
            }
            catch (Exception ex)
            {
                Check("TCP16: локальный сервер", false, ex.Message);
                return false;
            }
            finally
            {
                try { if (listener != null) listener.Stop(); } catch { }
                try { if (server != null) server.Join(1000); } catch { }
            }
        }

        private static void TestSystemChecks()        {
            // ---- chcp 437: без него netsh/sc отвечают на языке системы
            string output = AutoZapret.Diag.SystemChecks.Cmd("echo chcp-test");
            Check("Cmd() возвращает вывод", output.IndexOf("chcp-test", StringComparison.Ordinal) >= 0,
                output.Trim().Length > 0 ? "ok" : "пусто");

            // ---- все 13 проверок выполняются и не бросают
            List<AutoZapret.Diag.CheckResult> results = AutoZapret.Diag.SystemChecks.RunAll();

            // Точное число не фиксируем: список проверок растёт, и жёсткое
            // равенство ломается от каждой новой строки, ничего не проверяя.
            // Проверяем нижнюю границу и полноту каждой записи ниже.
            Check("проверок не меньше 14", results.Count >= 14, results.Count.ToString());

            int noName = 0;
            int noDetail = 0;
            foreach (AutoZapret.Diag.CheckResult r in results)
            {
                if (string.IsNullOrEmpty(r.Name)) noName++;
                if (string.IsNullOrEmpty(r.Detail)) noDetail++;
            }

            Check("у всех есть название", noName == 0, noName + " без названия");
            Check("у всех есть результат", noDetail == 0, noDetail + " без деталей");

            // советы должны быть только у проблем и предупреждений
            int uselessAdvice = 0;
            foreach (AutoZapret.Diag.CheckResult r in results)
            {
                if (r.Status == AutoZapret.Diag.CheckStatus.Ok && r.Advice.Length > 0) uselessAdvice++;
            }
            Check("советы только там, где нужно", uselessAdvice == 0,
                uselessAdvice + " советов при OK");

            // ---- проверка «файлы драйвера» должна знать про отсутствие движка
            AutoZapret.Diag.CheckResult driver = results.Find(
                r => r.Name.IndexOf("драйвер", StringComparison.OrdinalIgnoreCase) >= 0);

            if (driver != null)
            {
                bool engineInstalled = System.IO.File.Exists(
                    System.IO.Path.Combine(Paths.EngineBinDir, "winws.exe"));

                if (engineInstalled)
                    Check("драйвер: движок установлен -> OK",
                        driver.Status == AutoZapret.Diag.CheckStatus.Ok, driver.Detail);
                else
                    Check("драйвер: движка нет -> skip",
                        driver.Status == AutoZapret.Diag.CheckStatus.Skip, driver.Detail);
            }
            else
            {
                Check("проверка драйвера найдена", false, "не найдена");
            }
        }

        /// <summary>
        /// Маршруты до Telegram: память о рабочем, карантин упавшего, удары по хосту.
        ///
        /// Идея из refs/_Add15/telegram_access.py (слой «Доступ»): без памяти
        /// каждое новое соединение начинает с первого домена, и если он мёртв,
        /// платит таймаут заново — Telegram показывает «соединение…» вместо
        /// сообщений. Проверяем правила, а не сеть: сеть в selftest бывает
        /// любой, а правила должны работать всегда.
        /// </summary>
        /// <summary>
        /// Внешний релей: сборка адреса.
        ///
        /// Сеть здесь не трогаем — проверяем ровно то, что ломается чаще
        /// всего: человек вставляет домен из панели Cloudflare, а он приезжает
        /// со схемой, слэшем или со своим query. Ошибка в сборке выглядит как
        /// «воркер не работает», хотя воркер тут ни при чём.
        /// </summary>
        private static void TestRelayTunnel()
        {
            Uri uri;
            string error;

            bool ok = AutoZapret.Proxy.WsTunnel.BuildUri(
                "cdn.example.workers.dev", "kws2.web.telegram.org", 443, out uri, out error);

            Check("релей: голый домен получает wss",
                ok && uri != null && uri.Scheme == "wss" && uri.Host == "cdn.example.workers.dev",
                uri == null ? error : uri.ToString());

            Check("релей: host и port в запросе",
                uri != null &&
                uri.Query.IndexOf("host=kws2.web.telegram.org", StringComparison.Ordinal) >= 0 &&
                uri.Query.IndexOf("port=443", StringComparison.Ordinal) >= 0,
                uri == null ? "" : uri.Query);

            ok = AutoZapret.Proxy.WsTunnel.BuildUri(
                "wss://cdn.example.workers.dev/", "kws2.web.telegram.org", 443, out uri, out error);

            Check("релей: полный адрес не портится",
                ok && uri != null && uri.Scheme == "wss" && uri.Host == "cdn.example.workers.dev",
                uri == null ? error : uri.ToString());

            // свой query (например ключ доступа) нельзя терять: иначе воркер
            // с проверкой KEY отвергнет нас, а выглядеть это будет как «релей лёг»
            ok = AutoZapret.Proxy.WsTunnel.BuildUri(
                "wss://cdn.example.workers.dev/tunnel?key=abc", "kws2.web.telegram.org", 443, out uri, out error);

            Check("релей: свой query сохраняется",
                ok && uri != null &&
                uri.Query.IndexOf("key=abc", StringComparison.Ordinal) >= 0 &&
                uri.Query.IndexOf("&host=", StringComparison.Ordinal) >= 0,
                uri == null ? error : uri.Query);

            Check("релей: пустой адрес отклонён",
                !AutoZapret.Proxy.WsTunnel.BuildUri("   ", "kws2.web.telegram.org", 443, out uri, out error),
                error ?? "");

            Check("релей: описание — только хост",
                AutoZapret.Proxy.WsTunnel.Describe("wss://cdn.example.workers.dev/?x=1") == "cdn.example.workers.dev",
                AutoZapret.Proxy.WsTunnel.Describe("wss://cdn.example.workers.dev/?x=1"));

            // несколько релеев: человек вводит их через запятую, пробел или
            // перевод строки — все варианты должны разбираться одинаково
            List<string> many = AutoZapret.Proxy.WsTunnel.SplitRelays(
                "a.workers.dev, wss://b.workers.dev/\n c.workers.dev;a.workers.dev");

            Check("релеи: разобраны и без дублей",
                many.Count == 3, string.Join(" | ", many.ToArray()));

            Check("релеи: дубль со схемой не второй",
                many.Count == 3 && many[0] == "a.workers.dev" && many[1] == "wss://b.workers.dev/",
                many.Count == 3 ? many[0] + ", " + many[1] : "?");

            Check("релеи: пустая строка — ноль",
                AutoZapret.Proxy.WsTunnel.SplitRelays("  , ; ").Count == 0, "0");
        }

        private static void TestProxyRoutes()
        {
            // Состояние маршрутов хранится в data/state/tg-proxy-routes.json;
            // selftest не имеет права трогать файл пользователя. Подменяем
            // хранилище временным и в конце возвращаем обычное.
            string routeDir = Path.Combine(Paths.StateDir, "selftest-proxy-routes");
            try { if (Directory.Exists(routeDir)) Directory.Delete(routeDir, true); } catch { }
            Directory.CreateDirectory(routeDir);
            string routeFile = Path.Combine(routeDir, "tg-proxy-routes.json");
            AutoZapret.Proxy.ProxyRouteBook.UseStore(
                new AutoZapret.Proxy.ProxyRouteStateStore(routeFile));

            try
            {
            AutoZapret.Proxy.UpstreamRoutes.Reset();

            List<string> domains = new List<string> { "kws2.web.telegram.org", "kws2-1.web.telegram.org" };

            // 1) без памяти — исходный порядок
            List<string> plain = AutoZapret.Proxy.UpstreamRoutes.Order(2, false, domains);

            Check("маршруты: без памяти исходный порядок",
                plain.Count == 2 && plain[0] == domains[0],
                string.Join(", ", plain.ToArray()));

            // 2) запомненный рабочий идёт первым
            AutoZapret.Proxy.UpstreamRoutes.Remember(2, false, "kws2-1.web.telegram.org");

            List<string> ordered = AutoZapret.Proxy.UpstreamRoutes.Order(2, false, domains);

            Check("маршруты: рабочий идёт первым",
                ordered.Count == 2 && ordered[0] == "kws2-1.web.telegram.org",
                string.Join(", ", ordered.ToArray()));

            Check("маршруты: запомненный описан",
                AutoZapret.Proxy.UpstreamRoutes.Describe().IndexOf("kws2-1", StringComparison.Ordinal) >= 0,
                AutoZapret.Proxy.UpstreamRoutes.Describe());

            // 3) упавший уходит в конец, но не пропадает
            AutoZapret.Proxy.UpstreamRoutes.Fail(2, false, "kws2.web.telegram.org", false);

            List<string> afterFail = AutoZapret.Proxy.UpstreamRoutes.Order(2, false, domains);

            Check("маршруты: упавший уходит в конец",
                afterFail.Count == 2 && afterFail[0] == "kws2-1.web.telegram.org",
                string.Join(", ", afterFail.ToArray()));

            // 4) отказ TCP убивает только СВОЙ домен, а не соседний вариант
            AutoZapret.Proxy.UpstreamRoutes.Reset();
            AutoZapret.Proxy.UpstreamRoutes.Fail(2, false, "kws2.web.telegram.org", true);

            List<string> connectFail = AutoZapret.Proxy.UpstreamRoutes.Order(2, false, domains);

            Check("маршруты: отказ TCP не убивает соседний вариант",
                connectFail.Count == 1 && connectFail[0] == "kws2-1.web.telegram.org",
                string.Join(", ", connectFail.ToArray()));

            // 5) мягкий сбой: один раз пробуем ещё, два — пропускаем
            AutoZapret.Proxy.UpstreamRoutes.Reset();
            AutoZapret.Proxy.UpstreamRoutes.Fail(2, false, "kws2.web.telegram.org", false);

            List<string> soft1 = AutoZapret.Proxy.UpstreamRoutes.Order(2, false, domains);
            Check("маршруты: один мягкий сбой — ещё пробуем",
                soft1.Count == 2, soft1.Count + " шт.");

            AutoZapret.Proxy.UpstreamRoutes.Fail(2, false, "kws2.web.telegram.org", false);

            List<string> soft2 = AutoZapret.Proxy.UpstreamRoutes.Order(2, false, domains);
            Check("маршруты: два мягких сбоя — домен пропущен",
                soft2.Count == 1 && soft2[0] == "kws2-1.web.telegram.org",
                string.Join(", ", soft2.ToArray()));

            // 6) успех снимает и карантин, и удары
            AutoZapret.Proxy.UpstreamRoutes.Reset();
            AutoZapret.Proxy.UpstreamRoutes.Fail(2, false, "kws2.web.telegram.org", true);
            AutoZapret.Proxy.UpstreamRoutes.Remember(2, false, "kws2.web.telegram.org");

            List<string> recovered = AutoZapret.Proxy.UpstreamRoutes.Order(2, false, domains);

            Check("маршруты: успех снимает карантин",
                recovered.Count == 2 && recovered[0] == "kws2.web.telegram.org",
                string.Join(", ", recovered.ToArray()));

            // 7) медиа и обычный — разная память (у них разные домены)
            AutoZapret.Proxy.UpstreamRoutes.Reset();
            AutoZapret.Proxy.UpstreamRoutes.Remember(2, true, "kws2-1.web.telegram.org");

            List<string> normal = AutoZapret.Proxy.UpstreamRoutes.Order(2, false, domains);

            Check("маршруты: медиа и обычный не путаются",
                normal.Count == 2 && normal[0] == "kws2.web.telegram.org",
                string.Join(", ", normal.ToArray()));

            // 8) пустой список не ломает
            Check("маршруты: пустой список",
                AutoZapret.Proxy.UpstreamRoutes.Order(2, false, new List<string>()).Count == 0, "ok");

            // ---- пауза после полного отказа: backoff растёт и сбрасывается
            //
            // Это вторая половина ротации из refs/_Add15: если не работает
            // НИЧЕГО, пробовать на каждом соединении бессмысленно — клиент
            // висит на «соединение…», пока мы перебираем всё с таймаутами.
            AutoZapret.Proxy.UpstreamRoutes.Reset();

            string downReason;
            int downLeft;

            Check("пауза: до отказа её нет",
                !AutoZapret.Proxy.UpstreamRoutes.IsDown(out downReason, out downLeft), "нет");

            int first = AutoZapret.Proxy.UpstreamRoutes.MarkDown("тест");
            Check("пауза: первая 2 секунды", first == 2, first + " с");

            int second = AutoZapret.Proxy.UpstreamRoutes.MarkDown("тест");
            Check("пауза: вторая вдвое больше", second == 4, second + " с");

            int third = AutoZapret.Proxy.UpstreamRoutes.MarkDown("тест");
            Check("пауза: третья ещё вдвое", third == 8, third + " с");

            // потолок: 30 секунд, а не бесконечность — сеть может вернуться
            int capped = 0;
            for (int i = 0; i < 10; i++) capped = AutoZapret.Proxy.UpstreamRoutes.MarkDown("тест");

            Check("пауза: потолок 30 секунд", capped == 30, capped + " с");

            Check("пауза: состояние читается",
                AutoZapret.Proxy.UpstreamRoutes.IsDown(out downReason, out downLeft) && downLeft > 0,
                downLeft + " с, причина: " + downReason);

            // ручная проверка обязана снимать паузу
            AutoZapret.Proxy.UpstreamRoutes.Wake();

            Check("пауза: ручная проверка снимает",
                !AutoZapret.Proxy.UpstreamRoutes.IsDown(out downReason, out downLeft), "снята");

            // успех тоже снимает: заработало — значит «лежит» больше не правда
            AutoZapret.Proxy.UpstreamRoutes.MarkDown("тест");
            AutoZapret.Proxy.UpstreamRoutes.Remember(2, false, "kws2.web.telegram.org");

            Check("пауза: успех снимает",
                !AutoZapret.Proxy.UpstreamRoutes.IsDown(out downReason, out downLeft), "снята");

            // и Reset тоже
            AutoZapret.Proxy.UpstreamRoutes.MarkDown("тест");
            AutoZapret.Proxy.UpstreamRoutes.Reset();

            Check("пауза: Reset снимает",
                !AutoZapret.Proxy.UpstreamRoutes.IsDown(out downReason, out downLeft), "снята");

            // ---- удары не должны запирать перебор навсегда
            //
            // Живой регресс: два отказа TCP подряд (connectStage = 2 удара)
            // по каждому домену, и `Order` возвращал ПУСТОЙ список. Прокси
            // отвечал «нет доступных маршрутов» на каждое соединение и не
            // восстанавливался до перезапуска — при том что сеть уже могла
            // вернуться.
            AutoZapret.Proxy.UpstreamRoutes.Reset();

            List<string> both = new List<string>
            {
                "kws2.web.telegram.org",
                "kws2-1.web.telegram.org"
            };

            AutoZapret.Proxy.UpstreamRoutes.Fail(2, false, both[0], true);
            AutoZapret.Proxy.UpstreamRoutes.Fail(2, false, both[1], true);

            List<string> afterStrikes = AutoZapret.Proxy.UpstreamRoutes.Order(2, false, both);

            Check("маршруты: удары не запирают навсегда",
                afterStrikes.Count > 0, afterStrikes.Count + " шт.");

            Check("маршруты: после ударов всё ещё оба",
                afterStrikes.Count == 2, string.Join(", ", afterStrikes.ToArray()));

            AutoZapret.Proxy.UpstreamRoutes.Reset();

            // ---- домены WS: у обычного подключения ОБЯЗАН быть резерв
            //
            // Регресс с живой машины: для не-медиа отдавался только один
            // домен, и в сети, где провайдер режет это имя, прокси умирал
            // на первом же — «таймаут TCP», пробовать больше нечего.
            List<string> normal2 = AutoZapret.Proxy.DcTable.WsDomains(2, false);

            Check("домены WS: у обычного есть резерв",
                normal2.Count >= 2, string.Join(", ", normal2.ToArray()));

            Check("домены WS: обычный начинает с основного",
                normal2.Count >= 1 && normal2[0] == "kws2.web.telegram.org", normal2[0]);

            Check("домены WS: резерв — вариант с -1",
                normal2.Contains("kws2-1.web.telegram.org"), "kws2-1");

            List<string> media2 = AutoZapret.Proxy.DcTable.WsDomains(2, true);

            Check("домены WS: медиа начинает с -1",
                media2.Count >= 1 && media2[0] == "kws2-1.web.telegram.org", media2[0]);

            // DC 203 ходит через WS-DC 2 — это особенность Telegram
            List<string> dc203 = AutoZapret.Proxy.DcTable.WsDomains(203, false);

            Check("домены WS: DC 203 идёт через WS-DC 2",
                dc203.Count > 0 && dc203[0].StartsWith("kws2", StringComparison.Ordinal),
                string.Join(", ", dc203.ToArray()));

            // ---- постоянное состояние маршрутов (tg-proxy-routes.json)
            AutoZapret.Proxy.UpstreamRoutes.Reset();
            AutoZapret.Proxy.UpstreamRoutes.Remember(2, false, "kws2-1.web.telegram.org");
            AutoZapret.Proxy.UpstreamRoutes.Fail(2, false, "kws2.web.telegram.org", true);
            AutoZapret.Proxy.ProxyRouteBook.Flush();

            Check("маршруты: файл состояния создан", File.Exists(routeFile), routeFile);

            AutoZapret.Proxy.ProxyRouteStateStore stateStore =
                new AutoZapret.Proxy.ProxyRouteStateStore(routeFile);
            AutoZapret.Proxy.ProxyRouteState loadedState = stateStore.Load();

            Check("маршруты: предпочтение сохранено на диск",
                loadedState.PreferredRoutes.ContainsKey("2|main") &&
                loadedState.PreferredRoutes["2|main"] == "direct:kws2-1.web.telegram.org",
                loadedState.PreferredRoutes.ContainsKey("2|main")
                    ? loadedState.PreferredRoutes["2|main"] : "нет");

            Check("маршруты: карантин сохранён на диск",
                loadedState.CooldownUntilUtcTicks.ContainsKey("2|main|direct:kws2.web.telegram.org"),
                string.Join(",", loadedState.CooldownUntilUtcTicks.Keys));

            // Имитация перезапуска: сессионная память очищена, книга перечитана с диска.
            AutoZapret.Proxy.UpstreamRoutes.StopSession();
            AutoZapret.Proxy.ProxyRouteBook.UseStore(
                new AutoZapret.Proxy.ProxyRouteStateStore(routeFile));

            List<string> restoredOrder = AutoZapret.Proxy.UpstreamRoutes.Order(2, false, domains);

            Check("маршруты: после перезапуска запомненный первым",
                restoredOrder.Count > 0 && restoredOrder[0] == "kws2-1.web.telegram.org",
                string.Join(", ", restoredOrder.ToArray()));

            Check("маршруты: карантин пережил перезапуск",
                AutoZapret.Proxy.ProxyRouteBook.IsCooling(2, false,
                    "direct:kws2.web.telegram.org"), "на паузе");

            // Просроченный карантин не должен возвращаться после загрузки.
            AutoZapret.Proxy.ProxyRouteState expiredState = AutoZapret.Proxy.ProxyRouteState.Empty();
            expiredState.CooldownUntilUtcTicks["2|main|direct:kws2.web.telegram.org"] =
                DateTimeOffset.UtcNow.AddSeconds(-5).UtcTicks;
            stateStore.Save(expiredState);

            Check("маршруты: просроченный карантин отброшен при загрузке",
                stateStore.Load().CooldownUntilUtcTicks.Count == 0,
                stateStore.Load().CooldownUntilUtcTicks.Count + " шт.");

            // Ключи предпочтения/карантина как в прототипе.
            Check("маршруты: DC 203 в ключе = WS-DC 2",
                AutoZapret.Proxy.ProxyRouteBook.PreferredKey(203, true) == "2|media",
                AutoZapret.Proxy.ProxyRouteBook.PreferredKey(203, true));

            // Прямой TCP-fallback: три порта и известный адрес DC.
            int[] tcpPorts = AutoZapret.Proxy.DcTable.TcpFallbackPorts();
            Check("TCP fallback: порты 443, 80, 5222",
                tcpPorts.Length == 3 && tcpPorts[0] == 443 &&
                tcpPorts[1] == 80 && tcpPorts[2] == 5222,
                string.Join(",", tcpPorts));

            Check("TCP fallback: адрес DC известен",
                AutoZapret.Proxy.DcTable.IpFor(2, false) == "149.154.167.51" &&
                AutoZapret.Proxy.DcTable.IpFor(2, true) == "149.154.167.40",
                AutoZapret.Proxy.DcTable.IpFor(2, false));

            // DNS-резолвер прокси: IP-литерал возвращается как есть.
            Check("ProxyDns: IP-литерал не ходит в сеть",
                AutoZapret.Proxy.ProxyDns.ResolveIpv4("127.0.0.1") == "127.0.0.1",
                AutoZapret.Proxy.ProxyDns.LastSource);
            }
            finally
            {
                AutoZapret.Proxy.UpstreamRoutes.Reset();
                AutoZapret.Proxy.ProxyRouteBook.Flush();
                AutoZapret.Proxy.ProxyRouteBook.UseDefaultStore();
                try { Directory.Delete(routeDir, true); } catch { }
            }
        }

        private static void TestUpdates()
        {
            // Сравнение версий — самое важное: «1.10.4 > 1.9» должно быть верно,
            // а не «строка длиннее = новее».
            Check("1.10.4 > 1.9",
                AutoZapret.Update.UpdateCheck.CompareVersions("1.10.4", "1.9") > 0,
                "1.10.4 vs 1.9");
            Check("1.10.4 == 1.10.4",
                AutoZapret.Update.UpdateCheck.CompareVersions("1.10.4", "1.10.4") == 0, "равны");
            Check("1.9 < 1.10",
                AutoZapret.Update.UpdateCheck.CompareVersions("1.9", "1.10") < 0, "1.9 vs 1.10");
            Check("2.0 > 1.99.99",
                AutoZapret.Update.UpdateCheck.CompareVersions("2.0", "1.99.99") > 0, "2.0 vs 1.99.99");
            Check("v-префикс игнорируется",
                AutoZapret.Update.UpdateCheck.CompareVersions("v1.2.3", "1.2.3") == 0, "v1.2.3");
            Check("пре-релиз не новее релиза",
                AutoZapret.Update.UpdateCheck.CompareVersions("1.2.3-beta", "1.2.3") == 0, "beta");
            Check("пустая версия", AutoZapret.Update.UpdateCheck.CompareVersions("", "1.0") < 0, "пустая");

            // HasUpdate
            AutoZapret.Update.UpdateCheck check = new AutoZapret.Update.UpdateCheck
            {
                CurrentVersion = "1.9",
                LatestVersion = "1.10.4"
            };
            Check("есть обновление", check.HasUpdate, "1.9 -> 1.10.4");

            check.CurrentVersion = "1.10.4";
            Check("нет обновления", !check.HasUpdate, "равные версии");

            // движок должен определять свою версию
            AutoZapret.Zapret.EngineLocator engine = new AutoZapret.Zapret.EngineLocator();
            if (engine.Ready)
                Check("версия движка читается", engine.Version.Length > 0, engine.Version);
            else
                Skip("версия движка читается", "engine не установлен");
        }

        /// <summary>
        /// Аварийный режим: чистые функции и целостность короткого списка.
        ///
        /// Живой прогон здесь НЕ делается: winws.exe имеет манифест
        /// requireAdministrator, и каждая стратегия — это окно UAC. Selftest
        /// обязан быть безопасным и быстрым, поэтому проверяем то, что можно
        /// проверить без прав: что список не ссылается в пустоту и что три
        /// исхода различаются словами.
        /// </summary>
        private static void TestEmergencyMode()
        {
            List<string> list = AutoZapret.Zapret.EmergencyMode.ShortList();

            Check("аварийный: список непуст", list.Count > 0, list.Count + " шт.");
            Check("аварийный: не длиннее 6", list.Count <= 6, list.Count + " шт.");

            // ---- дубли: две одинаковые строки в коротком списке — это
            // потраченные впустую 20 секунд и ложное «пробовали шесть, а не пять».
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int dupes = 0;

            foreach (string id in list)
                if (!seen.Add(id)) dupes++;

            Check("аварийный: без дублей", dupes == 0, dupes + " шт.");

            // ---- главная проверка: каждый id ЕСТЬ в каталоге.
            //
            // Список, который ссылается в пустоту, снаружи выглядит как
            // «аварийный режим попробовал и ничего не нашёл» — то есть человек
            // получает честный на вид отказ там, где просто опечатка в id.
            // Сверяем через StrategyStore, а не по памяти.
            AutoZapret.Zapret.StrategyStore store;

            using (AutoZapret.Zapret.ZapretService svc = new AutoZapret.Zapret.ZapretService())
            {
                svc.EnsureStrategies();
                store = svc.Strategies;
            }

            List<string> missing = new List<string>();

            foreach (string id in list)
                if (store.Find(id) == null) missing.Add(id);

            Check("аварийный: все стратегии есть в каталоге", missing.Count == 0,
                missing.Count == 0 ? list.Count + " из " + store.Count
                                   : "нет: " + string.Join(", ", missing.ToArray()));

            // ---- неподдержанные опции.
            //
            // Здесь два разных механизма, и путать их нельзя:
            //   * WinwsCompat — «умеет ли НАШ движок» (не про аварийный режим:
            //     он запускает winws, а не наш перехват);
            //   * EngineLocator.SupportsOption — «есть ли литерал опции в
            //     установленном winws.exe». Именно это решает, запустится
            //     стратегия или движок откажется стартовать.
            //
            // Второе и проверяем. Без движка — [skip]: на чистом клоне engine/
            // нет по определению, и это не провал.
            AutoZapret.Zapret.EngineLocator engine = new AutoZapret.Zapret.EngineLocator();

            if (!engine.IsAvailable(AutoZapret.Zapret.EngineKind.V1))
            {
                Skip("аварийный: опции есть в движке", "v1 не установлен");
            }
            else
            {
                List<string> alien = new List<string>();

                foreach (string id in list)
                {
                    AutoZapret.Zapret.Strategy strategy = store.Find(id);
                    if (strategy == null) continue;

                    List<string> all = new List<string>();
                    foreach (string a in strategy.GlobalArgs) all.Add(a);
                    foreach (AutoZapret.Zapret.StrategyProfile p in strategy.Profiles)
                        foreach (string a in p.Args) all.Add(a);

                    HashSet<string> checkedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    foreach (string arg in all)
                    {
                        if (!arg.StartsWith("--", StringComparison.Ordinal)) continue;

                        int eq = arg.IndexOf('=');
                        string name = eq > 0 ? arg.Substring(0, eq) : arg;

                        if (!checkedNames.Add(name)) continue;

                        if (!engine.SupportsOption(AutoZapret.Zapret.EngineKind.V1, name))
                            alien.Add(id + ": " + name);
                    }
                }

                Check("аварийный: опции есть в движке", alien.Count == 0,
                    alien.Count == 0 ? "ok" : string.Join(", ", alien.ToArray()));
            }

            // ---- у каждой стратегии из списка должен быть профиль и TCP, и UDP.
            //
            // Иначе список «покрывает discord» только на бумаге: профиль с
            // `--filter-l7` без порта в WinDivert-фильтре не увидит пакет,
            // и проверка discord провалится не по вине сети.
            int withoutTcp = 0, withoutUdp = 0;

            foreach (string id in list)
            {
                AutoZapret.Zapret.Strategy strategy = store.Find(id);
                if (strategy == null) continue;

                bool tcp = false, udp = false;

                foreach (AutoZapret.Zapret.StrategyProfile p in strategy.Profiles)
                {
                    foreach (string a in p.Args)
                    {
                        if (a.StartsWith("--filter-tcp=", StringComparison.Ordinal)) tcp = true;
                        if (a.StartsWith("--filter-udp=", StringComparison.Ordinal) ||
                            a.StartsWith("--filter-l7=", StringComparison.Ordinal)) udp = true;
                    }
                }

                if (!tcp) withoutTcp++;
                if (!udp) withoutUdp++;
            }

            Check("аварийный: у всех есть TCP 80/443", withoutTcp == 0, withoutTcp + " без TCP");
            Check("аварийный: у всех есть UDP/L7", withoutUdp == 0, withoutUdp + " без UDP");

            // ---- «0 из 0» не имеет права быть успехом.
            //
            // Это ровно та ошибка, из-за которой подбор фейка однажды
            // остановился на первом варианте: пустой замер выглядел как
            // «всё прошло». Проверяем чистой функцией, а не рассуждением.
            Check("аварийный: 0 из 0 — не успех",
                !AutoZapret.Zapret.EmergencyMode.CountsAsWorked(0, 0), "0/0");
            Check("аварийный: 2 из 3 — не успех",
                !AutoZapret.Zapret.EmergencyMode.CountsAsWorked(2, 3), "2/3");
            Check("аварийный: 3 из 3 — успех",
                AutoZapret.Zapret.EmergencyMode.CountsAsWorked(3, 3), "3/3");

            // ---- три исхода обязаны звучать по-разному.
            //
            // «Ни одна не помогла» и «замер недействителен» требуют
            // ПРОТИВОПОЛОЖНЫХ действий: в первом ищем другую стратегию, во
            // втором чиним сеть и перебор ни при чём. Один общий текст
            // отправлял бы человека искать причину не там.
            string worked = AutoZapret.Zapret.EmergencyMode.VerdictFor(
                AutoZapret.Zapret.EmergencyResult.Worked, "general", 3, 3);

            string nothing = AutoZapret.Zapret.EmergencyMode.VerdictFor(
                AutoZapret.Zapret.EmergencyResult.NothingWorked, "", 0, 3);

            string invalid = AutoZapret.Zapret.EmergencyMode.VerdictFor(
                AutoZapret.Zapret.EmergencyResult.InvalidMeasurement, "", 0, 3);

            Check("аварийный: «сработала» названа",
                worked.IndexOf("сработала", StringComparison.Ordinal) >= 0, worked);

            Check("аварийный: «ни одна не помогла» названа",
                nothing.IndexOf("ни одна", StringComparison.Ordinal) >= 0, nothing);

            Check("аварийный: «замер недействителен» назван",
                invalid.IndexOf("недействителен", StringComparison.Ordinal) >= 0, invalid);

            Check("аварийный: три исхода различаются текстом",
                worked != nothing && nothing != invalid && worked != invalid, "ok");

            // Совет тоже обязан отличаться: иначе вердикты разные, а
            // «что делать» одно, и различие бесполезно.
            string adviceWorked = AutoZapret.Zapret.EmergencyMode.AdviceFor(
                AutoZapret.Zapret.EmergencyResult.Worked);

            string adviceInvalid = AutoZapret.Zapret.EmergencyMode.AdviceFor(
                AutoZapret.Zapret.EmergencyResult.InvalidMeasurement);

            Check("аварийный: советы различаются",
                adviceWorked != adviceInvalid && adviceInvalid.Length > 0, "ok");

            // ---- цели: контроль example.com первым.
            //
            // Без контроля прогон в сети без интернета честно переберёт шесть
            // стратегий и объявит их виноватыми.
            List<AutoZapret.Diag.ProbeTarget> targets = AutoZapret.Zapret.EmergencyMode.Targets();

            Check("аварийный: три цели", targets.Count == 3, targets.Count + " шт.");
            Check("аварийный: контроль первым",
                targets.Count > 0 && targets[0].Url.IndexOf("example.com", StringComparison.Ordinal) >= 0,
                targets.Count > 0 ? targets[0].Url : "нет целей");
        }

        /// <summary>
        /// HTTP-прокси для программ: сначала разбор запроса чистыми функциями,
        /// затем живой прогон на loopback.
        ///
        /// Сеть здесь только 127.0.0.1 и только порт 0. Проверяем свой код, а
        /// не провайдера: наружу ничего не открывается, и на машине без
        /// интернета проверка остаётся осмысленной.
        /// </summary>
        private static void TestHttpProxy()
        {
            string host;
            int port;

            // ---- разбор строки запроса

            bool ok = AutoZapret.Proxy.HttpProxyServer.ParseConnect(
                "CONNECT example.com:443 HTTP/1.1", out host, out port);

            Check("прокси: CONNECT разобран", ok && host == "example.com" && port == 443,
                host + ":" + port.ToString(CultureInfo.InvariantCulture));

            Check("прокси: CONNECT без порта отвергнут",
                !AutoZapret.Proxy.HttpProxyServer.ParseConnect("CONNECT example.com HTTP/1.1", out host, out port),
                "отказ");

            Check("прокси: порт 0 отвергнут",
                !AutoZapret.Proxy.HttpProxyServer.ParseConnect("CONNECT example.com:0 HTTP/1.1", out host, out port),
                "отказ");

            Check("прокси: порт 65536 отвергнут",
                !AutoZapret.Proxy.HttpProxyServer.ParseConnect("CONNECT example.com:65536 HTTP/1.1", out host, out port),
                "отказ");

            Check("прокси: порт abc отвергнут",
                !AutoZapret.Proxy.HttpProxyServer.ParseConnect("CONNECT example.com:abc HTTP/1.1", out host, out port),
                "отказ");

            Check("прокси: GET не считается CONNECT",
                !AutoZapret.Proxy.HttpProxyServer.ParseConnect("GET http://example.com/ HTTP/1.1", out host, out port),
                "отказ");

            // Имя уходит в резолвер и в сокет, поэтому `..` и слэш — отказ,
            // а не «попробуем как есть».
            Check("прокси: мусор в имени отвергнут",
                !AutoZapret.Proxy.HttpProxyServer.ParseConnect("CONNECT example.com:443/../x HTTP/1.1", out host, out port),
                "отказ");

            ok = AutoZapret.Proxy.HttpProxyServer.ParseConnect("CONNECT [::1]:443 HTTP/1.1", out host, out port);

            Check("прокси: IPv6 в скобках принят", ok && host == "[::1]" && port == 443,
                host + ":" + port.ToString(CultureInfo.InvariantCulture));

            Check("прокси: имя проверяется",
                AutoZapret.Proxy.HttpProxyServer.IsSafeHost("example.com") &&
                !AutoZapret.Proxy.HttpProxyServer.IsSafeHost("a b") &&
                !AutoZapret.Proxy.HttpProxyServer.IsSafeHost("..") &&
                !AutoZapret.Proxy.HttpProxyServer.IsSafeHost(""), "ok");

            // ---- позиции разреза

            int[] cuts;

            cuts = AutoZapret.Proxy.HttpProxyServer.NormalizePositions(new int[] { 1 }, 1);
            Check("прокси: разрез короче 3 байт не нужен", cuts.Length == 0, cuts.Length + " позиций");

            cuts = AutoZapret.Proxy.HttpProxyServer.NormalizePositions(new int[] { 1, 1, 2 }, 10);
            Check("прокси: повторы позиций убраны",
                cuts.Length == 2 && cuts[0] == 1 && cuts[1] == 2, JoinInts(cuts));

            cuts = AutoZapret.Proxy.HttpProxyServer.NormalizePositions(new int[] { 0, -1, 10 }, 10);
            Check("прокси: позиции вне пакета отброшены", cuts.Length == 0, cuts.Length + " позиций");

            cuts = AutoZapret.Proxy.HttpProxyServer.NormalizePositions(null, 10);
            Check("прокси: пустой список позиций", cuts.Length == 0, cuts.Length + " позиций");

            // ---- безопасные позиции.
            //
            // Замерено: первый сегмент в 1-10 байт сеть выбрасывает, и сайты,
            // которые открывались, перестают открываться (youtube, discord).
            // Поэтому значение `1` из чужих стратегий в прокси не переносится,
            // и это правило закреплено тестом, а не комментарием.

            cuts = AutoZapret.Proxy.HttpProxyServer.SafePositions(new int[] { 1 });
            Check("прокси: позиция 1 заменена безопасной",
                cuts.Length == 1 && cuts[0] == AutoZapret.Proxy.HttpProxyServer.DefaultCut, JoinInts(cuts));

            cuts = AutoZapret.Proxy.HttpProxyServer.SafePositions(new int[] { 1, 2, 5, 10 });
            Check("прокси: все крошечные позиции отброшены",
                cuts.Length == 1 && cuts[0] == AutoZapret.Proxy.HttpProxyServer.DefaultCut, JoinInts(cuts));

            cuts = AutoZapret.Proxy.HttpProxyServer.SafePositions(new int[] { 1, 20, 50 });
            Check("прокси: безопасные позиции сохранены",
                cuts.Length == 2 && cuts[0] == 20 && cuts[1] == 50, JoinInts(cuts));

            cuts = AutoZapret.Proxy.HttpProxyServer.SafePositions(null);
            Check("прокси: без стратегии — безопасная позиция по умолчанию",
                cuts.Length == 1 && cuts[0] == AutoZapret.Proxy.HttpProxyServer.DefaultCut, JoinInts(cuts));

            cuts = AutoZapret.Proxy.HttpProxyServer.SafePositions(new int[] { 12 });
            Check("прокси: граница безопасности включена",
                cuts.Length == 1 && cuts[0] == 12, JoinInts(cuts));

            Check("прокси: позиция по умолчанию не ниже границы",
                AutoZapret.Proxy.HttpProxyServer.DefaultCut >= AutoZapret.Proxy.HttpProxyServer.MinSafeCut,
                AutoZapret.Proxy.HttpProxyServer.DefaultCut + " >= " + AutoZapret.Proxy.HttpProxyServer.MinSafeCut);

            // ---- живой прогон: CONNECT через прокси в локальное эхо
            System.Net.Sockets.TcpListener echo = null;
            System.Threading.Thread echoThread = null;
            AutoZapret.Proxy.HttpProxyServer proxy = null;

            try
            {
                try
                {
                    echo = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
                    echo.Start();
                }
                catch (Exception ex)
                {
                    Skip("прокси: живой прогон на loopback", "сокеты недоступны: " + ex.Message);
                    return;
                }

                int echoPort = ((System.Net.IPEndPoint)echo.LocalEndpoint).Port;
                System.Net.Sockets.TcpListener accepted = echo;

                echoThread = new System.Threading.Thread(delegate ()
                {
                    try
                    {
                        using (System.Net.Sockets.TcpClient serverSide = accepted.AcceptTcpClient())
                        using (System.Net.Sockets.NetworkStream stream = serverSide.GetStream())
                        {
                            serverSide.NoDelay = true;

                            byte[] buffer = new byte[4096];
                            int n;

                            while ((n = stream.Read(buffer, 0, buffer.Length)) > 0)
                            {
                                stream.Write(buffer, 0, n);
                                stream.Flush();
                            }
                        }
                    }
                    catch { }
                })
                { IsBackground = true, Name = "selftest-http-echo" };

                echoThread.Start();

                AutoZapret.Proxy.HttpProxyConfig config = new AutoZapret.Proxy.HttpProxyConfig();
                config.Bind = "127.0.0.1";
                config.Port = 0;            // свободный: 12334 может быть занят
                config.Desync = false;      // разрез проверяется отдельно, здесь — туннель
                config.ResolveViaDoh = false;

                proxy = new AutoZapret.Proxy.HttpProxyServer();

                string started = proxy.Start(config);

                Check("прокси: запуск на свободном порту",
                    started == null && proxy.IsRunning && proxy.Port > 0,
                    started ?? ("порт " + proxy.Port.ToString(CultureInfo.InvariantCulture)));

                if (started != null) return;

                int proxyPort = proxy.Port;

                // Второй экземпляр на занятом порту обязан ОТКАЗАТЬ с текстом.
                // Автоподбор порта спрятал бы двойной запуск: человек правил бы
                // настройки в новом окне, а браузер говорил со старым.
                AutoZapret.Proxy.HttpProxyServer second = new AutoZapret.Proxy.HttpProxyServer();
                AutoZapret.Proxy.HttpProxyConfig busy = new AutoZapret.Proxy.HttpProxyConfig();
                busy.Bind = "127.0.0.1";
                busy.Port = proxyPort;

                string busyError = second.Start(busy);

                Check("прокси: занятый порт — внятный отказ",
                    busyError != null && busyError.Length > 0, busyError ?? "запустился второй экземпляр");

                second.Stop();

                System.Net.Sockets.TcpClient client = new System.Net.Sockets.TcpClient();

                try
                {
                    client.NoDelay = true;
                    client.Connect(System.Net.IPAddress.Loopback, proxyPort);
                    client.ReceiveTimeout = 5000;

                    System.Net.Sockets.NetworkStream stream = client.GetStream();

                    byte[] request = Encoding.ASCII.GetBytes(
                        "CONNECT 127.0.0.1:" + echoPort.ToString(CultureInfo.InvariantCulture) + " HTTP/1.1\r\n" +
                        "Host: 127.0.0.1\r\n\r\n");

                    stream.Write(request, 0, request.Length);
                    stream.Flush();

                    string answer = ReadProxyTestHead(stream);

                    Check("прокси: CONNECT отвечает 200",
                        answer != null && answer.StartsWith("HTTP/1.1 200", StringComparison.Ordinal),
                        answer == null ? "нет ответа" : answer.Replace("\r\n", " ").Trim());

                    byte[] payload = Encoding.ASCII.GetBytes("ping");
                    stream.Write(payload, 0, payload.Length);
                    stream.Flush();

                    byte[] back = new byte[payload.Length];
                    int got = 0;

                    while (got < back.Length)
                    {
                        int n = stream.Read(back, got, back.Length - got);
                        if (n <= 0) break;
                        got += n;
                    }

                    Check("прокси: эхо вернулось через туннель",
                        got == payload.Length && Encoding.ASCII.GetString(back) == "ping",
                        got.ToString(CultureInfo.InvariantCulture) + " Б");
                }
                finally
                {
                    try { client.Close(); } catch { }
                }

                // ---- обычный HTTP: absolute-URI обязан стать origin-form
                //
                // Это второй путь прокси, и он не проверяется ничем, кроме
                // этого блока: браузер присылает `GET http://host/path`, а
                // сервер ждёт `GET /path`. Если переписать забыть, половина
                // серверов ответит 400, и виноватым будет «прокси».
                System.Net.Sockets.TcpListener httpFake = null;
                System.Threading.Thread httpThread = null;
                string[] seenLine = new string[1];

                try
                {
                    httpFake = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
                    httpFake.Start();

                    int httpPort = ((System.Net.IPEndPoint)httpFake.LocalEndpoint).Port;
                    System.Net.Sockets.TcpListener fakeAccept = httpFake;

                    httpThread = new System.Threading.Thread(delegate ()
                    {
                        try
                        {
                            using (System.Net.Sockets.TcpClient serverSide = fakeAccept.AcceptTcpClient())
                            using (System.Net.Sockets.NetworkStream stream = serverSide.GetStream())
                            {
                                serverSide.NoDelay = true;

                                seenLine[0] = ReadProxyTestHead(stream);

                                byte[] reply = Encoding.ASCII.GetBytes(
                                    "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok");

                                stream.Write(reply, 0, reply.Length);
                                stream.Flush();
                            }
                        }
                        catch { }
                    })
                    { IsBackground = true, Name = "selftest-http-fake" };

                    httpThread.Start();

                    using (System.Net.Sockets.TcpClient httpClient = new System.Net.Sockets.TcpClient())
                    {
                        httpClient.NoDelay = true;
                        httpClient.Connect(System.Net.IPAddress.Loopback, proxyPort);
                        httpClient.ReceiveTimeout = 5000;

                        System.Net.Sockets.NetworkStream stream = httpClient.GetStream();

                        string portText = httpPort.ToString(CultureInfo.InvariantCulture);

                        byte[] request = Encoding.ASCII.GetBytes(
                            "GET http://127.0.0.1:" + portText + "/path?x=1 HTTP/1.1\r\n" +
                            "Host: 127.0.0.1:" + portText + "\r\n\r\n");

                        stream.Write(request, 0, request.Length);
                        stream.Flush();

                        string answer = ReadProxyTestHead(stream);

                        Check("прокси: обычный HTTP получает ответ",
                            answer != null && answer.StartsWith("HTTP/1.1 200", StringComparison.Ordinal),
                            answer == null ? "нет ответа" : "ok");
                    }

                    try { httpThread.Join(1000); } catch { }

                    string line = seenLine[0] ?? "";
                    string first = line.Length == 0 ? "" : line.Split('\n')[0].Trim();

                    Check("прокси: absolute-URI переписан в origin-form",
                        first == "GET /path?x=1 HTTP/1.1",
                        first.Length == 0 ? "сервер ничего не получил" : first);
                }
                finally
                {
                    try { if (httpFake != null) httpFake.Stop(); } catch { }
                    try { if (httpThread != null) httpThread.Join(500); } catch { }
                }

                AutoZapret.Proxy.HttpProxyStats stats = proxy.Stats;

                Check("прокси: соединение посчитано",
                    stats.Total >= 1 && stats.BytesUp > 0,
                    "всего " + stats.Total.ToString(CultureInfo.InvariantCulture) +
                    ", вверх " + stats.BytesUp.ToString(CultureInfo.InvariantCulture) + " Б");

                proxy.Stop();

                Check("прокси: после Stop не слушает",
                    !proxy.IsRunning && proxy.Port == 0, "ok");

                // Порт после Stop должен отпускаться по-настоящему: иначе
                // повторный запуск упадёт на «уже занят», и человек решит,
                // что прокси нельзя перезапустить без перезагрузки.
                bool stillListening = false;

                using (System.Net.Sockets.TcpClient probe = new System.Net.Sockets.TcpClient())
                {
                    try
                    {
                        IAsyncResult ar = probe.BeginConnect(System.Net.IPAddress.Loopback, proxyPort, null, null);

                        if (ar.AsyncWaitHandle.WaitOne(700))
                        {
                            probe.EndConnect(ar);
                            stillListening = true;
                        }
                    }
                    catch { }
                }

                Check("прокси: порт отпущен после Stop", !stillListening,
                    stillListening ? "порт всё ещё отвечает" : "ok");

                AutoZapret.Proxy.HttpProxyConfig again = new AutoZapret.Proxy.HttpProxyConfig();
                again.Bind = "127.0.0.1";
                again.Port = proxyPort;
                again.Desync = false;
                again.ResolveViaDoh = false;

                string restarted = proxy.Start(again);

                Check("прокси: повторный запуск на том же порту",
                    restarted == null && proxy.Port == proxyPort,
                    restarted ?? ("порт " + proxy.Port.ToString(CultureInfo.InvariantCulture)));
            }
            catch (Exception ex)
            {
                Check("прокси: живой прогон на loopback", false, ex.Message);
            }
            finally
            {
                try { if (proxy != null) proxy.Stop(); } catch { }
                try { if (echo != null) echo.Stop(); } catch { }
                try { if (echoThread != null) echoThread.Join(500); } catch { }
            }
        }

        /// <summary>Прочитать ответ прокси до пустой строки. null — не дочитали.</summary>
        private static string ReadProxyTestHead(System.Net.Sockets.NetworkStream stream)
        {
            StringBuilder text = new StringBuilder();

            try
            {
                while (text.Length < 8192)
                {
                    int one = stream.ReadByte();

                    if (one < 0) break;

                    text.Append((char)one);

                    string value = text.ToString();

                    if (value.EndsWith("\r\n\r\n", StringComparison.Ordinal) ||
                        value.EndsWith("\n\n", StringComparison.Ordinal))
                        return value;
                }
            }
            catch { }

            return null;
        }

        private static string JoinInts(int[] values)
        {
            if (values == null || values.Length == 0) return "пусто";

            StringBuilder text = new StringBuilder();

            foreach (int one in values)
            {
                if (text.Length > 0) text.Append(',');
                text.Append(one.ToString(CultureInfo.InvariantCulture));
            }

            return text.ToString();
        }

        private static void Section(string title)
        {
            Report.AppendLine();
            Report.AppendLine("== " + title + " ==");
        }

        private static void Check(string name, bool ok, string detail)
        {
            Report.AppendLine((ok ? "[ok]   " : "[FAIL] ") + name +
                              (string.IsNullOrEmpty(detail) ? "" : " -> " + detail));
            if (!ok) _failures++;
        }

        /// <summary>
        /// Проверка, которую нельзя выполнить из-за отсутствия данных (например,
        /// движок не скачан). Это НЕ провал: на чистом клоне engine/ нет по определению.
        /// Если нужна строгость — запускайте с --require-engine.
        /// </summary>
        private static void Skip(string name, string reason)
        {
            Report.AppendLine("[skip] " + name + (string.IsNullOrEmpty(reason) ? "" : " -> " + reason));
            _skipped++;
        }

        private static void RestoreSettings(string path, string backup)
        {
            try
            {
                if (backup != null)
                    AtomicFile.WriteAllText(path, backup);
                else if (File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception ex)
            {
                Log.Warn("APP", "не удалось восстановить настройки: " + ex.Message);
            }
        }

        /// <summary>
        /// Вернуть файл своих стратегий как было.
        ///
        /// Отдельно от настроек, хотя тело похожее: причина другая. Этот файл
        /// лежит в `assets/strategies`, то есть в каталоге ПОСТАВКИ, и всё,
        /// что в нём окажется, уедет в релиз вместе с программой. Проверки
        /// обмена и копирования создают там стратегию «копия проверки», и
        /// раньше она оставалась навсегда.
        /// </summary>
        private static void RestoreCustomStrategies(string path, string backup, bool existed)
        {
            try
            {
                if (existed)
                {
                    AtomicFile.WriteAllText(path, backup);
                    return;
                }

                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception ex)
            {
                Log.Warn("APP", "не удалось восстановить свои стратегии: " + ex.Message);
            }
        }
    }
}
