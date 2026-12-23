using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using AutoZapret.Core;
using AutoZapret.Diag;
using AutoZapret.Payloads;

namespace AutoZapret.Zapret
{
    public enum PreflightLevel
    {
        /// <summary>Обход не запустится — запускать бессмысленно.</summary>
        Blocker,
        /// <summary>Запустится, но что-то может не работать. Не мешает старту.</summary>
        Warning
    }

    public sealed class PreflightProblem
    {
        public PreflightLevel Level = PreflightLevel.Blocker;
        public string Title = "";
        public string Hint = "";
        public string Code = "";

        public string Text()
        {
            return Hint.Length > 0 ? Title + " — " + Hint : Title;
        }
    }

    /// <summary>
    /// Быстрая проверка «можно ли вообще запускать обход» ДО запуска winws.
    ///
    /// Зачем отдельно от диагностики: диагностика объясняет, почему у человека
    /// не работает интернет, и занимает секунды. Здесь — 200 миллисекунд и один
    /// вопрос: хватает ли файлов и настроек, чтобы winws стартовал.
    ///
    /// Что ловит: отсутствующий движок, отсутствующий драйвер, стратегию с
    /// несуществующим фейком (winws молча шлёт мусор), отсутствующий hostlist
    /// (winws ругается в stderr, а пользователь видит «не работает»), чужой
    /// запущенный winws, который держит WinDivert.
    ///
    /// Ничего не чинит и не меняет: только читает и возвращает список.
    /// </summary>
    public static class Preflight
    {
        /// <summary>
        /// Полная проверка перед стартом. strategyId может быть пустым —
        /// тогда проверится только окружение.
        /// </summary>
        public static List<PreflightProblem> Run(EngineLocator engine, StrategyStore store,
                                                 string strategyId, string gameFilter, EngineKind? requested = null)
        {
            List<PreflightProblem> problems = new List<PreflightProblem>();

            if (engine == null) return problems;

            try { engine.Refresh(); } catch { }

            Strategy strategy = null;
            try { strategy = store == null ? null : store.Find(strategyId); }
            catch { }

            // ---- 1. сам движок
            if (!engine.Ready)
            {
                problems.Add(Blocker("engine-not-ready",
                    "Движок не установлен",
                    engine.Problem ?? "скачайте движок кнопкой на главной"));
                return problems;    // без движка остальное не имеет смысла
            }

            EngineKind kind = requested ?? (strategy != null &&
                              string.Equals(strategy.Engine, "v2", StringComparison.OrdinalIgnoreCase)
                ? EngineKind.V2
                : EngineKind.V1);

            // ---- 0. DNS-ловушка: трафик завёрнут в туннель VPN
            //
            // Это первое, что нужно проверить: при fake-IP DNS (198.18.x) пакеты
            // уходят в локальный TUN, до провайдера и DPI не доходят, и любая
            // стратегия даёт ровно «0 из 4» с ошибкой TLS. Выглядит как «движок
            // не работает», а на деле ему нечего исправлять.
            string fakeDns = DnsGuard.Detect();
            if (fakeDns.Length > 0)
            {
                problems.Add(Warning("dns-fake-ip",
                    "системный DNS подменяется — проверки идут через DoH", fakeDns));
            }

            if (!engine.IsAvailable(kind))
            {
                problems.Add(Blocker("engine-kind-missing",
                    kind == EngineKind.V2 ? "zapret 2 не установлен" : "zapret 1 не установлен",
                    engine.UnavailableReason(kind)));
            }

            // ---- 2. файлы, без которых winws не стартует
            string bin = Paths.EngineBinDir;

            // Дотянуть fake-DHT из assets\fakes в engine\bin, если движок без него.
            //
            // `BuildArguments` подставляет `${BIN}/dht_find_node.bin` ВСЕГДА и
            // честно не зависит от диска (так задумано: иначе аргументы
            // различались бы на машине разработчика и на чистом клоне). Но
            // «детерминированные аргументы» требуют, чтобы файл появился до
            // проверки — иначе Preflight бьёт блокером «нет файла фейка» на
            // каждый Discord-L7-профиль. Раньше `EnsureFakeDht()` звалась
            // только из selftest, и на свежей установке бандла без файла это
            // было бы «стратегия есть, а запустить нечем».
            //
            // Для v2 файл не нужен: там фейк задаётся блобом.
            if (kind == EngineKind.V1)
            {
                try { L7Filter.EnsureFakeDht(); } catch { }
            }

            string exeName = kind == EngineKind.V2 ? "winws2.exe" : "winws.exe";
            RequireFile(problems, bin, exeName, "нет исполняемого файла движка");
            RequireFile(problems, bin, "WinDivert64.sys", "нет драйвера — обход не сможет перехватывать пакеты");
            RequireFile(problems, bin, "WinDivert.dll", "нет библиотеки драйвера");

            if (kind == EngineKind.V1)
                RequireFile(problems, bin, "cygwin1.dll", "нет cygwin1.dll — winws не запустится");

            // ---- 3. чужие процессы держат WinDivert
            try
            {
                string foreign = WinwsSupervisor.DetectForeignWinws();
                if (foreign != null)
                {
                    problems.Add(Blocker("foreign-winws",
                        "уже работает чужой winws",
                        foreign + " — остановите: sc stop zapret"));
                }
            }
            catch { }

            // ---- 3b. сторонние перехватчики на том же драйвере
            //
            // Не блокер: с приоритетом фильтра мы получаем пакеты первыми.
            // Но два обходчика одновременно — это взаимные помехи, и человек
            // должен знать, что второй есть, иначе «работает через раз».
            try
            {
                string others = WinwsSupervisor.DetectOtherDiverters();
                if (others.Length > 0)
                {
                    problems.Add(Warning("other-diverter",
                        "рядом работает другой перехватчик трафика",
                        others + " — он использует тот же WinDivert. Закройте его, " +
                        "если обход ведёт себя нестабильно"));
                }
            }
            catch { }

            // ---- 4. стратегия и её аргументы
            // Пустой strategyId означает «проверь только окружение»: подбор
            // стратегий перебирает их сам, и конкретная ему не нужна.
            bool needStrategy = !string.IsNullOrEmpty(strategyId);

            if (needStrategy && strategy == null)
            {
                problems.Add(Blocker("strategy-missing",
                    "стратегия не выбрана",
                    "выберите стратегию на главном экране"));
                return problems;
            }

            if (!needStrategy) return problems;

            List<string> args;

            try
            {
                Dictionary<string, string> placeholders = engine.BuildPlaceholders(gameFilter ?? "off");
                args = strategy.BuildArguments(placeholders);
                if (kind == EngineKind.V2 && strategy.Engine == "v1")
                {
                    var converted = V2Converter.Convert(args, V2Converter.LoadBlobs(engine.LuaDir), strategy.Name, engine.LuaDir);
                    if (!converted.Ok)
                    {
                        problems.Add(Blocker("strategy-conversion", "Стратегия несовместима с zapret 2", converted.Reason));
                        return problems;
                    }
                    args = converted.Args;
                }
            }
            catch (Exception ex)
            {
                problems.Add(Blocker("strategy-args",
                    "не удалось собрать аргументы стратегии",
                    ex.Message));
                return problems;
            }

            if (args == null || args.Count == 0)
            {
                problems.Add(Blocker("strategy-empty",
                    "у стратегии нет аргументов",
                    "это битая запись в каталоге стратегий"));
                return problems;
            }

            // ---- 5. фейки, списки и lua, на которые ссылается стратегия
            foreach (string arg in args)
            {
                if (string.IsNullOrEmpty(arg)) continue;

                int eq = arg.IndexOf('=');
                if (eq <= 0) continue;

                string option = arg.Substring(0, eq);
                string value = arg.Substring(eq + 1);

                if (value.Length == 0) continue;

                // фейки: winws не проверяет содержимое .bin и молча шлёт мусор
                if (value.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
                {
                    string fakePath = NormalizePath(value);

                    if (!File.Exists(fakePath))
                    {
                        problems.Add(Blocker("fake-missing",
                            "нет файла фейка",
                            Path.GetFileName(fakePath) + " — перекачайте движок"));
                        continue;
                    }

                    Payload payload = PayloadValidator.Inspect(fakePath);
                    if (!payload.Valid)
                    {
                        problems.Add(Blocker("fake-invalid",
                            "битый файл фейка",
                            Path.GetFileName(fakePath) + ": " + payload.InvalidReason));
                    }

                    continue;
                }

                // списки доменов и IP: без них winws ругается и не фильтрует.
                //
                // ВАЖНО: только точные имена опций. `--hostlist-domains=discord.media`
                // — это ДОМЕН в аргументе, а не путь к файлу. Проверка по префиксу
                // ловила его и блокировала ALT12 у всех подряд.
                bool isListFile =
                    option == "--hostlist" ||
                    option == "--hostlist-exclude" ||
                    option == "--ipset" ||
                    option == "--ipset-exclude";

                if (isListFile)
                {
                    string listPath = NormalizePath(value);
                    string listName = Path.GetFileName(listPath);

                    if (!File.Exists(listPath))
                    {
                        // `*-user.txt` — личные дополнения пользователя, и их
                        // отсутствие это НОРМА: поставка их не создаёт, а zapret
                        // спокойно работает без них. Блокировать из-за них значит
                        // не дать включить обход на чистой установке — ровно то,
                        // что показал CI: 258 «нет файла» на ровном месте.
                        if (!IsSupposedToGrow(listName)) continue;

                        // пустой ipset-файл — не блокер, hostlist — блокер
                        bool hostlistMissing = option.StartsWith("--hostlist", StringComparison.Ordinal);

                        problems.Add(hostlistMissing
                            ? Blocker("hostlist-missing", "нет файла списка доменов", listName)
                            : Warning("ipset-missing", "нет файла списка IP", listName));

                        continue;
                    }

                    // Файл есть, но пустой — это ХУЖЕ отсутствующего: winws
                    // запускается, фильтр не совпадает ни с чем, и все стратегии
                    // выглядят «нерабочими» (0/4 у каждой). Встречалось вживую.
                    //
                    // Но не для всех файлов: `*-user.txt` — личные дополнения
                    // пользователя, пустой файл там НОРМА, а `ipset-exclude.txt` —
                    // список локальных сетей, у него 11 подсетей это 135 байт.
                    // Раньше мы ругались на них при каждом запуске, и это выглядело
                    // как «списков нет, хотя я их скачивал».
                    if (!IsSupposedToGrow(Path.GetFileName(listPath)))
                        continue;

                    try
                    {
                        long size = new FileInfo(listPath).Length;

                        // list-*.txt с одним доменом — это ~10 байт, живой список — сотни
                        long minSize = option.StartsWith("--hostlist", StringComparison.Ordinal) ? 32 : 1024;

                        if (size < minSize)
                        {
                            problems.Add(Warning("list-empty",
                                "список почти пуст: " + Path.GetFileName(listPath),
                                size + " байт — списки обновятся сами при запуске (или кнопкой на экране «Списки»)"));
                        }
                    }
                    catch { }

                    continue;
                }

                // lua для zapret2. Путь пишется как `--lua-init=@<файл>`: собака —
// это префикс «читать из файла» в zapret2, а не часть пути. Без её
// отбрасывания File.Exists всегда false и preflight врал «нет lua-скрипта».
                if (option.IndexOf("lua", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    value.EndsWith(".lua", StringComparison.OrdinalIgnoreCase))
                {
                    string luaPath = NormalizePath(value);

                    if (!File.Exists(luaPath))
                        problems.Add(Blocker("lua-missing", "нет lua-скрипта", Path.GetFileName(luaPath)));
                }
            }

            // ---- 6. права администратора: запуск невозможен, но это не «поломка»
            if (!ElevationRequiredButMissing())
            {
                // права есть — проверять нечего
            }
            else
            {
                problems.Add(Blocker("elevation",
                    "нет прав администратора",
                    "winws.exe и WinDivert запускаются только от администратора"));
            }

            // ---- 7. пустая библиотека фейков (не блокер: часть стратегий без них)
            try
            {
                if (!Directory.Exists(Paths.FakesDir) || Directory.GetFiles(Paths.FakesDir, "*.bin").Length == 0)
                {
                    bool usesFakes = false;
                    foreach (string arg in args)
                        if (arg.IndexOf(".bin", StringComparison.OrdinalIgnoreCase) >= 0) { usesFakes = true; break; }

                    if (usesFakes)
                        problems.Add(Warning("fakes-empty", "библиотека фейков пуста",
                            "стратегия ссылается на фейки, но папка assets\\fakes пуста"));
                }
            }
            catch { }

            // ---- 8. fooling=ts требует включённых TCP timestamps
            //
            // Это самая коварная из «тихих» поломок. Подставной пакет защищён
            // тем, что его TCP-timestamp не совпадает с настоящим, и сервер
            // отбрасывает фейк. Если timestamps в Windows выключены, опции в
            // пакете нет вовсе, отбрасывать нечего — фейк долетает до сервера,
            // сервер видит два рукопожатия подряд и рвёт соединение. Снаружи
            // это ровно «стратегия не работает», причём выборочно: те профили,
            // что используют badseq, работают, а ts — нет.
            //
            // Windows выключает timestamps по умолчанию, поэтому проверять надо
            // каждый запуск, а не один раз при установке.
            if (UsesTsFooling(args))
            {
                bool? timestamps = null;
                try { timestamps = SystemChecks.TcpTimestampsEnabled(); } catch { }

                if (timestamps == false)
                {
                    problems.Add(Warning("tcp-timestamps",
                        "в Windows выключены TCP timestamps",
                        "стратегия использует --dpi-desync-fooling=ts, а без timestamps фейк " +
                        "долетает до сервера и соединение рвётся. Включить (нужен админ): " +
                        "netsh interface tcp set global timestamps=enabled"));
                }
            }

            // ---- 9. TTL вне 0..255: winws обрежет его молча
            //
            // `--dpi-desync-ttl` и `--dpi-desync-ttl6` разбираются как
            // `dp->desync_ttl = (uint8_t)atoi(optarg)` (refs/zapret-upstream/nfq/nfqws.c:2811
            // и :2814), а поле профиля — `uint8_t desync_ttl, desync_ttl6`
            // (nfq/params.h:147). Проверки диапазона нет ни одной: 300 молча
            // становится 44 (300 mod 256), подставной пакет уходит с чужим TTL.
            // Снаружи это «стратегия не работает», и виноватой будет стратегия,
            // а не число, которое никто не пересчитал.
            //
            // Это предупреждение, а не отказ: winws запустится и что-то сделает,
            // а TTL 44 может даже сработать (фейк умрёт по дороге — как и
            // задумано). Запрещать запуск из-за числа, которое движок принял,
            // значит отнять у человека обход, который, возможно, работает.
            problems.AddRange(TtlProblems(args));

            return problems;
        }

        /// <summary>
        /// Использует ли стратегия защиту фейка через TCP timestamps.
        ///
        /// `--dpi-desync-fooling=ts` и `--dpi-desync-fooling=ts,md5sig` — да.
        /// `badseq`, `md5sig`, `hopbyhop`, `datanoack` — нет: у них другой
        /// механизм, и от timestamps они не зависят.
        ///
        /// Чистая функция без обращения к системе: её проверяет selftest.
        /// </summary>
        public static bool UsesTsFooling(List<string> args)
        {
            if (args == null) return false;

            foreach (string arg in args)
            {
                if (string.IsNullOrEmpty(arg)) continue;

                const string prefix = "--dpi-desync-fooling=";

                if (!arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;

                string value = arg.Substring(prefix.Length);

                // значение — список через запятую: ts,md5sig,hopbyhop
                foreach (string part in value.Split(','))
                {
                    if (string.Equals(part.Trim(), "ts", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Значение, которое <see cref="TtlInRange"/> кладёт в out, если текст
        /// вообще не является числом (`2:2-12`, `abc`, пусто).
        ///
        /// Отличать «не число» от «число вне диапазона» нужно ради текста:
        /// `300` станет 44, а `2:2-12` winws прочитает как 0 — это разные
        /// поломки и лечатся по-разному.
        /// </summary>
        public const int NotANumber = int.MinValue;

        /// <summary>
        /// Влезает ли значение TTL в uint8_t — то есть переживёт ли оно
        /// `(uint8_t)atoi()` в winws без изменения.
        ///
        /// Принимает то, что реально встречается в аргументах: `120`, `0`,
        /// `300`, `-3`, `2:2-12`. Отрицательное и выражение — НЕ валидный TTL,
        /// но разбор от них не падает: `-3` вернёт false и value = -3 (winws
        /// сделает из него 253), `2:2-12` вернёт false и NotANumber.
        ///
        /// Чистая функция без обращения к системе: её проверяет selftest.
        /// </summary>
        public static bool TtlInRange(string raw, out int value)
        {
            value = NotANumber;

            string text = (raw ?? "").Trim();
            if (text.Length == 0) return false;

            int parsed;
            if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
                return false;

            value = parsed;

            return parsed >= 0 && parsed <= 255;
        }

        /// <summary>
        /// Во что превратится TTL после `(uint8_t)` — для текста предупреждения.
        ///
        /// Не `value &amp; 0xFF` только ради читаемости: результат тот же, но
        /// отрицательное значение нужно привести к 0..255 по математике
        /// (в C# остаток от деления сохраняет знак: -3 % 256 = -3).
        /// </summary>
        public static int WrapTtl(int value)
        {
            int wrapped = value % 256;
            return wrapped < 0 ? wrapped + 256 : wrapped;
        }

        /// <summary>
        /// Текст проблемы с TTL или пустая строка, если значение в порядке.
        /// Одна формулировка на все места: и для preflight, и для разбора
        /// стратегии, иначе числа в двух предупреждениях разойдутся.
        ///
        /// Опции не из TTL возвращают пустую строку, а не «это не число»:
        /// `--dpi-desync-autottl=2:2-12` — законное выражение, и функция,
        /// которую случайно позвали с ним, не должна ругаться.
        /// </summary>
        public static string TtlProblemText(string option, string raw)
        {
            if (!IsTtlOption(option)) return "";

            int value;
            if (TtlInRange(raw, out value)) return "";

            string shown = (raw ?? "").Trim();

            if (value == NotANumber)
            {
                return option + "=" + shown + ": это не число — winws прочитает его как 0, " +
                       "и подставной пакет уйдёт с TTL исходного";
            }

            return option + "=" + value + ": вне 0..255, станет " + WrapTtl(value) +
                   " (" + value + " mod 256)";
        }

        /// <summary>
        /// Предупреждения о TTL, которые не влезают в uint8_t.
        ///
        /// Разбираем собранные аргументы, а не JSON: так проверка видит и
        /// импортированные наборы, и правки руками. Поддержаны обе записи,
        /// которые понимает getopt_long в winws: `--dpi-desync-ttl=300` и
        /// `--dpi-desync-ttl 300` (через пробел значение приезжает отдельным
        /// токеном — без этого случая проверка молчала бы).
        ///
        /// Авто-TTL (`--dpi-desync-autottl=2:2-12`, `-3`) не проверяем вовсе:
        /// это не uint8_t, а структура `autottl {int8_t delta; uint8_t min,max}`
        /// (nfq/darkmagic.h:265), и диапазоны там проверяет сам движок
        /// (`parse_autottl`, nfqws.c:830-836). Наше «0..255» сломало бы `-3`.
        /// </summary>
        public static List<PreflightProblem> TtlProblems(List<string> args)
        {
            List<PreflightProblem> problems = new List<PreflightProblem>();

            if (args == null) return problems;

            // одна и та же опция в девяти профилях — одно предупреждение
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < args.Count; i++)
            {
                string arg = args[i];
                if (string.IsNullOrEmpty(arg)) continue;

                string option, value;

                int eq = arg.IndexOf('=');

                if (eq > 0)
                {
                    option = arg.Substring(0, eq);
                    value = arg.Substring(eq + 1);
                }
                else
                {
                    if (!IsTtlOption(arg)) continue;
                    if (i + 1 >= args.Count) continue;

                    // следующий токен — другая опция, значит значения нет;
                    // сам winws на этом откажется стартовать, и это не наша
                    // находка
                    if (args[i + 1].StartsWith("--", StringComparison.Ordinal)) continue;

                    option = arg;
                    value = args[i + 1];
                    i++;
                }

                if (!IsTtlOption(option)) continue;
                if (!seen.Add(option + "=" + value)) continue;

                string text = TtlProblemText(option, value);
                if (text.Length == 0) continue;

                problems.Add(Warning("ttl-out-of-range", text,
                    "winws читает TTL как uint8_t и диапазон не проверяет. Стратегия " +
                    "запустится, но подставной пакет уйдёт не с тем TTL, который написан — " +
                    "исправьте значение в стратегии (0..255)"));
            }

            return problems;
        }

        /// <summary>Опции, которые winws читает в `uint8_t`.</summary>
        private static bool IsTtlOption(string name)
        {
            return string.Equals(name, "--dpi-desync-ttl", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(name, "--dpi-desync-ttl6", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Есть ли среди проблем блокеры. Предупреждения старт не отменяют.</summary>
        public static bool HasBlockers(List<PreflightProblem> problems)
        {
            if (problems == null) return false;

            foreach (PreflightProblem p in problems)
                if (p.Level == PreflightLevel.Blocker) return true;

            return false;
        }

        /// <summary>Короткая строка для лога и уведомления.</summary>
        public static string Summary(List<PreflightProblem> problems)
        {
            if (problems == null || problems.Count == 0) return "";

            int blockers = 0;
            foreach (PreflightProblem p in problems)
                if (p.Level == PreflightLevel.Blocker) blockers++;

            if (blockers > 0) return problems.Count == 1 ? problems[0].Text() : "проблем: " + problems.Count;
            return "предупреждений: " + problems.Count;
        }

        // ------------------------------------------------------------ helpers

        /// <summary>
        /// Приводит значение аргумента к реальному пути.
        ///
        /// zapret2 пишет `--lua-init=@C:\...\blobs.lua`: `@` — префикс «читать из
        /// файла», а не часть пути. Без его отбрасывания File.Exists всегда false,
        /// и проверка ругалась на отсутствующие lua при наличии всех файлов.
        /// </summary>
        public static string NormalizePath(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";

            string path = value.Trim();

            while (path.StartsWith("@", StringComparison.Ordinal)) path = path.Substring(1);

            return path;
        }

        /// <summary>
        /// Должен ли файл списка быть большим.
        ///
        /// `*-user.txt` — личные дополнения человека: пустой файл там нормальное
        /// состояние. `ipset-exclude*.txt` — список локальных сетей, он по смыслу
        /// короткий (10/8, 192.168/16 и т.д., ~135 байт). Пустыми «по-настоящему»
        /// бывают только скачиваемые списки, о них и предупреждаем.
        /// </summary>
        public static bool IsSupposedToGrow(string fileName)
        {
            string name = (fileName ?? "").ToLowerInvariant();

            if (name.EndsWith("-user.txt", StringComparison.Ordinal)) return false;
            if (name.StartsWith("ipset-exclude", StringComparison.Ordinal)) return false;

            return true;
        }

        private static bool ElevationRequiredButMissing()
        {
            try
            {
                using (System.Security.Principal.WindowsIdentity identity =
                       System.Security.Principal.WindowsIdentity.GetCurrent())
                {
                    System.Security.Principal.WindowsPrincipal principal =
                        new System.Security.Principal.WindowsPrincipal(identity);
                    return !principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
                }
            }
            catch { return false; }
        }

        private static void RequireFile(List<PreflightProblem> problems, string dir, string name, string hint)
        {
            try
            {
                if (File.Exists(Path.Combine(dir, name))) return;
            }
            catch { }

            problems.Add(Blocker("file-" + name, "не хватает файла: " + name, hint));
        }

        private static PreflightProblem Blocker(string code, string title, string hint)
        {
            return new PreflightProblem
            {
                Level = PreflightLevel.Blocker,
                Code = code,
                Title = title,
                Hint = hint ?? ""
            };
        }

        private static PreflightProblem Warning(string code, string title, string hint)
        {
            return new PreflightProblem
            {
                Level = PreflightLevel.Warning,
                Code = code,
                Title = title,
                Hint = hint ?? ""
            };
        }
    }
}
