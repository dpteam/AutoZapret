using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using AutoZapret.Core;

namespace AutoZapret.Zapret
{
    public enum ProtectionState
    {
        Stopped,
        Starting,
        Running,
        Stopping,
        Error
    }

    /// <summary>
    /// Запуск и надзор за winws.exe.
    ///
    /// Принципиальные решения (см. AGENTS.md):
    ///   * запускаем САМИ, не через .bat и не через cmd start — иначе не получим
    ///     ни PID, ни код выхода, ни возможности убить дерево процессов;
    ///   * аргументы передаём массивом (ArgumentList), а не склеенной строкой:
    ///     никаких проблем с кавычками и пробелами в путях;
    ///   * Stop() убивает всё дерево и ЖДЁТ завершения — иначе следующий старт
    ///     упадёт на занятом WinDivert;
    ///   * чужой winws (например, служба zapret от Flowseal) не трогаем молча:
    ///     обнаруживаем и предупреждаем, потому что это частая причина «не работает».
    /// </summary>
    public sealed class WinwsSupervisor : IDisposable
    {
        private readonly EngineLocator _engine;
        private readonly object _gate = new object();

        private Process _process;
        private List<int> _trackedPids = new List<int>();
        private ProtectionState _state = ProtectionState.Stopped;
        private string _lastError;
        private DateTime _startedAt;
        private string _strategyId = "";
        private string _strategyName = "";
        private EngineKind _activeKind;

        /// <summary>
        /// Последние строки, которые напечатал сам winws (stdout+stderr).
        ///
        /// Зачем: winws — единственный, кто знает, почему обход не работает
        /// («windivert open error», «cannot load blob», «bad argument»...).
        /// Раньше stdout уходил в Log.Debug, то есть при обычном уровне Info
        /// был невидим, и в отчётах оставалось только «winws запущен» — при том
        /// что на деле он мог ничего не перехватывать.
        /// </summary>
        private readonly Queue<string> _output = new Queue<string>();
        private const int OutputLimit = 2000;

        /// <summary>Сколько строк stdout уже выведено в Info: защита от потока отладки.</summary>
        private int _outputLines;
        private const int OutputInfoLimit = 60;

        public WinwsSupervisor(EngineLocator engine)
        {
            _engine = engine;
        }

        public event Action<ProtectionState, string> StateChanged;
        public event Action<int> ProcessExited;

        public ProtectionState State { get { lock (_gate) return _state; } }
        public string LastError { get { lock (_gate) return _lastError; } }
        public string StrategyId { get { lock (_gate) return _strategyId; } }
        public string StrategyName { get { lock (_gate) return _strategyName; } }
        public EngineKind ActiveKind { get { lock (_gate) return _activeKind; } }
        public bool IsRunning { get { lock (_gate) return _state == ProtectionState.Running; } }

        public TimeSpan Uptime
        {
            get
            {
                lock (_gate)
                {
                    if (_state != ProtectionState.Running) return TimeSpan.Zero;
                    return DateTime.Now - _startedAt;
                }
            }
        }

        // --------------------------------------------------------------- start

        /// <summary>
        /// Запустить стратегию. Возвращает null при успехе, иначе текст ошибки.
        ///
        /// extraArgs — служебные параметры поверх стратегии (например `--debug=1`,
        /// чтобы winws рассказал, что он делает с пакетами). Одноимённые параметры
        /// из стратегии при этом убираются: два `--debug` winws не поймёт.
        /// </summary>
        public string Start(Strategy strategy, Dictionary<string, string> placeholders,
                            List<string> extraArgs = null, List<string> rawParts = null, EngineKind? requested = null)
        {
            return StartCore(strategy, placeholders, extraArgs, false, false, rawParts, requested);
        }

        /// <summary>
        /// Тело запуска. retried — уже была одна попытка после «фильтр занят»;
        /// второй раз не повторяем, иначе на чужом процессе получится цикл.
        ///
        /// rawParts — имена частей ядрового фильтра по содержимому
        /// (`WinDivertParts.Known`). По умолчанию null: стратегии запускаются
        /// ровно так, как написаны, а сужение фильтра — осознанный выбор того,
        /// кто запускает.
        /// </summary>
        private string StartCore(Strategy strategy, Dictionary<string, string> placeholders,
                                 List<string> extraArgs, bool retried, bool noPriority = false,
                                 List<string> rawParts = null, EngineKind? requested = null)
        {
            if (strategy == null) return "Стратегия не выбрана.";

            lock (_gate)
            {
                if (_state == ProtectionState.Running || _state == ProtectionState.Stopping ||
                    (_state == ProtectionState.Starting && !retried && !noPriority))
                    return "Уже запущено.";
            }

            _engine.Refresh();
            if (!_engine.Ready) return _engine.Problem;

            // Явный выбор исполнителя есть у окна и службы. У автономных проб — родной формат стратегии.
            EngineKind kind = requested ?? (strategy.Engine == "v2" ? EngineKind.V2 : EngineKind.V1);
            if (kind == EngineKind.Own || (kind != EngineKind.V2 && strategy.Engine == "v2"))
                return "Формат стратегии несовместим с выбранным движком.";

            if (!_engine.IsAvailable(kind))
                return _engine.UnavailableReason(kind);

            string exePath = _engine.ExePath(kind);
            if (exePath == null) return _engine.UnavailableReason(kind);

            // чужой winws — частая причина «не работает»
            string foreign = DetectForeignWinws();
            if (foreign != null)
            {
                Log.Warn("WINWS", "обнаружен чужой winws: " + foreign);
                return "Уже работает другой winws (например, служба zapret). Остановите его: sc stop zapret";
            }

            // Остатки НАШЕГО же winws держат фильтр WinDivert и не дают новому
            // стартовать: winws честно отвечает «A copy of winws is already
            // running with the same filter» и выходит с кодом 1.
            //
            // Приходит это от аварийного завершения, двойного старта или
            // убитого процесса, у которого остались дети. Убираем по ПУТИ к
            // exe, а не по имени: чужой winws из установки Flowseal может
            // жить рядом и трогать его нельзя.
            int leftovers = KillOwnWinws("перед запуском");

            if (leftovers > 0)
            {
                Log.Warn("WINWS", "снято своих winws перед стартом: " + leftovers);
                Thread.Sleep(500);      // драйверу нужно мгновение
            }

            List<string> args = strategy.BuildArguments(placeholders);

            // ---- стратегия v1 под движком v2
            //
            // zapret 2 не понимает `--dpi-desync*`: у него `--lua-desync*`.
            // Раньше такая стратегия просто не запускалась, и человек видел
            // «движок не стартовал» без причины.
            //
            // Переводим — но только если перевод ПОЛНЫЙ. Если хоть один
            // аргумент перевести нельзя, отказываемся целиком: частично
            // переведённая стратегия запускается и молча ничего не делает,
            // и виноватым окажется движок.
            if (kind == EngineKind.V2 && string.Equals(strategy.Engine, "v1", StringComparison.OrdinalIgnoreCase))
            {
                Dictionary<string, string> blobs = V2Converter.LoadBlobs(_engine.LuaDir);
                V2Conversion converted = V2Converter.Convert(args, blobs, strategy.Name, _engine.LuaDir);

                if (!converted.Ok)
                {
                    Log.Warn("WINWS", "стратегия v1 не переводится на zapret 2: " + converted.Reason);
                    return "эта стратегия не переводится на zapret 2 — " + converted.Reason +
                           ". Выберите стратегию из набора v2 или переключитесь на движок zapret 1";
                }

                Log.Info("WINWS", "стратегия v1 переведена в v2: " + converted.Args.Count + " аргументов");
                args = converted.Args;
            }

            if (extraArgs != null && extraArgs.Count > 0) args = MergeArgs(args, extraArgs);

            // ---- ядровый фильтр по содержимому пакета (--wf-raw-part)
            //
            // Проверяем ДО запуска и отказываемся целиком, если части не
            // годятся: фильтр, которого нет, выглядит как «обход включён, а
            // сайт не открывается», и искать причину будут в стратегии.
            string partsError;
            List<string> partArgs = WinDivertParts.BuildArgs(rawParts, out partsError);

            if (partArgs == null)
            {
                Log.Error("WINWS", "части фильтра WinDivert: " + partsError);
                SetState(ProtectionState.Error, partsError);
                return partsError;
            }

            if (partArgs.Count > 0)
            {
                if (!_engine.SupportsOption(kind, WinDivertParts.Option))
                {
                    // Флаг, которого нет в движке, — это отказ запуска, а не
                    // игнор. Не передаём, но и молчать нельзя: человек включил
                    // ядровый фильтр, а его не применили.
                    Log.Warn("WINWS", "движок " + kind + " не знает " + WinDivertParts.Option +
                                      " — фильтр по содержимому не применён");
                }
                else
                {
                    bool addedParts;
                    args = WinDivertParts.Apply(args, partArgs, out addedParts);

                    if (addedParts)
                        Log.Info("WINWS", "фильтр по содержимому: частей " + partArgs.Count);
                    else
                        Log.Warn("WINWS", "стратегия уже задаёт --wf-raw/--wf-raw-part — " +
                                          "свои части не добавлены");
                }
            }

            args = ApplyWinDivertPriority(kind, args, noPriority, out bool priorityAdded);

            Log.Info("WINWS", "старт " + kind + " стратегии '" + strategy.Name + "', аргументов: " + args.Count);

            try
            {
                SetState(ProtectionState.Starting, null);
                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    WorkingDirectory = _engine.BinDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    // net48: ArgumentList нет, только строка. Квотируем сами.
                    Arguments = CommandLine.Build(args)
                };

                Log.Debug("WINWS", "cmdline: " + psi.Arguments);

                ClearOutput();

                Process proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
                proc.OutputDataReceived += (s, e) => OnOutput(e.Data, false);
                proc.ErrorDataReceived += (s, e) => OnOutput(e.Data, true);
                proc.Exited += OnProcessExited;

                if (!proc.Start()) throw new InvalidOperationException("Не удалось запустить движок.");
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();

                lock (_gate)
                {
                    _process = proc;
                    _trackedPids = new List<int> { proc.Id };
                    _startedAt = DateTime.Now;
                    _strategyId = strategy.Id;
                    _strategyName = strategy.Name;
                    _activeKind = kind;
                }

                // запоминаем как свой, чтобы проверки не принимали его за чужой
                RememberOwn(proc.Id);

                // winws умирает сразу, если аргументы неверные — даём ему шанс
                if (proc.WaitForExit(700))
                {
                    int code = SafeExitCode(proc);

                    // Отдельный, очень частый случай: фильтр уже занят другим
                    // winws. По коду это тот же «1», что и неверные аргументы,
                    // но лечится не правкой стратегии, а снятием остатка.
                    string output = AllOutputText();

                    if (output.IndexOf("already running with the same filter",
                                       StringComparison.OrdinalIgnoreCase) >= 0 &&
                        !retried)
                    {
                        Log.Warn("WINWS", "фильтр занят другим winws — снимаю свои и пробую ещё раз");

                        lock (_gate) { _process = null; _trackedPids.Clear(); }
                        ForgetOwn(proc.Id);

                        if (KillOwnWinws("фильтр был занят") > 0) Thread.Sleep(600);

                        // повторяем ровно один раз: если и теперь занято,
                        // значит это ЧУЖОЙ процесс, и его трогать нельзя
                        return StartCore(strategy, placeholders, extraArgs, true, noPriority, rawParts, kind);
                    }

                    // Приоритет фильтра — новая опция, и её совместимость с
                    // конкретной сборкой движка ничем не гарантирована: наличие
                    // строки в exe не значит, что комбинация запустится. Если
                    // движок отказал сразу, повторяем БЕЗ приоритета: обход
                    // важнее, чем защита от чужого перехватчика. Ровно один раз.
                    if (priorityAdded && !noPriority)
                    {
                        Log.Warn("WINWS", "движок отказал с --wf-priority=" + WinDivertPriority +
                                          " (код " + code + ") — пробую без него");

                        lock (_gate) { _process = null; _trackedPids.Clear(); }
                        ForgetOwn(proc.Id);

                        return StartCore(strategy, placeholders, extraArgs, retried, true, rawParts, kind);
                    }

                    string msg = "winws завершился сразу (код " + code + "). Проверьте аргументы стратегии.";
                    Log.Error("WINWS", msg);
                    lock (_gate) { _process = null; _trackedPids.Clear(); }
                    SetState(ProtectionState.Error, msg);
                    return msg;
                }

                SetState(ProtectionState.Running, null);
                Log.Info("WINWS", "winws запущен, pid=" + proc.Id + ", стратегия=" + strategy.Name);
                return null;
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == ErrorElevationRequired)
            {
                // winws.exe имеет манифест requireAdministrator. Без прав Windows
                // отказывает ДО запуска, и пользователь видел сырой текст
                // «Запрошенная операция требует повышения» без единого намёка,
                // что делать. Это не ошибка движка, а нехватка прав.
                string message = "нужны права администратора: без них winws.exe не запускается. " +
                                 "Перезапустите AutoZapret от имени администратора.";

                Log.Warn("WINWS", "старт отклонён: " + message);
                SetState(ProtectionState.Error, message);
                return message;
            }
            catch (Exception ex)
            {
                Log.Exception("WINWS", "старт", ex);
                SetState(ProtectionState.Error, ex.Message);
                return ex.Message;
            }
        }

        /// <summary>
        /// Приоритет нашего фильтра WinDivert.
        ///
        /// Зачем он вообще нужен. WinDivert отдаёт пакет только ОДНОМУ
        /// обработчику на каждом уровне приоритета: сначала самому высокому,
        /// и только его инъекции уходят следующему. При равных приоритетах
        /// («0» по умолчанию) порядок не определён — именно поэтому чужой
        /// winws (служба zapret, забытый экземпляр) молча забирает трафик,
        /// а наш движок при этом «работает» и ничего не делает.
        ///
        /// 2000 — не выдумка: столько же ставит штатный blockcheck zapret2
        /// (`--wf-priority=2000` в blockcheck2.sh), и это внутри допустимого
        /// диапазона -30000..30000. Значение меньше максимума намеренно:
        /// инструмент, которому действительно нужен трафик раньше нас,
        /// может подняться выше и забрать его.
        /// </summary>
        public const int WinDivertPriority = 2000;

        /// <summary>
        /// Подставить приоритет фильтра, если движок его понимает.
        ///
        /// Опция появилась в winws2 сравнительно недавно, поэтому сначала
        /// спрашиваем сам бинарник (см. EngineLocator.SupportsOption):
        /// передать незнакомый флаг — значит получить отказ запуска вместо
        /// обхода. У v1 (winws.exe) такой опции нет никогда, поэтому там
        /// ничего не трогаем.
        ///
        /// Если стратегия уже задаёт приоритет сама — уважаем её выбор.
        /// </summary>
        private List<string> ApplyWinDivertPriority(EngineKind kind, List<string> args,
                                                   bool disabled, out bool added)
        {
            added = false;

            if (disabled) return args;

            bool supported = kind == EngineKind.V2 &&
                             _engine.SupportsOption(EngineKind.V2, "--wf-priority");

            List<string> result = AddPriorityFlag(args, supported, out added);

            if (added) Log.Debug("WINWS", "фильтр WinDivert: приоритет " + WinDivertPriority);

            return result;
        }

        /// <summary>
        /// Чистая часть подстановки приоритета — без движка и без файлов,
        /// чтобы её можно было проверить selftest-ом.
        ///
        /// Правила: флаг не ставится, если движок его не знает; не ставится,
        /// если стратегия уже задала приоритет сама (иначе получится два
        /// разных значения одного параметра); ставится первым, потому что
        /// это глобальный параметр winws, а не свойство профиля.
        /// </summary>
        public static List<string> AddPriorityFlag(List<string> args, bool supported, out bool added)
        {
            added = false;

            List<string> source = args ?? new List<string>();

            if (!supported) return source;

            foreach (string a in source)
            {
                if (a != null && a.StartsWith("--wf-priority", StringComparison.OrdinalIgnoreCase))
                    return source;
            }

            List<string> result = new List<string>(source.Count + 1);
            result.Add("--wf-priority=" + WinDivertPriority);
            result.AddRange(source);

            added = true;

            return result;
        }

        /// <summary>
        /// Добавить служебные аргументы к аргументам стратегии.
        ///
        /// `--debug=N` из extra заменяет такой же из стратегии (в v2 он всегда
        /// `--debug=0`, и без замены мы бы не получили ни одной строки). Сами
        /// служебные аргументы ставим в начало: глобальные параметры winws
        /// действуют на все профили независимо от места.
        /// </summary>
        private static List<string> MergeArgs(List<string> args, List<string> extra)
        {
            List<string> result = new List<string>(args);

            foreach (string e in extra)
            {
                int eq = e.IndexOf('=');
                string name = eq > 0 ? e.Substring(0, eq) : e;

                // убираем прежние значения того же параметра
                for (int i = result.Count - 1; i >= 0; i--)
                {
                    string a = result[i];

                    if (string.Equals(a, name, StringComparison.OrdinalIgnoreCase) ||
                        a.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
                    {
                        result.RemoveAt(i);
                    }
                }
            }

            result.InsertRange(0, extra);
            return result;
        }

        /// <summary>
        /// Вывод winws. Первые строки — в Info (их видно в обычном логе), дальше —
        /// в Debug, чтобы включённый `--debug` не превратил лог в мешанину.
        /// Строки с явной ошибкой всегда идут в Warn.
        /// </summary>
        private void OnOutput(string line, bool stderr)
        {
            if (string.IsNullOrEmpty(line)) return;

            // Log сам склеивает многострочное, но один \r от cygwin ломает вывод
            string clean = line.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (clean.Length == 0) return;

            if (clean.Length > 300) clean = clean.Substring(0, 300) + "…";

            lock (_gate)
            {
                _output.Enqueue(clean);
                while (_output.Count > OutputLimit) _output.Dequeue();
                _outputLines++;
            }

            bool complaint = LooksLikeComplaint(clean);

            if (stderr || complaint) Log.Warn("WINWS", clean);
            else if (_outputLines <= OutputInfoLimit) Log.Info("WINWS", clean);
            else Log.Debug("WINWS", clean);
        }

        /// <summary>
        /// winws пишет и обычную болтовню, и настоящие причины отказа в один поток.
        /// Эти слова — маркер «здесь проблема», их нельзя прятать в Debug.
        /// </summary>
        private static bool LooksLikeComplaint(string line)
        {
            string[] markers = { "error", "fail", "cannot", "can't", "unable", "denied",
                                 "invalid", "bad ", "not found", "no such", "refused" };

            foreach (string m in markers)
                if (line.IndexOf(m, StringComparison.OrdinalIgnoreCase) >= 0) return true;

            return false;
        }

        private void ClearOutput()
        {
            lock (_gate)
            {
                _output.Clear();
                _outputLines = 0;
            }
        }

        /// <summary>
        /// Последние строки вывода движка — для отчёта и для объяснения
        /// «стратегия дала 0/4». Пустой список означает, что winws молчал:
        /// это тоже ответ (аргументы приняты, но фильтр ничего не поймал).
        /// </summary>
        public List<string> RecentOutput(int maxLines = 20)
        {
            lock (_gate)
            {
                List<string> all = new List<string>(_output);
                int from = Math.Max(0, all.Count - Math.Max(1, maxLines));
                return all.GetRange(from, all.Count - from);
            }
        }

        /// <summary>
        /// Весь вывод движка одной строкой — для поиска известных сообщений.
        ///
        /// winws говорит «A copy of winws is already running with the same
        /// filter» и выходит с кодом 1: по коду это неотличимо от неверных
        /// аргументов, а лечится совершенно иначе.
        /// </summary>
        private string AllOutputText()
        {
            lock (_gate) return string.Join("\n", _output.ToArray());
        }

        /// <summary>
        /// Слить весь накопленный вывод в файл. Нужно для отладочного прогона:
        /// в логе живут только первые строки, а разбираться приходится по всем.
        /// </summary>
        public bool SaveOutput(string path)
        {
            try
            {
                string dir = System.IO.Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !System.IO.Directory.Exists(dir))
                    System.IO.Directory.CreateDirectory(dir);

                List<string> all;
                lock (_gate) all = new List<string>(_output);

                System.IO.File.WriteAllLines(path, all.ToArray(), new System.Text.UTF8Encoding(false));
                return true;
            }
            catch (Exception ex)
            {
                Log.Exception("WINWS", "сохранение вывода движка", ex);
                return false;
            }
        }

        /// <summary>Код Windows «требуется повышение прав».</summary>

        /// <summary>Код Windows «требуется повышение прав».</summary>
        public const int ErrorElevationRequired = 740;

        /// <summary>Требует ли ошибка повышения прав. Нужно UI, чтобы предложить перезапуск.</summary>
        public static bool IsElevationError(string error)
        {
            if (string.IsNullOrEmpty(error)) return false;
            return error.IndexOf("прав администратора", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // ---------------------------------------------------------------- stop

        /// <summary>Остановить. Ждёт завершения, чтобы WinDivert освободился.</summary>
        public bool Stop()
        {
            Process proc;
            List<int> pids;

            lock (_gate)
            {
                if (_state == ProtectionState.Stopped) return true;
                proc = _process;
                pids = new List<int>(_trackedPids);
                _state = ProtectionState.Stopping;
            }
            RaiseState(ProtectionState.Stopping, null);

            Log.Info("WINWS", "остановка winws");

            try
            {
                if (proc != null && !proc.HasExited)
                {
                    // Process.Kill(entireProcessTree) появился только в .NET Core 3+.
                    // В net48 дерево убиваем через taskkill /T.
                    KillTree(proc.Id);

                    if (!proc.WaitForExit(3000))
                    {
                        Log.Warn("WINWS", "winws не завершился за 3 с, добиваю");
                        try { proc.Kill(); } catch { }
                        proc.WaitForExit(1000);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn("WINWS", "остановка: " + ex.Message);
            }

            // добиваем всё, что осталось от дерева
            foreach (int pid in pids) TryKillPid(pid);

            // И проверяем по ПУТИ, а не по PID: после аварии или двойного
            // старта могут остаться наши winws, которых нет в списке PID-ов.
            // Они держат фильтр и ломают следующий запуск.
            int leftovers = KillOwnWinws("после остановки");

            if (leftovers > 0)
                Log.Warn("WINWS", "добито своих winws после остановки: " + leftovers);

            // даём драйверу выгрузиться
            Thread.Sleep(300);

            foreach (int pid in pids) ForgetOwn(pid);

            lock (_gate)
            {
                _process = null;
                _trackedPids.Clear();
                _strategyId = "";
                _strategyName = "";
            }

            SetState(ProtectionState.Stopped, null);
            Log.Info("WINWS", "winws остановлен");
            return true;
        }

        // ------------------------------------------------------------- helpers

        private void OnProcessExited(object sender, EventArgs e)
        {
            Process proc = sender as Process;
            int code = SafeExitCode(proc);

            try { if (proc != null) ForgetOwn(proc.Id); } catch { }

            lock (_gate)
            {
                if (_state == ProtectionState.Stopping || _state == ProtectionState.Stopped || !ReferenceEquals(_process, proc)) return;
                _process = null;
                _trackedPids.Clear();
            }

            Log.Warn("WINWS", "winws завершился сам, код " + code);
            SetState(code == 0 ? ProtectionState.Stopped : ProtectionState.Error,
                     code == 0 ? null : "winws завершился с кодом " + code);

            Action<int> handler = ProcessExited;
            if (handler != null) { try { handler(code); } catch { } }
        }

        private static int SafeExitCode(Process proc)
        {
            try { return proc == null ? -1 : proc.ExitCode; }
            catch { return -1; }
        }

        private void TryKillPid(int pid)
        {
            try
            {
                using (Process p = Process.GetProcessById(pid))
                {
                    if (!p.HasExited) p.Kill();
                }
            }
            catch { /* уже умер */ }
        }

        /// <summary>
        /// Убивает процесс вместе со всем деревом.
        /// Process.Kill(entireProcessTree) есть только в .NET Core 3+, поэтому в net48
        /// используем taskkill /T /F — он делает ровно это и не требует P/Invoke.
        /// </summary>
        private static void KillTree(int pid)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = "taskkill",
                    Arguments = "/PID " + pid + " /T /F",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using (Process killer = Process.Start(psi))
                {
                    if (killer != null)
                    {
                        killer.WaitForExit(5000);
                        string output = killer.StandardOutput.ReadToEnd();
                        if (!string.IsNullOrEmpty(output)) Log.Debug("WINWS", "taskkill: " + output.Trim());
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn("WINWS", "taskkill /T не сработал: " + ex.Message);
            }
        }

        /// <summary>
        /// Свои PID-ы, запущенные нами же. Нужно, чтобы «чужой winws» не находил
        /// наш собственный: иначе проверка готовности блокирует подбор стратегий,
        /// когда обход уже включён.
        /// </summary>
        private static readonly HashSet<int> OwnPids = new HashSet<int>();
        private static readonly object OwnGate = new object();

        private static void RememberOwn(int pid)
        {
            lock (OwnGate) OwnPids.Add(pid);
        }

        private static void ForgetOwn(int pid)
        {
            lock (OwnGate) OwnPids.Remove(pid);
        }

        private static bool IsOwn(int pid)
        {
            lock (OwnGate) return OwnPids.Contains(pid);
        }

        /// <summary>
        /// Запущен ли процесс из НАШЕГО каталога движка.
        ///
        /// По имени процесса судить нельзя: winws.exe от службы Flowseal
        /// называется так же. Путь к exe — единственный признак, по которому
        /// можно отличить «наш» от «чужого», не убивая чужое.
        /// </summary>
        private static bool IsOurEnginePath(Process p)
        {
            try
            {
                return IsOurEngineExe(p.MainModule.FileName);
            }
            catch
            {
                // нет прав на MainModule — не гадаем, считаем чужим
                return false;
            }
        }

        /// <summary>
        /// Лежит ли этот exe в НАШЕМ каталоге движка.
        ///
        /// Отдельный метод от Process-версии, чтобы правило можно было
        /// проверить без запуска процессов: ошибка здесь стоит дорого —
        /// либо мы не убьём свой зависший winws, либо убьём чужой.
        /// </summary>
        public static bool IsOurEngineExe(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;

            try
            {
                string dir = Core.Paths.EngineBinDir;
                if (!dir.EndsWith("\\", StringComparison.Ordinal)) dir += "\\";

                return path.StartsWith(dir, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Убить НАШИ winws/winws2 по пути к exe, не по PID.
        ///
        /// Зачем не по PID: PID-метка живёт только пока процесс помнит наша
        /// программа. После аварийного завершения, двойного старта или
        /// убийства родителя остаётся процесс, который держит фильтр
        /// WinDivert, но никому не известен. winws тогда отвечает «A copy of
        /// winws is already running with the same filter» и выходит с кодом 1 —
        /// а со стороны это «обход не включается, хотя всё выключено».
        ///
        /// Чужие процессы не трогаем: фильтр по пути к exe.
        /// </summary>
        public static int KillOwnWinws(string reason)
        {
            int killed = 0;

            foreach (string name in new[] { "winws", "winws2" })
            {
                Process[] all;

                try { all = Process.GetProcessesByName(name); }
                catch { continue; }

                foreach (Process p in all)
                {
                    try
                    {
                        int pid = p.Id;

                        if (!IsOwn(pid) && !IsOurEnginePath(p)) continue;

                        KillTree(pid);
                        ForgetOwn(pid);

                        killed++;
                        Log.Warn("WINWS", "снят свой " + name + " pid=" + pid + " (" + reason + ")");
                    }
                    catch (Exception ex)
                    {
                        Log.Debug("WINWS", "не смог снять " + name + ": " + ex.Message);
                    }
                    finally
                    {
                        try { p.Dispose(); } catch { }
                    }
                }
            }

            return killed;
        }

        /// <summary>
        /// Ищет ЧУЖОЙ запущенный winws/winws2. Возвращает описание или null.
        /// Нужно, чтобы не гадать, почему «не работает»: чаще всего виновата служба zapret.
        ///
        /// Свои процессы (которые мы сами запустили) не считаются чужими — иначе
        /// при включённом обходе любая проверка пыталась бы его «остановить».
        /// </summary>
        public static string DetectForeignWinws()
        {
            try
            {
                List<string> descr = new List<string>();

                foreach (string name in new[] { "winws", "winws2" })
                {
                    Process[] all = Process.GetProcessesByName(name);
                    foreach (Process p in all)
                    {
                        try
                        {
                            int pid = p.Id;

                            // Свой — по PID-метке ИЛИ по пути к exe. Второе важно:
                            // после аварийного завершения PID-метка теряется, и
                            // остаток нашего же winws выглядел бы «чужим» —
                            // программа отказывалась бы запускаться, ссылаясь на
                            // службу zapret, которой нет.
                            if (IsOwn(pid) || IsOurEnginePath(p)) continue;

                            descr.Add(name + " pid " + pid + OwnerSuffix(p));
                        }
                        catch { descr.Add(name + " pid ?"); }
                        finally { try { p.Dispose(); } catch { } }
                    }
                }

                return descr.Count == 0 ? null : string.Join(", ", descr.ToArray());
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Откуда взят чужой winws — путь к exe, чтобы человек понимал, что
        /// именно останавливать. «winws pid 1234» без пути бесполезен: служба
        /// zapret, портативная сборка и случайно запущенный .bat выглядят
        /// одинаково, а лечатся по-разному.
        ///
        /// Путь читается через MainModule, а он требует прав: у чужого процесса
        /// из-под администратора без прав доступа будет отказ. Поэтому пусто,
        /// а не исключение — сообщение о чужом winws важнее подробности.
        /// </summary>
        private static string OwnerSuffix(Process p)
        {
            try
            {
                string path = p.MainModule == null ? null : p.MainModule.FileName;

                if (string.IsNullOrEmpty(path)) return "";

                return " (" + path + ")";
            }
            catch
            {
                return "";
            }
        }

        /// <summary>
        /// Другие известные перехватчики, которые тоже открывают WinDivert.
        ///
        /// Зачем: `DetectForeignWinws` ищет ровно `winws`/`winws2`, потому что
        /// по имени их и надо останавливать. Но WinDivert — общий драйвер, и
        /// его держат сторонние обходчики. При равных приоритетах пакет уходит
        /// только одному из нас, и наш движок «работает», не получая трафика.
        /// С `--wf-priority=2000` мы забираем пакеты первыми, но человеку всё
        /// равно полезно знать, что рядом работает второй обходчик: он может
        /// сам мешать, и его служба поднимется снова после перезагрузки.
        ///
        /// Список намеренно короткий и по точным именам процессов: любое
        /// расширение списка — это риск ложного предупреждения, а
        /// предупреждения, которые срабатывают зря, перестают читать.
        /// </summary>
        private static readonly string[] OtherDiverters =
        {
            "goodbyedpi",       // GoodbyeDPI — тот же WinDivert
            "spoofdpi",
            "byedpi",
            "ciadpi"
        };

        /// <summary>
        /// Найти работающие сторонние перехватчики. Пустая строка — никого нет.
        /// Ничего не останавливает и не блокирует.
        /// </summary>
        public static string DetectOtherDiverters()
        {
            List<string> found = new List<string>();

            foreach (string name in OtherDiverters)
            {
                try
                {
                    Process[] all = Process.GetProcessesByName(name);

                    foreach (Process p in all)
                    {
                        try { found.Add(name + " pid " + p.Id + OwnerSuffix(p)); }
                        catch { found.Add(name + " pid ?"); }
                        finally { try { p.Dispose(); } catch { } }
                    }
                }
                catch { }
            }

            return found.Count == 0 ? "" : string.Join(", ", found.ToArray());
        }

        /// <summary>
        /// Есть ли ЛЮБОЙ winws/winws2 — включая наш собственный.
        ///
        /// Не через DetectForeignWinws: тот отфильтровывает наши PID-ы, и на
        /// вопросе «работает ли движок вообще» дал бы ложное «нет». Именно на
        /// этой путанице счёт стратегии терял все 20 баллов за процесс.
        /// </summary>
        public static bool AnyWinwsRunning()
        {
            try
            {
                foreach (string name in new[] { "winws", "winws2" })
                {
                    Process[] all = Process.GetProcessesByName(name);
                    bool any = all.Length > 0;
                    foreach (Process p in all) { try { p.Dispose(); } catch { } }
                    if (any) return true;
                }
            }
            catch { }

            return false;
        }

        private void SetState(ProtectionState state, string error)
        {
            lock (_gate)
            {
                _state = state;
                _lastError = error;
            }
            RaiseState(state, error);
        }

        private void RaiseState(ProtectionState state, string error)
        {
            Action<ProtectionState, string> handler = StateChanged;
            if (handler != null) { try { handler(state, error); } catch { } }
        }

        public void Dispose()
        {
            try { Stop(); } catch { }
        }
    }

    /// <summary>
    /// Ядровый фильтр WinDivert по СОДЕРЖИМОМУ пакета (`--wf-raw-part=@файл`).
    ///
    /// ЗАЧЕМ ЭТО НУЖНО.
    /// Фильтр по портам winws собирает так (nfq/nfqws.c, `wf_make_filter`): для
    /// исходящих добавляется `(!tcp or tcp.Syn or tcp.Rst or tcp.Fin or
    /// tcp.PayloadLength>0)`. То есть на `--wf-tcp=443` в user mode уходит
    /// КАЖДЫЙ исходящий пакет с данными: загрузка файла, отправка сообщения,
    /// отдача экрана. Каждый такой пакет копируется в процесс, разбирается и
    /// возвращается обратно — отсюда просадка именно исходящей скорости
    /// (входящие подтверждения мелкие и под условие не попадали).
    ///
    /// С `--wf-raw-part` решение принимает ЯДРО: в user mode попадают только
    /// пакеты нужной формы, остальное отбрасывается до копирования. Это не
    /// оптимизация «на всякий случай», а разница «до 100 % ядра против ~0»
    /// (docs/windows.md апстрима).
    ///
    /// ПОЧЕМУ ФАЙЛЫ, А НЕ СТРОКИ В КОДЕ.
    /// Синтаксис фильтра WinDivert не наш: он описан в документации драйвера,
    /// а готовые рабочие примеры лежат в самом zapret
    /// (`init.d/windivert.filter.examples/`). Держать его в `assets/windivert`
    /// — то же решение, что и «стратегии в JSON»: новая часть фильтра это файл,
    /// а не ветка `if` в коде. И менять её можно, не пересобирая программу.
    ///
    /// ГРАНИЦЫ ЯЗЫКА (важно, чтобы не «улучшить» файлы).
    /// В WinDivert НЕТ побитовых операций — автор прямо пишет: «windivert cannot
    /// filter by bit fields, lacks shift and bitwise logic operations». Поэтому
    /// long header у QUIC проверяется диапазоном `Payload[0]>=0xC0 and
    /// Payload[0]<0xD0`, а не `Payload[0] and 0x80 != 0`: второе просто не
    /// соберётся, и фильтр не откроется. По той же причине в файлах нет
    /// комментариев — язык их не знает, а содержимое подставляется в выражение
    /// дословно.
    ///
    /// ПРО ЛИМИТ 16 КБ.
    /// winws собирает итоговый фильтр в буфер `char windivert_filter[16384]`
    /// (nfq/nfqws.c) и переполнение не проверяет: `snprintf`/`strncat` обрезают
    /// МОЛЧА. Обрезанный фильтр открывается и ловит не то, а выглядит это как
    /// «обход включён, а сайт не открывается». Поэтому длину считаем сами и
    /// отказываемся запускаться с внятным текстом.
    /// </summary>
    public static class WinDivertParts
    {
        /// <summary>Имя опции. `@` перед путём означает «читать фильтр из файла».</summary>
        public const string Option = "--wf-raw-part";

        /// <summary>
        /// Лимит итогового фильтра — ровно размер буфера winws
        /// (`windivert_filter[16384]` в nfq/nfqws.c). Не круглое число «на глаз».
        /// </summary>
        public const int MaxFilterLength = 16384;

        /// <summary>
        /// Запас под служебную часть фильтра, которую дописывает сам winws:
        /// пролог `!impostor and !loopback`, `ifIdx`, `ip`/`ipv6` и ветку
        /// портов из `--wf-tcp`/`--wf-udp`.
        ///
        /// Наши части лежат в ТОМ ЖЕ буфере, поэтому «16 КБ частей» — это уже
        /// переполнение. Реальные части занимают сотни байт, так что запас в
        /// 2 КБ ничего не ограничивает на практике и срабатывает только тогда,
        /// когда фильтр действительно упёрся в потолок.
        /// </summary>
        public const int ServiceReserve = 2048;

        public const string Stun = "stun";
        public const string Quic = "quic";
        public const string DiscordMedia = "discord-media";
        public const string TlsClientHello = "tls-clienthello";

        /// <summary>
        /// Белый список имён. Имя может прийти из настроек или из чужого файла,
        /// а `..\..\Windows\System32\drivers\etc\hosts` превращает «фильтр» в
        /// «прочитай произвольный файл» — поэтому только эти четыре.
        /// </summary>
        public static readonly string[] Known =
        {
            Stun,
            Quic,
            DiscordMedia,
            TlsClientHello
        };

        /// <summary>Каталог с частями фильтров. Едет в пакет вместе с exe.</summary>
        public static string Dir
        {
            get { return Path.Combine(Paths.BaseDir, "assets", "windivert"); }
        }

        public static bool IsKnown(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;

            foreach (string known in Known)
                if (string.Equals(known, name, StringComparison.OrdinalIgnoreCase)) return true;

            return false;
        }

        /// <summary>Путь к файлу части. null — имя не из белого списка.</summary>
        public static string FilePath(string name)
        {
            return FilePath(Dir, name);
        }

        /// <summary>То же с явным каталогом: нужно проверкам, которые подменяют каталог.</summary>
        public static string FilePath(string dir, string name)
        {
            if (!IsKnown(name)) return null;

            return Path.Combine(dir, name + ".txt");
        }

        /// <summary>
        /// Склеить части через ` and `.
        ///
        /// Чистая функция, без диска и без движка: по ней считается длина, и
        /// её проверяет selftest. Пробелы по краям срезаются (в файлах перевод
        /// строки в конце, и без Trim() вышло бы `a\n and b`), пустые части
        /// пропускаются.
        ///
        /// Склеиваем через `and`, хотя winws объединяет части через `or`
        /// (`wf_make_filter`): здесь это проверка ФОРМЫ и оценка РАЗМЕРА, а не
        /// сборка фильтра движка. По длине `and` и `or` отличаются на символ,
        /// то есть потолок от этого не меняется.
        /// </summary>
        public static string JoinParts(IEnumerable<string> parts)
        {
            if (parts == null) return "";

            List<string> kept = new List<string>();

            foreach (string part in parts)
            {
                if (part == null) continue;

                string trimmed = part.Trim();
                if (trimmed.Length == 0) continue;

                kept.Add(trimmed);
            }

            return string.Join(" and ", kept.ToArray());
        }

        /// <summary>
        /// Длиннее ли фильтр, чем помещается в буфер winws.
        ///
        /// Строго больше: 16384 символа — это ровно размер буфера, а последний
        /// байт нужен под завершающий ноль.
        /// </summary>
        public static bool TooLong(string filter)
        {
            return filter != null && filter.Length > MaxFilterLength;
        }

        /// <summary>
        /// Прочитать часть фильтра. Ошибка — текстом, а не молчаливым пропуском:
        /// «фильтра нет» и «фильтр не тот» лечатся по-разному, и человек,
        /// включивший ядровый фильтр, обязан узнать, что его не применили.
        /// </summary>
        public static bool TryLoad(string name, out string text, out string error)
        {
            return TryLoadFrom(Dir, name, out text, out error);
        }

        /// <summary>То же с явным каталогом — чтобы проверять «файла нет» без порчи assets.</summary>
        public static bool TryLoadFrom(string dir, string name, out string text, out string error)
        {
            text = null;
            error = null;

            string path = FilePath(dir, name);

            if (path == null)
            {
                error = "неизвестный фильтр WinDivert '" + name + "'. Допустимые: " +
                        string.Join(", ", Known);
                return false;
            }

            if (!File.Exists(path))
            {
                error = "нет файла фильтра WinDivert: " + path +
                        " — фильтр не передан, а не проигнорирован";
                return false;
            }

            try
            {
                text = File.ReadAllText(path);
            }
            catch (Exception ex)
            {
                error = "не удалось прочитать фильтр WinDivert " + path + ": " + ex.Message;
                return false;
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                // Пустой файл — это не «фильтра нет», а ОТКАЗ запуска движка:
                // load_file_nonempty() в nfqws.c на пустом файле делает exit(1).
                // Снаружи выглядело бы как «стратегия не работает».
                error = "файл фильтра WinDivert пуст: " + path +
                        " — на пустой части winws не запускается";
                return false;
            }

            if (text.Length > MaxFilterLength)
            {
                error = "часть фильтра WinDivert " + path + " длиннее " + MaxFilterLength +
                        " символов (" + text.Length + ") — winws обрежет её молча";
                return false;
            }

            return true;
        }

        /// <summary>
        /// Аргументы `--wf-raw-part=@путь` для выбранных частей.
        ///
        /// null + error означает отказ: неизвестное имя, нет файла, пустой файл
        /// или фильтр не влезает в буфер. Пустой список — «частей не просили».
        /// </summary>
        public static List<string> BuildArgs(IEnumerable<string> names, out string error)
        {
            return BuildArgsFrom(Dir, names, out error);
        }

        /// <summary>То же с явным каталогом (нужно проверкам).</summary>
        public static List<string> BuildArgsFrom(string dir, IEnumerable<string> names, out string error)
        {
            error = null;

            List<string> result = new List<string>();
            if (names == null) return result;

            List<string> contents = new List<string>();

            foreach (string name in names)
            {
                if (string.IsNullOrEmpty(name)) continue;

                string text, problem;

                if (!TryLoadFrom(dir, name, out text, out problem))
                {
                    error = problem;
                    return null;
                }

                contents.Add(text);
                result.Add(Option + "=@" + FilePath(dir, name));
            }

            if (result.Count == 0) return result;

            string joined = JoinParts(contents);

            if (TooLong(joined))
            {
                error = "фильтр WinDivert по содержимому длиннее " + MaxFilterLength +
                        " символов (" + joined.Length + "). winws обрежет его молча, " +
                        "и фильтр будет ловить не то — сократите части";
                return null;
            }

            if (joined.Length + ServiceReserve > MaxFilterLength)
            {
                error = "фильтр WinDivert по содержимому занимает " + joined.Length +
                        " символов, а в буфере winws (" + MaxFilterLength + ") нужно ещё место " +
                        "под служебную часть (~" + ServiceReserve + ") — сократите части";
                return null;
            }

            return result;
        }

        /// <summary>
        /// Добавить части к аргументам стратегии.
        ///
        /// Части ДОБАВЛЯЮТСЯ, а не заменяют фильтр портов: в winws они
        /// объединяются через `or` (`wf_make_filter`), то есть расширяют
        /// перехват. Замена `--wf-tcp` на части — отдельное решение и отдельный
        /// риск: вместе с `--wf-tcp` исчезает ветка
        /// `inbound and (tcp.Ack and tcp.Syn or tcp.Rst or tcp.Fin)`, без
        /// которой не работает autohostlist.
        ///
        /// Если стратегия уже задаёт `--wf-raw` или `--wf-raw-part`, свои не
        /// добавляем: `--wf-raw` замещает ВСЁ (и части тоже), а два источника
        /// правды дали бы фильтр, которого не имел в виду никто.
        /// </summary>
        public static List<string> Apply(List<string> args, List<string> partArgs, out bool added)
        {
            added = false;

            List<string> source = args ?? new List<string>();

            if (partArgs == null || partArgs.Count == 0) return source;

            foreach (string a in source)
            {
                if (a == null) continue;

                if (a.StartsWith("--wf-raw=", StringComparison.OrdinalIgnoreCase) ||
                    a.StartsWith(Option + "=", StringComparison.OrdinalIgnoreCase))
                    return source;
            }

            // Глобальные параметры — в начало, как приоритет фильтра: профили
            // (`--new`) при этом остаются нетронутыми.
            List<string> result = new List<string>(source.Count + partArgs.Count);
            result.AddRange(partArgs);
            result.AddRange(source);

            added = true;

            return result;
        }
    }
}
