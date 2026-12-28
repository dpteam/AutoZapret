using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Windows.Forms;
using AutoZapret.Core;
namespace AutoZapret.App
{
    /// <summary>
    /// Точка входа.
    ///
    /// Режимы:
    ///   (без аргументов)  - обычный запуск, окно + трей
    ///   --minimized       - стартовать свёрнутым в трей (для автозапуска)
    ///   --selftest        - прогон проверок, пишет selftest.txt, код возврата 0/1
    ///   --version         - напечатать версию и выйти
    /// </summary>
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--apply-update") return Update.PortableUpdate.Run(args);
            // Проверка установленного EXE не должна создавать data или менять журнал пользователя.
            if (HasFlag(args, "--version") && !HasFlag(args, "--service"))
            {
                Console.WriteLine(AppInfo.Name + " " + AppInfo.Version);
                return 0;
            }
            Paths.EnsureDirectories();
            Log.MinLevel = LogLevel.Info;
            Log.Info("APP", AppInfo.Summary());

            // Консоль — UTF-8, а не OEM.
            //
            // Без этого на русской Windows (и на Windows-раннере GitHub) весь
            // вывод CLI превращается в «?????»: .NET пишет строки в кодировке
            // консоли, а консоль по умолчанию — cp866. В логах CI это выглядит
            // как «сборка упала, а что именно — не прочитать», и именно так
            // это и выглядело.
            //
            // В try: перенаправленный вывод (selftest > файл, пайп) иногда
            // не даёт сменить кодировку, и падать из-за этого нельзя.
            try
            {
                Console.OutputEncoding = new System.Text.UTF8Encoding(false);
            }
            catch (Exception ex)
            {
                Log.Debug("APP", "кодировка консоли: " + ex.Message);
            }

            bool minimized = HasFlag(args, "--minimized");

            // ---- режим службы: ОБЯЗАТЕЛЬНО до всего остального
            //
            // SCM требует, чтобы StartServiceCtrlDispatcher был вызван в течение
            // 30 секунд после старта процесса, иначе ошибка 1053. Плюс в службе
            // нельзя создавать окна вообще (session 0 isolation) — поэтому эта
            // ветка стоит выше EnableVisualStyles, SingleInstance и AppHost.
            if (HasFlag(args, "--service"))
            {
                // Служба стартует от LocalSystem: её %LocalAppData% — это профиль
                // SYSTEM, а не человека. Без этого служба читала бы ЧУЖОЙ
                // settings.json и запускала стратегию по умолчанию.
                Paths.ForcePortable();

                if (!Paths.BaseDirWritable())
                    Log.Error("SVC", "каталог программы недоступен для записи: " + Paths.BaseDir +
                                     " — служба не сможет писать логи и состояние");

                return ServiceManager.RunCli(args);
            }

            if (HasFlag(args, "--probe")) return Diag.DiagCommand.RunProbe(args);
            if (HasFlag(args, "--dns-check")) return Diag.DnsCheckCommand.Run(args);
            if (HasFlag(args, "--strategies")) return Diag.DiagCommand.RunStrategies(args);
            if (HasFlag(args, "--convert-v2")) return Diag.DiagCommand.RunConvertV2(args);
            if (HasFlag(args, "--import-strategies")) return Diag.DiagCommand.RunImportStrategies(args);
            if (HasFlag(args, "--check-bats")) return Diag.DiagCommand.RunCheckBats(args);
            if (HasFlag(args, "--export-strategies")) return Diag.DiagCommand.RunExportStrategies(args);
            if (HasFlag(args, "--share-strategy")) return Diag.DiagCommand.RunShareStrategy(args);
            if (HasFlag(args, "--import-conf")) return Diag.DiagCommand.RunImportConf(args);
            if (HasFlag(args, "--tune-fakes")) return Diag.DiagCommand.RunTuneFakes(args);
            if (HasFlag(args, "--update-lists")) return Diag.DiagCommand.RunUpdateLists(args);
            if (HasFlag(args, "--fakes")) return Diag.DiagCommand.RunFakes(args);
            if (HasFlag(args, "--test-proxy")) return Diag.DiagCommand.RunTestProxy(args);

        // Сквозная проверка Telegram-прокси настоящим запросом: поднимает
        // прокси, шлёт req_pq и ждёт resPQ. Handshake для этого не годится —
        // он зелёный и при нерабочем маршруте.
        if (HasFlag(args, "--tg-roundtrip")) return Diag.TgProxyProbe.Run(args);

        // Только транспорт: SOCKS5 -> TLS -> WS -> init -> req_pq. Отдельно
        // от полной проверки, чтобы красный результат сразу указывал на слой.
        if (HasFlag(args, "--ws-direct")) return Diag.TgProxyProbe.RunWsDirect(args);
            if (HasFlag(args, "--cfproxy")) return Diag.DiagCommand.RunCfProxy(args);
            if (HasFlag(args, "--check-updates")) return Diag.DiagCommand.RunCheckUpdates(args);
            if (HasFlag(args, "--hosts")) return Diag.DiagCommand.RunHosts(args);
            if (HasFlag(args, "--scores")) return Diag.DiagCommand.RunScores(args);
            if (HasFlag(args, "--auto-once")) return Diag.DiagCommand.RunAutoOnce(args);
            if (HasFlag(args, "--import-fakes")) return Diag.DiagCommand.RunImportFakes(args);
            if (HasFlag(args, "--diagnose")) return Diag.DiagCommand.RunDiagnose(args);
            if (HasFlag(args, "--tcp16")) return Diag.DiagCommand.RunTcp16(args);
        if (HasFlag(args, "--diag-zip")) return Diag.DiagCommand.RunDiagZip(args);
        if (HasFlag(args, "--presets")) return Diag.DiagCommand.RunPresets(args);
            if (HasFlag(args, "--autostart")) return AutoStartManager.RunCli(args);
            if (HasFlag(args, "--sha256")) return Diag.DiagCommand.RunSha256(args);
            if (HasFlag(args, "--gen-fake")) return Diag.DiagCommand.RunGenFake(args);
            if (HasFlag(args, "--install-engine")) return Diag.DiagCommand.RunInstallEngine(args);
            if (HasFlag(args, "--preflight")) return Diag.DiagCommand.RunPreflight(args);
            if (HasFlag(args, "--netcap")) return Diag.DiagCommand.RunNetCap(args);
        if (HasFlag(args, "--stages")) return Diag.DiagCommand.RunStages(args);
        if (HasFlag(args, "--own-compat")) return Diag.DiagCommand.RunOwnCompat(args);
        if (HasFlag(args, "--windivert")) return Zapret.WinDivertManager.RunCli(args);
        if (HasFlag(args, "--own")) return Diag.DiagCommand.RunOwn(args);
        if (HasFlag(args, "--browser-doh")) return Diag.DiagCommand.RunBrowserDoh(args);
        if (HasFlag(args, "--sysdns")) return Diag.DiagCommand.RunSystemDns(args);
        if (HasFlag(args, "--flushdns")) return Diag.DiagCommand.RunFlushDns();
        if (HasFlag(args, "--relay-check")) return Diag.DiagCommand.RunRelayCheck(args);
            if (HasFlag(args, "--scores-reset")) return Diag.DiagCommand.RunScoresReset(args);
            if (HasFlag(args, "--hosts-restore")) return Diag.DiagCommand.RunHostsRestore(args);
            if (HasFlag(args, "--update-engine")) return Diag.DiagCommand.RunUpdateEngine(args);
            if (HasFlag(args, "--deep")) return Diag.DiagCommand.RunDeep(args);
            if (HasFlag(args, "--selftest")) return SelfTest.Run(HasFlag(args, "--require-engine"));
            if (HasFlag(args, "--test-all")) return Diag.DiagCommand.RunTestAll(args);
            if (HasFlag(args, "--test-winws"))
            {
                if (!Elevation.IsElevated)
                {
                    Console.WriteLine("ОТКАЗ: нужны права администратора (winws.exe имеет манифест requireAdministrator).");
                    Console.WriteLine("       Запустите из консоли администратора или добавьте --elevate.");
                    return 4;
                }
                return SelfTest.RunWinws(args);
            }
            if (HasFlag(args, "--elevate"))
            {
                // запрошенная явно элевация: перезапускаемся и выходим
                if (!Elevation.IsElevated)
                {
                    if (Elevation.RestartElevated(StripFlag(args, "--elevate"))) return 0;
                    return 4;
                }
            }

            // Аварийный режим: короткий список стратегий и первая рабочая.
            //
            // Стоит ПОСЛЕ --elevate осознанно: `--elevate --emergency` — это
            // один шаг «дай права и прогони», и проверка прав не должна
            // съедать флаг раньше, чем он сработает. Права проверяем здесь, а
            // не внутри прогона: winws.exe имеет манифест requireAdministrator,
            // поэтому старт без прав — это окно UAC на КАЖДУЮ стратегию (а если
            // человек откажет — «движок не запустился» шесть раз подряд).
            // Один понятный отказ дешевле.
            if (HasFlag(args, "--emergency"))
            {
                if (!Elevation.IsElevated)
                {
                    Console.WriteLine("ОТКАЗ: нужны права администратора (winws.exe имеет манифест requireAdministrator).");
                    Console.WriteLine("       Запустите из консоли администратора или добавьте --elevate.");
                    return 4;
                }

                return AutoZapret.Zapret.EmergencyMode.RunCli(args);
            }

            string platformProblem = AppInfo.PlatformProblem();
            if (platformProblem != null)
            {
                Log.Error("APP", platformProblem);
                MessageBox.Show(platformProblem, AppInfo.Name, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 2;
            }

            // DPI: без явного вызова режим из csproj (<ApplicationHighDpiMode>) не
            // применяется — свойство только генерирует ApplicationConfiguration.
            // Initialize(), а мы настраиваем WinForms сами. Симптом на 125 %:
            // окно нарисовано в масштабе 100 % и растянуто — всё мыло.
            if (!DpiSetup.Apply())
                Log.Warn("APP", "PerMonitorV2 не включился — при масштабировании интерфейс может быть размыт");

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            using (SingleInstance single = new SingleInstance())
            {
                // --restarted: нас запустил предыдущий экземпляр, чтобы мы получили
                // права администратора. Он ещё несколько сотен миллисекунд держит
                // мьютекс, поэтому ждём его выхода, а не выходим сами.
                bool restarted = HasFlag(args, "--restarted");
                int waitMs = restarted ? 8000 : 0;

                if (!single.TryAcquire(waitMs))
                {
                    Log.Info("APP", "уже запущен другой экземпляр - показал его и выхожу");
                    return 0;
                }

                if (restarted) Log.Info("APP", "экземпляр перезапущен с повышением прав");

                using (AppHost host = new AppHost())
                {
                    single.ActivationRequested += host.ShowWindow;
                    host.Run(minimized);
                }
            }

            Log.Info("APP", "выход");
            return 0;
        }

        private static bool HasFlag(string[] args, string flag)
        {
            if (args == null) return false;
            foreach (string a in args)
                if (string.Equals(a, flag, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>Убирает флаг из списка аргументов (для передачи остальных в перезапуск).</summary>
        private static string StripFlag(string[] args, string flag)
        {
            if (args == null) return "";
            List<string> kept = new List<string>();
            foreach (string a in args)
                if (!string.Equals(a, flag, StringComparison.OrdinalIgnoreCase)) kept.Add(a);
            return string.Join(" ", kept.ToArray());
        }
    }
}
