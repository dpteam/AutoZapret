using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using AutoZapret.Core;
using AutoZapret.Diag;

namespace AutoZapret.Zapret
{
    /// <summary>Чем кончился аварийный прогон.</summary>
    public enum EmergencyResult
    {
        /// <summary>Стратегия нашлась, проверена и оставлена включённой.</summary>
        Worked,

        /// <summary>Прогон состоялся, но ни одна стратегия не помогла.</summary>
        NothingWorked,

        /// <summary>
        /// Замер недействителен: контрольная цель не открылась и БЕЗ обхода.
        ///
        /// Отдельный итог, а не «ни одна не помогла», потому что советы
        /// противоположные: в первом случае надо искать другую стратегию,
        /// во втором — чинить сеть/DNS, и перебор тут ни при чём.
        /// </summary>
        InvalidMeasurement,

        /// <summary>Человек остановил прогон.</summary>
        Cancelled
    }

    public sealed class EmergencyOutcome
    {
        public bool Ok;
        public string StrategyId = "";
        public string StrategyName = "";

        /// <summary>Сколько целей открылось на финальной проверке.</summary>
        public int Passed;

        /// <summary>Сколько целей проверяли (0 — прогон не состоялся).</summary>
        public int Total;

        /// <summary>Итог словами для человека: сработала / не помогла / замер недействителен.</summary>
        public string Verdict = "";

        /// <summary>Что делать дальше, если не помогло.</summary>
        public string Advice = "";

        /// <summary>Какие стратегии пробовали и с каким счётом.</summary>
        public List<string> Tried = new List<string>();

        public EmergencyResult Result = EmergencyResult.NothingWorked;

        /// <summary>Куда вернули движок, если ничего не подошло.</summary>
        public string RestoredTo = "";

        /// <summary>Предупреждение, которое нельзя потерять (чужой winws, нет прав).</summary>
        public string Warning = "";
    }

    /// <summary>
    /// «Аварийный режим»: один шаг вместо листания всего каталога.
    ///
    /// Зачем. Когда обычная стратегия перестала пробивать (новая сеть, смена
    /// провайдера, поездка), человеку нужен ответ «вот эта работает» или
    /// «ни одна не помогла, и вот почему» — а не 146 строк, из которых он
    /// выберет ту, что сломает ему голос в Discord.
    ///
    /// Здесь короткий список с наибольшим шансом, проверка настоящими пробами
    /// и честный итог. Перебор не свой: используется существующий
    /// <see cref="StrategyTester"/> (он уже умеет запускать стратегию, ждать,
    /// пробовать цели и считать счёт) и <see cref="ConnectivityProbe"/>.
    ///
    /// Живой прогон требует прав администратора: winws.exe имеет манифест
    /// requireAdministrator, и каждый старт без прав — это окно UAC.
    /// </summary>
    public static class EmergencyMode
    {
        /// <summary>
        /// Короткий список: id в порядке вероятности.
        ///
        /// Почему именно эти, а не «первые шесть по алфавиту»:
        ///
        ///   * все шесть заявлены в docs/research/zapret-configs.md как
        ///     УНИВЕРСАЛЬНЫЕ (не «только Discord» и не «только YouTube»);
        ///   * у каждой 9 профилей, и среди них есть и TCP 80/443, и UDP 443
        ///     (QUIC), и отдельный L7-профиль Discord — то есть проверка
        ///     youtube+discord осмысленна, а не «профиль есть, порта нет»;
        ///   * НИ ОДНА не использует fooling=ts. Это не стилистика:
        ///     подставной пакет с ts защищён тем, что его timestamp не
        ///     совпадает с настоящим. Windows по умолчанию timestamps НЕ
        ///     включает, и такая стратегия «работает» только после правки
        ///     системы — в аварийном режиме это ложный отказ;
        ///   * техники разные (multisplit, сдвиг позиции, fake, multidisorder,
        ///     fakedsplit), поэтому список не «шесть копий одной идеи»: если DPI
        ///     поменял правило, ломается не всё сразу;
        ///   * все опции каждой стратегии есть в установленном winws.exe
        ///     (проверено поиском литерала, как EngineLocator.SupportsOption);
        ///     ни один .bin не пропал.
        ///
        /// Ни одна из них не «свой» движок: там другой набор техник, и в
        /// аварийной ситуации человеку нужен обкатанный winws.
        /// </summary>
        private static readonly string[] Picks =
        {
            "flowseal.general",                 // эталон: multisplit + fake, без fooling
            "flowseal.general-alt2",            // multisplit со сдвигом на 2: другой разрез
            "flowseal.general-alt4",            // fake + multisplit, fooling=badseq
            "flowseal.general-alt8",            // чистый fake, fooling=badseq
            "flowseal.general-fake-tls-auto",   // fake + multidisorder, TLS генерируется
            "flowseal.general-simple-fake-alt"  // fake + badseq, минимум магии
        };

        /// <summary>Цели аварийной проверки: контроль + то, что блокируют чаще всего.</summary>
        private const int HoldSeconds = 4;
        private const int TimeoutSec = 8;

        /// <summary>Сколько заходов подтверждения и сколько из них нужно.</summary>
        private const int ConfirmRounds = 3;
        private const int ConfirmRequired = 2;

        /// <summary>Короткий список для прогона. Непустой и не длиннее 6 — это проверяет selftest.</summary>
        public static List<string> ShortList()
        {
            return new List<string>(Picks);
        }

        /// <summary>
        /// Почему стратегия попала в список — одной строкой.
        ///
        /// Нужно, чтобы отчёт не был «списком имён»: человек вправе знать,
        /// чем одна отличается от другой, иначе выбор между ними — гадание.
        /// </summary>
        public static string ReasonFor(string id)
        {
            switch (id)
            {
                case "flowseal.general":
                    return "эталон multisplit + fake без fooling: не зависит от настроек Windows";
                case "flowseal.general-alt2":
                    return "multisplit со сдвигом позиции 2: другой разрез, та же независимость от ts";
                case "flowseal.general-alt4":
                    return "fake + multisplit с fooling=badseq (сдвиг 1000): подставной пакет отбрасывается по номеру";
                case "flowseal.general-alt8":
                    return "только fake с fooling=badseq: DPI видит подставной пакет вместо рукопожатия";
                case "flowseal.general-fake-tls-auto":
                    return "fake + multidisorder, TLS-фейк генерируется на месте";
                case "flowseal.general-simple-fake-alt":
                    return "fake + badseq без TLS-модификаций: минимум магии, меньше поводов сломаться";
                default:
                    return "";
            }
        }

        /// <summary>
        /// Считается ли результат успехом.
        ///
        /// Чистая функция, потому что именно здесь живёт «0 из 0 = успех»:
        /// прогон, который ничего не проверил (нет целей, все пробы отменены),
        /// не имеет права выглядеть как найденная стратегия.
        /// </summary>
        public static bool CountsAsWorked(int passed, int total)
        {
            return total > 0 && passed == total;
        }

        /// <summary>
        /// Итог словами. Три разных текста для трёх разных исходов — их
        /// различие проверяет selftest: «не помогла» и «замер недействителен»
        /// требуют противоположных действий, и склеивать их нельзя.
        /// </summary>
        public static string VerdictFor(EmergencyResult result, string strategyName, int passed, int total)
        {
            switch (result)
            {
                case EmergencyResult.Worked:
                    return "сработала: «" + strategyName + "» (" + passed + " из " + total + ")";

                case EmergencyResult.InvalidMeasurement:
                    return "замер недействителен: контрольная цель example.com не открылась и без обхода — " +
                           "дело не в стратегии";

                case EmergencyResult.Cancelled:
                    return "остановлено: проверку не довели до конца, ни одна стратегия не применена";

                default:
                    return "ни одна стратегия из короткого списка не помогла";
            }
        }

        /// <summary>Что делать дальше. Совет обязан отличаться по причине, а не быть общим.</summary>
        public static string AdviceFor(EmergencyResult result)
        {
            switch (result)
            {
                case EmergencyResult.Worked:
                    return "стратегия оставлена включённой и запомнена. Если через время снова пропадёт — " +
                           "запустите полный подбор: одна и та же сеть меняется, и вчерашний победитель " +
                           "перестаёт быть лучшим";

                case EmergencyResult.InvalidMeasurement:
                    return "сначала проверьте сеть без обхода: `--probe` и `--stages` покажут, где обрыв — " +
                           "DNS, TCP или TLS. Пока не открывается даже example.com, перебор стратегий " +
                           "бессмыслен: он будет искать причину не там";

                case EmergencyResult.Cancelled:
                    return "прогон прерван, движок возвращён в прежнее состояние. Запустите ещё раз, " +
                           "когда будет время подождать: полный проход занимает около минуты";

                default:
                    return "проверьте по порядку: (1) нет ли чужого winws или службы zapret — они держат " +
                           "WinDivert и забирают трафик; (2) включены ли TCP timestamps, если стратегия " +
                           "их использует; (3) запустите `--diagnose`: тип блокировки мог смениться, и " +
                           "desync тогда не лечит вовсе";
            }
        }

        /// <summary>
        /// Прогнать короткий список и вернуть первую сработавшую.
        ///
        /// Порядок намеренно такой:
        ///   1) остановить текущий обход (иначе мерим не сеть, а прежнюю стратегию);
        ///   2) проверить контрольную цель БЕЗ обхода — если она не открылась,
        ///      любой результат ниже ничего не значит;
        ///   3) прогнать список существующим StrategyTester;
        ///   4) победителя подтвердить отдельными заходами: один замер — это
        ///      один замер, и «прошло случайно» выглядит потом как «программа врёт»;
        ///   5) оставить победителя включённым, а если его нет — вернуть прежнее.
        ///
        /// Токен проверяется перед каждой стратегией и передаётся в пробы:
        /// иначе «Отменить» срабатывает через полминуты, пока идёт чужой таймаут.
        /// </summary>
        public static EmergencyOutcome Run(CancellationToken token, Action<string> report)
        {
            EmergencyOutcome outcome = new EmergencyOutcome();
            List<ProbeTarget> targets = Targets();
            outcome.Total = targets.Count;

            if (report == null) report = delegate { };

            Log.Info("WINWS", "аварийный режим: " + Picks.Length + " стратегий, целей " + targets.Count);

            // Чужой winws (служба zapret, забытая копия) забирает трафик на своём
            // приоритете: наш движок «работает», а пакеты идут мимо. Это надо
            // назвать ДО прогона, иначе человек будет винить стратегии.
            string foreign = WinwsSupervisor.DetectForeignWinws();
            if (foreign != null)
            {
                outcome.Warning = "рядом работает чужой движок (" + foreign + ") — он может забирать трафик; " +
                                  "остановите его и повторите";
                report("внимание: " + outcome.Warning);
            }

            using (ZapretService svc = new ZapretService())
            {
                svc.EnsureStrategies();

                // ---- что было до нас: нужно, чтобы вернуть как было
                bool wasRunning = svc.State == ProtectionState.Running;
                string previousId = svc.ActiveStrategyId;
                string previousName = svc.ActiveStrategyName;

                if (wasRunning)
                {
                    report("останавливаю текущий обход, чтобы мерить сеть, а не прежнюю стратегию");
                    try { svc.Stop(); } catch { }

                    // пауза на выгрузку WinDivert: без неё следующая стратегия
                    // стартует в занятый драйвер и «не запускается»
                    if (Wait(token, 1200))
                        return Cancelled(outcome, svc, wasRunning, previousId, previousName, report);
                }

                ConnectivityProbe probe = new ConnectivityProbe();

                // ---- контроль: example.com обязан открываться и БЕЗ обхода
                report("контроль: " + targets[0].Url + " без обхода");
                ProbeResult control = probe.CheckOne(targets[0], TimeoutSec);

                if (token.IsCancellationRequested)
                    return Cancelled(outcome, svc, wasRunning, previousId, previousName, report);

                if (!control.Ok)
                {
                    outcome.Result = EmergencyResult.InvalidMeasurement;
                    outcome.Verdict = VerdictFor(EmergencyResult.InvalidMeasurement, "", 0, targets.Count);
                    outcome.Advice = AdviceFor(EmergencyResult.InvalidMeasurement);
                    outcome.Tried.Add("контроль example.com — " +
                                      (control.Error.Length > 0 ? control.Error : "нет ответа"));
                    report("контроль не открылся: " +
                           (control.Error.Length > 0 ? control.Error : "нет ответа") + " — замер недействителен");
                    Restore(outcome, svc, wasRunning, previousId, previousName, report);
                    return outcome;
                }

                // ---- перебор существующим тестером: он уже умеет запускать,
                // ждать, пробовать и считать счёт. Свой цикл здесь был бы
                // второй правдой о том, что такое «стратегия сработала».
                Baseline.Snapshot baseline = new Baseline.Snapshot();
                baseline.Targets = new List<ProbeTarget>(targets);
                baseline.Total = targets.Count;

                StrategyTester tester = new StrategyTester(svc, probe);
                tester.Progress += report;

                List<StrategyScore> scores = tester.Run(ShortList(), baseline,
                                                       HoldSeconds, TimeoutSec, token);

                foreach (StrategyScore score in scores)
                    outcome.Tried.Add(TriedLine(score));

                if (token.IsCancellationRequested)
                    return Cancelled(outcome, svc, wasRunning, previousId, previousName, report);

                // ---- первый, кто прошёл ВСЕ цели, в порядке списка.
                // Run сортирует по счёту, поэтому порядок восстанавливаем сами:
                // «первая рабочая» должна означать «первая по вероятности»,
                // а не «самая красивая по цифрам».
                List<StrategyScore> passed = new List<StrategyScore>();

                foreach (string id in Picks)
                {
                    StrategyScore score = Find(scores, id);
                    if (score != null && CountsAsWorked(score.OkCount, score.Total))
                        passed.Add(score);
                }

                foreach (StrategyScore score in passed)
                {
                    if (token.IsCancellationRequested)
                        return Cancelled(outcome, svc, wasRunning, previousId, previousName, report);

                    // ---- подтверждение: один замер ничего не доказывает.
                    // DPI мог не успеть, драйвер не встать, маршрут дёрнуться.
                    bool confirmed = tester.Confirm(score, targets, HoldSeconds, TimeoutSec,
                                                    ConfirmRounds, ConfirmRequired, token);

                    if (token.IsCancellationRequested)
                        return Cancelled(outcome, svc, wasRunning, previousId, previousName, report);

                    if (!confirmed)
                    {
                        report("«" + score.Name + "» прошла один раз, но не подтвердилась — пробую следующую");
                        continue;
                    }

                    // ---- применяем: запускаем и проверяем ЕЩЁ РАЗ уже как
                    // рабочее состояние. Подтверждение закончилось остановкой
                    // движка, а человеку нужен включённый обход.
                    string error = svc.Start(score.Id);

                    if (error != null)
                    {
                        report("не удалось включить «" + score.Name + "»: " + error);
                        continue;
                    }

                    if (Wait(token, HoldSeconds * 1000))
                        return Cancelled(outcome, svc, wasRunning, previousId, previousName, report);

                    ProbeReport final = probe.CheckAll(targets, TimeoutSec, 4, token);

                    if (!CountsAsWorked(final.OkCount, final.Total))
                    {
                        report("после включения «" + score.Name + "» прошла " + final.OkCount + "/" + final.Total +
                               " — это уже не рабочее состояние");
                        try { svc.Stop(); } catch { }
                        continue;
                    }

                    outcome.Ok = true;
                    outcome.Result = EmergencyResult.Worked;
                    outcome.StrategyId = score.Id;
                    outcome.StrategyName = score.Name;
                    outcome.Passed = final.OkCount;
                    outcome.Total = final.Total;
                    outcome.Verdict = VerdictFor(EmergencyResult.Worked, score.Name,
                                                 final.OkCount, final.Total);
                    outcome.Advice = AdviceFor(EmergencyResult.Worked);
                    outcome.RestoredTo = "оставлена включённой";

                    Strategy chosen = svc.Strategies.Find(score.Id);
                    Remember(score.Id, chosen != null ? chosen.Engine : "v1", report);

                    Log.Info("WINWS", "аварийный режим: сработала " + score.Id +
                                      " (" + final.OkCount + "/" + final.Total + ")");
                    report(outcome.Verdict);
                    return outcome;
                }

                // ---- ни одна: честный итог и возврат в исходное состояние
                outcome.Result = EmergencyResult.NothingWorked;
                outcome.Verdict = VerdictFor(EmergencyResult.NothingWorked, "", 0, targets.Count);
                outcome.Advice = AdviceFor(EmergencyResult.NothingWorked);
                Restore(outcome, svc, wasRunning, previousId, previousName, report);
                report(outcome.Verdict);
                return outcome;
            }
        }

        /// <summary>
        /// Цели аварийной проверки.
        ///
        /// Контроль первым и обязательным: он отделяет «стратегии не работают»
        /// от «интернета нет». Без него прогон в чужом кафе честно отработает
        /// шесть стратегий и объявит их виноватыми.
        /// </summary>
        public static List<ProbeTarget> Targets()
        {
            return new List<ProbeTarget>
            {
                new ProbeTarget("example", "https://example.com/", true),
                new ProbeTarget("youtube", "https://www.youtube.com/", true),
                new ProbeTarget("discord", "https://discord.com/", true)
            };
        }

        /// <summary>Консольный режим `--emergency`. Код возврата 0 — сработала, 1 — нет.</summary>
        public static int RunCli(string[] args)
        {
            // Отчёт собирается и в память, и в файл.
            //
            // Файл нужен не «на всякий случай»: при перенаправлении вывода
            // (`exe --emergency > log.txt`) консоль пишет кириллицу в OEM-кодировке,
            // и в логе получается «�����». Проверено на этом же exe: файл
            // оказывается cp866, хотя Console.OutputEncoding просили UTF-8.
            // Тот же приём, что у `--own-compat` и `--selftest`: текст пишется
            // в UTF-8 рядом с exe, и он читается одинаково везде.
            StringBuilder log = new StringBuilder();

            Action<string> say = delegate(string line)
            {
                log.AppendLine(line);
                Console.WriteLine(line);
            };

            say("== аварийный режим ==");
            say("короткий список (" + Picks.Length + "):");

            foreach (string id in Picks)
            {
                string reason = ReasonFor(id);
                say("  " + id.PadRight(34) + (reason.Length > 0 ? reason : ""));
            }

            say("");
            say("цели: example.com (контроль), youtube, discord");
            say("на каждую стратегию: запуск, пауза " + HoldSeconds + " с, 3 пробы");
            say("");

            CancellationTokenSource cts = new CancellationTokenSource();

            ConsoleCancelEventHandler onCancel = delegate(object sender, ConsoleCancelEventArgs e)
            {
                // Ctrl+C не должен убивать процесс посреди запущенного winws:
                // иначе движок останется держать WinDivert и фильтр.
                e.Cancel = true;
                cts.Cancel();
            };

            Console.CancelKeyPress += onCancel;

            int code = 1;

            try
            {
                EmergencyOutcome outcome = Run(cts.Token, delegate(string line)
                {
                    say("  " + line);
                });

                say("");
                say("итог:   " + outcome.Verdict);

                if (outcome.Advice.Length > 0) say("совет:  " + outcome.Advice);
                if (outcome.Warning.Length > 0) say("важно:  " + outcome.Warning);
                if (outcome.RestoredTo.Length > 0) say("состояние: " + outcome.RestoredTo);

                code = outcome.Ok ? 0 : 1;
            }
            finally
            {
                Console.CancelKeyPress -= onCancel;
                try { cts.Dispose(); } catch { }

                string path = SaveLog(log.ToString());

                if (path != null)
                {
                    Console.WriteLine();
                    Console.WriteLine("отчёт: " + path);
                }
            }

            return code;
        }

        /// <summary>Отчёт в UTF-8 рядом с exe. null — записать не удалось (это не провал прогона).</summary>
        private static string SaveLog(string text)
        {
            try
            {
                string path = System.IO.Path.Combine(Paths.BaseDir, "emergency.txt");

                // BOM: без него сторонние просмотрщики угадывают кодировку и
                // получают «?» на кириллице — та же причина, что у selftest.txt.
                System.IO.File.WriteAllText(path, text, new System.Text.UTF8Encoding(true));
                return path;
            }
            catch (Exception ex)
            {
                Log.Warn("WINWS", "отчёт аварийного режима не записан: " + ex.Message);
                return null;
            }
        }

        // ------------------------------------------------------------------ helpers

        private static string TriedLine(StrategyScore score)
        {
            string line = score.Name + " — " + score.OkCount + "/" + score.Total +
                          ", счёт " + score.Score;

            if (score.Error.Length > 0) line += " (не запустилась: " + score.Error + ")";
            else if (score.OkCount < score.Total && score.ProbeReasons.Length > 0)
                line += " (" + score.ProbeReasons + ")";

            return line;
        }

        private static StrategyScore Find(List<StrategyScore> scores, string id)
        {
            foreach (StrategyScore s in scores)
                if (string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase)) return s;

            return null;
        }

        /// <summary>
        /// Запомнить выбор. Без этого «сработала и осталась» держится до
        /// перезапуска: человек закрыл окно, а программа снова взяла прежнюю.
        /// </summary>
        private static void Remember(string id, string engine, Action<string> report)
        {
            try
            {
                Settings settings = Settings.Current;
                settings.StrategyId = id;

                // Слот запоминания — по ПРАВИЛУ ПРОЕКТА (StrategyEngineFor):
                // «свой» движок исполняет те же стратегии, что v1, поэтому у них
                // общий слот. Иначе переключение движка меняло бы выбор.
                if (string.Equals(ZapretService.StrategyEngineFor(engine), "v2", StringComparison.OrdinalIgnoreCase))
                    settings.StrategyIdV2 = id;
                else
                    settings.StrategyIdV1 = id;

                settings.Save();

                report("выбор сохранён в настройках: " + id);
            }
            catch (Exception ex)
            {
                // Не повод объявлять прогон провальным: обход уже работает.
                Log.Warn("WINWS", "не удалось сохранить выбранную стратегию: " + ex.Message);
                report("выбор не сохранён в настройках: " + ex.Message);
            }
        }

        /// <summary>Вернуть движок туда, где он был до прогона.</summary>
        private static void Restore(EmergencyOutcome outcome, ZapretService svc,
                                    bool wasRunning, string previousId, string previousName,
                                    Action<string> report)
        {
            try { svc.Stop(); } catch { }

            if (!wasRunning || string.IsNullOrEmpty(previousId))
            {
                outcome.RestoredTo = "обход выключен (как и был до прогона)";
                report(outcome.RestoredTo);
                return;
            }

            string error = svc.Start(previousId);

            if (error != null)
            {
                outcome.RestoredTo = "прежнюю стратегию «" + previousName + "» вернуть не удалось: " + error;
                outcome.Warning = Join(outcome.Warning, "движок остался выключенным");
            }
            else
            {
                outcome.RestoredTo = "возвращена прежняя стратегия «" + previousName + "»";
            }

            report(outcome.RestoredTo);
        }

        private static EmergencyOutcome Cancelled(EmergencyOutcome outcome, ZapretService svc,
                                                  bool wasRunning, string previousId, string previousName,
                                                  Action<string> report)
        {
            outcome.Ok = false;
            outcome.Result = EmergencyResult.Cancelled;
            outcome.Verdict = VerdictFor(EmergencyResult.Cancelled, "", 0, outcome.Total);
            outcome.Advice = AdviceFor(EmergencyResult.Cancelled);

            Restore(outcome, svc, wasRunning, previousId, previousName, report);
            report(outcome.Verdict);
            return outcome;
        }

        /// <summary>Ожидание с отменой. Sleep здесь означал бы «кнопка не работает».</summary>
        private static bool Wait(CancellationToken token, int ms)
        {
            return token.WaitHandle.WaitOne(Math.Max(1, ms));
        }

        private static string Join(string a, string b)
        {
            if (string.IsNullOrEmpty(a)) return b ?? "";
            if (string.IsNullOrEmpty(b)) return a;
            return a + "; " + b;
        }
    }
}
