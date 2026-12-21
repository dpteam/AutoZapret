using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using AutoZapret.Core;

namespace AutoZapret.Zapret
{
    /// <summary>Один профиль (секция между --new) внутри стратегии.</summary>
    public sealed class StrategyProfile
    {
        public string Name = "";
        public string Label = "";
        public List<string> Args = new List<string>();

        public StrategyProfile Clone()
        {
            return new StrategyProfile { Name = Name, Label = Label, Args = new List<string>(Args) };
        }
    }

    /// <summary>Стратегия целиком: набор профилей + глобальные аргументы winws.</summary>
    public sealed class Strategy
    {
        public string Id = "";
        public string Name = "";
        public string Engine = "v1";
        public List<string> Targets = new List<string>();
        public string Note = "";
        public bool Recommended;
        public string Source = "";

        /// <summary>
        /// Стратегия пришла от человека, а не из набора движка.
        ///
        /// Зачем отдельный флаг, а не префикс id. Наборы движка при обновлении
        /// переимпортируются целиком, и всё, что не пришло из .bat движка,
        /// должно это пережить. Хранить такие стратегии в отдельном файле и
        /// отличать по флагу — единственный способ не потерять их при
        /// обновлении. Префикс для этого не годится: человек волен назвать
        /// свой набор как угодно, в том числе `flowseal.`.
        /// </summary>
        public bool Custom;

        /// <summary>Глобальные флаги до первого --new: --wf-tcp=, --wf-udp=</summary>
        public List<string> GlobalArgs = new List<string>();

        public List<StrategyProfile> Profiles = new List<StrategyProfile>();

        /// <summary>
        /// Полный список аргументов для winws.exe (global + профили через --new).
        ///
        /// Здесь же расширяется L7-фильтр Discord-профилей (см. L7Filter):
        /// первый пакет голосового Discord — bencode, движок метит его как
        /// `dht`, и без `dht` в фильтре профиль `--filter-l7=discord,stun`
        /// пакет не видит. Правка в этой точке, а не в assets/strategies,
        /// потому что каталог сверен с чужими .bat токен в токен.
        /// </summary>
        public List<string> BuildArguments(Dictionary<string, string> placeholders)
        {
            List<string> result = new List<string>();
            foreach (string a in GlobalArgs) result.Add(Substitute(a, placeholders));

            bool v2 = string.Equals(Engine, "v2", StringComparison.OrdinalIgnoreCase);

            // Значение фейка DHT — КОНСТАНТА, а не результат поиска по диску.
            //
            // Раньше здесь стоял `L7Filter.EnsureFakeDht()`, который проверял
            // `File.Exists` и при первом вызове копировал 98 байт в `engine\bin`.
            // Из-за этого `BuildArguments` зависел от состояния файловой системы:
            // на машине разработчика (движок установлен) в аргументах появлялся
            // `--dpi-desync-fake-dht=${BIN}/dht_find_node.bin`, а на чистом клоне
            // и в проверке «selftest без движка» — не появлялся вовсе.
            //
            // Снаружи это выглядело так: одна и та же стратегия даёт РАЗНЫЕ
            // аргументы в зависимости от того, скачан движок или нет, и
            // сравнение с чужими `.bat` начинает расходиться. Проверить такое
            // поведение тестом нельзя — тест сам зависит от диска.
            //
            // Теперь аргументы детерминированы: флаг есть всегда, файл обязан
            // лежать в `engine\bin`. За наличие файла отвечает `Preflight`
            // (он и так проверяет каждый `.bin`), а за копирование из
            // `assets\fakes` — `L7Filter.EnsureFakeDht()` при старте движка.
            // Для v2 файл не нужен вовсе — там фейк задаётся блобом.
            string fakeDht = v2 ? null : L7Filter.FakeDhtPlaceholder;

            for (int i = 0; i < Profiles.Count; i++)
            {
                if (i > 0) result.Add("--new");

                List<string> args = L7Filter.ApplyToProfile(Profiles[i].Args, v2, fakeDht);
                foreach (string a in args) result.Add(Substitute(a, placeholders));
            }
            return result;
        }

        public static string Substitute(string arg, Dictionary<string, string> placeholders)
        {
            if (string.IsNullOrEmpty(arg) || placeholders == null || placeholders.Count == 0) return arg;
            string result = arg;
            foreach (KeyValuePair<string, string> kv in placeholders)
                result = result.Replace("${" + kv.Key + "}", kv.Value);
            return result;
        }
    }

    /// <summary>
    /// Разбор .bat-файлов стратегий в модель Strategy.
    ///
    /// Зачем парсер, а не «просто запустить .bat»: нам нужно владеть процессом winws
    /// (PID-дерево, код выхода, аккуратный Stop), а для этого аргументы должны быть
    /// массивом строк, а не строкой для cmd.
    ///
    /// Что делаем:
    ///   1) читаем файл, склеиваем продолжения строк через ^
    ///   2) собираем переменные из set "X=Y"
    ///   3) находим строку, где встречается winws.exe
    ///   4) раскрываем %BIN%, %LISTS%, %GameFilterTCP% и т.п.
    ///   5) токенизируем по пробелам с учётом кавычек
    ///   6) режем по --new на профили
    ///   7) пути внутри bin/lists заменяем на плейсхолдеры ${BIN}/${LISTS},
    ///      чтобы стратегия была переносима и не зависела от абсолютных путей
    /// </summary>
    public static class StrategyParser
    {
        private static readonly Regex SetRegex = new Regex(
            @"^\s*set\s+""?([A-Za-z_][A-Za-z0-9_]*)=""?(.*?)""?\s*$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>Разбирает один .bat. Возвращает null, если это не стратегия (нет winws).</summary>
        public static Strategy ParseBat(string path, string binDir, string listsDir)
        {
            return ParseBat(path, binDir, listsDir, null);
        }

        /// <summary>Разбирает один .bat. luaDir нужен только для v2 (winws2).</summary>
        public static Strategy ParseBat(string path, string binDir, string listsDir, string luaDir)
        {
            return ParseBat(path, binDir, listsDir, luaDir, null);
        }

        /// <summary>
        /// Разбирает один .bat с явным префиксом источника.
        ///
        /// Зачем префикс параметром. Раньше он выбирался по имени exe:
        /// winws.exe → `flowseal.`, winws2.exe → `zapret2.`. Из-за этого ЛЮБОЙ
        /// набор .bat-файлов (Zapret-Mods, zapret-discord-youtube, свой) получал
        /// id `flowseal.*` — то есть выдавал себя за сборку Flowseal, и в списке
        /// нельзя было понять, откуда стратегия. Теперь префикс задаёт тот, кто
        /// импортирует, а по имени exe он выводится только как запасной вариант.
        /// </summary>
        public static Strategy ParseBat(string path, string binDir, string listsDir, string luaDir,
                                        string sourcePrefix)
        {
            string text;
            try { text = File.ReadAllText(path, DetectEncoding(path)); }
            catch (Exception ex)
            {
                Log.Warn("WINWS", "не прочитал " + Path.GetFileName(path) + ": " + ex.Message);
                return null;
            }

            return ParseBatText(text, Path.GetFileName(path), Path.GetDirectoryName(path),
                                binDir, listsDir, luaDir, sourcePrefix);
        }

        /// <summary>
        /// Разбор .bat из текста, без файла на диске.
        ///
        /// Зачем. Импорт своих .bat-ов из интерфейса приходит текстом: файл
        /// выбирает человек в браузерном поле, а до моста доезжает содержимое.
        /// Писать его во временный каталог, чтобы тут же прочитать, — лишний
        /// шаг, на котором Windows может не дать создать файл (антивирус,
        /// запрет записи в %TEMP%), и импорт падал бы без внятной причины.
        ///
        /// originDir нужен только для `%~dp0`: если он пуст, переменная
        /// останется нераскрытой, и путь в аргументах будет виден как есть —
        /// это лучше, чем молча подставить каталог, к которому .bat отношения
        /// не имеет.
        /// </summary>
        public static Strategy ParseBatText(string text, string fileName, string originDir,
                                            string binDir, string listsDir, string luaDir,
                                            string sourcePrefix)
        {
            if (string.IsNullOrEmpty(text)) return null;

            List<string> logicalLines = JoinContinuations(text);

            Dictionary<string, string> vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            vars["~dp0"] = string.IsNullOrEmpty(originDir) ? "" : originDir + "\\";

            string commandLine = null;
            string exeName = null;

            foreach (string line in logicalLines)
            {
                string trimmed = line.Trim();
                if (trimmed.Length == 0) continue;
                if (trimmed.StartsWith("::", StringComparison.Ordinal)) continue;
                if (trimmed.StartsWith("rem ", StringComparison.OrdinalIgnoreCase)) continue;
                if (trimmed.StartsWith("@echo", StringComparison.OrdinalIgnoreCase)) continue;
                if (trimmed.StartsWith("chcp", StringComparison.OrdinalIgnoreCase)) continue;
                if (trimmed.StartsWith("cd ", StringComparison.OrdinalIgnoreCase)) continue;
                if (trimmed.StartsWith("call ", StringComparison.OrdinalIgnoreCase)) continue;

                Match m = SetRegex.Match(trimmed);
                if (m.Success)
                {
                    vars[m.Groups[1].Value] = m.Groups[2].Value;
                    continue;
                }

                // winws2.exe проверяем ПЕРВЫМ: «winws.exe» не является его подстрокой,
                // но порядок всё равно фиксируем явно, чтобы не зависеть от случая.
                if (trimmed.IndexOf("winws2.exe", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    commandLine = trimmed;
                    exeName = "winws2.exe";
                    continue;
                }
                if (trimmed.IndexOf("winws.exe", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    commandLine = trimmed;
                    exeName = "winws.exe";
                }
            }

            if (commandLine == null) return null;

            bool isV2 = exeName == "winws2.exe";

            // отрезаем всё до имени exe включительно
            int exeIdx = commandLine.IndexOf(exeName, StringComparison.OrdinalIgnoreCase);
            string argPart = commandLine.Substring(exeIdx + exeName.Length).Trim();
            argPart = argPart.TrimStart('"').Trim();

            string expanded = ExpandVariables(argPart, vars);
            List<string> tokens = Tokenize(expanded);
            if (tokens.Count == 0) return null;

            // `%GameFilter%` раскрывается ПО ОПЦИИ, в которой стоит.
            //
            // В наборах Flowseal переменных две — `%GameFilterTCP%` и
            // `%GameFilterUDP%`, и по имени видно, что куда. В наборах
            // Zapret-Mods одна `%GameFilter%`, и она стоит и в `--wf-tcp`,
            // и в `--wf-udp`, и в `--filter-tcp`, и в `--filter-udp`.
            //
            // Без раскрытия winws получает литерал `%GameFilter%` в списке
            // портов, не может его разобрать и падает при старте — либо,
            // что хуже, молча не ловит игровой трафик. Снаружи это «стратегия
            // не работает», и искать причину будут в стратегии.
            //
            // Контекст опции — единственное честное прочтение: в tcp-опции
            // это TCP-порты, в udp-опции — UDP.
            tokens = ExpandGameFilter(tokens);

            Strategy strategy = new Strategy
            {
                Id = (sourcePrefix != null ? sourcePrefix : (isV2 ? "zapret2." : "flowseal.")) +
                     NormalizeId(Path.GetFileNameWithoutExtension(fileName)),
                Name = Path.GetFileNameWithoutExtension(fileName),
                Engine = isV2 ? "v2" : "v1",
                Source = Path.GetFileName(fileName)
            };

            // нормализуем пути к плейсхолдерам
            tokens = NormalizePaths(tokens, binDir, listsDir, luaDir);

            // режем по --new
            List<string> current = new List<string>();
            List<List<string>> sections = new List<List<string>>();
            foreach (string token in tokens)
            {
                if (string.Equals(token, "--new", StringComparison.OrdinalIgnoreCase))
                {
                    sections.Add(current);
                    current = new List<string>();
                    continue;
                }
                current.Add(token);
            }
            sections.Add(current);

            // первый блок до --new содержит глобальные флаги и первый профиль
            if (sections.Count > 0)
            {
                List<string> first = sections[0];
                List<string> globals = new List<string>();
                List<string> profileArgs = new List<string>();
                foreach (string a in first)
                {
                    if (IsGlobalArg(a, isV2)) globals.Add(a);
                    else profileArgs.Add(a);
                }
                strategy.GlobalArgs = globals;
                if (profileArgs.Count > 0)
                    strategy.Profiles.Add(new StrategyProfile
                    {
                        Name = GuessProfileName(profileArgs),
                        Label = GuessProfileLabel(profileArgs),
                        Args = profileArgs
                    });
            }

            for (int i = 1; i < sections.Count; i++)
            {
                if (sections[i].Count == 0) continue;
                strategy.Profiles.Add(new StrategyProfile
                {
                    Name = GuessProfileName(sections[i]),
                    Label = GuessProfileLabel(sections[i]),
                    Args = sections[i]
                });
            }

            strategy.Targets = GuessTargets(strategy);
            strategy.Note = Describe(strategy);
            return strategy;
        }

        /// <summary>
        /// Глобальные флаги (действуют на весь процесс, а не на профиль).
        ///
        /// v1: --wf-tcp, --wf-udp
        /// v2: --wf-tcp-out, --wf-udp-out, --debug, --lua-init, --blob
        /// </summary>
        private static bool IsGlobalArg(string arg, bool isV2)
        {
            if (string.IsNullOrEmpty(arg)) return false;

            if (arg.StartsWith("--wf-", StringComparison.OrdinalIgnoreCase)) return true;

            if (isV2)
            {
                if (arg.StartsWith("--debug=", StringComparison.OrdinalIgnoreCase)) return true;
                if (arg.StartsWith("--lua-init=", StringComparison.OrdinalIgnoreCase)) return true;
                if (arg.StartsWith("--blob=", StringComparison.OrdinalIgnoreCase)) return true;
                if (arg.StartsWith("--lua-gc=", StringComparison.OrdinalIgnoreCase)) return true;
                if (arg.StartsWith("--intercept=", StringComparison.OrdinalIgnoreCase)) return true;

                // Кэш DNS-имён появился в 2.0.0-rc2 и действует на процесс целиком:
                // без этих строк `--ipcache-hostname=1` уезжал в args первого профиля
                // (шаблона), и профиль, который настраивает ipset-exclude, начинался
                // с чужого флага. Проверяются оба имени, потому что rc2 использует
                // и `--ipcache-hostname=`, и `--ipcache-lifetime=`.
                if (arg.StartsWith("--ipcache-hostname=", StringComparison.OrdinalIgnoreCase)) return true;
                if (arg.StartsWith("--ipcache-lifetime=", StringComparison.OrdinalIgnoreCase)) return true;
            }

            return false;
        }

        // ------------------------------------------------------------- helpers

        /// <summary>
        /// Склеивает строки, заканчивающиеся на ^ (продолжение команды).
        ///
        /// Тонкость: в конфигах zapret2 после ^ идёт ПУСТАЯ строка (для читаемости),
        /// и cmd её проглатывает, продолжая команду. Если пустые строки не глотать,
        /// команда обрывается на первом же ^, и все профили теряются —
        /// именно так v2 сначала давал 0 стратегий.
        /// </summary>
        private static List<string> JoinContinuations(string text)
        {
            List<string> result = new List<string>();
            StringBuilder current = new StringBuilder();
            bool continuing = false;

            foreach (string raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                string line = raw.TrimEnd();

                // пустая строка после ^ — часть продолжения, пропускаем
                if (line.Length == 0)
                {
                    if (continuing) continue;
                    if (current.Length == 0) continue;
                    result.Add(current.ToString());
                    current.Length = 0;
                    continue;
                }

                if (line.EndsWith("^", StringComparison.Ordinal))
                {
                    current.Append(line.Substring(0, line.Length - 1)).Append(' ');
                    continuing = true;
                    continue;
                }

                current.Append(line);
                result.Add(current.ToString());
                current.Length = 0;
                continuing = false;
            }

            if (current.Length > 0) result.Add(current.ToString());
            return result;
        }

        /// <summary>
        /// Раскрыть `%GameFilter%` по опции, в которой он стоит.
        ///
        /// Одна переменная на TCP и UDP (так в наборах Zapret-Mods) — значит
        /// значение зависит от места. В `--wf-tcp`/`--filter-tcp` это TCP-порты,
        /// в `--wf-udp`/`--filter-udp` — UDP. Другого осмысленного прочтения нет.
        ///
        /// Если переменная оказалась в опции, которая не про порты, заменяем на
        /// пусто: оставить литерал `%GameFilter%` значит отдать движку строку,
        /// которую он не разберёт.
        /// </summary>
        private static List<string> ExpandGameFilter(List<string> tokens)
        {
            List<string> result = new List<string>(tokens.Count);

            foreach (string token in tokens)
            {
                if (token.IndexOf("%GameFilter%", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    result.Add(token);
                    continue;
                }

                string placeholder = null;

                if (StartsOption(token, "--wf-tcp=") || StartsOption(token, "--filter-tcp="))
                    placeholder = "${GAME_TCP}";
                else if (StartsOption(token, "--wf-udp=") || StartsOption(token, "--filter-udp="))
                    placeholder = "${GAME_UDP}";

                string replaced = Regex.Replace(token, "%GameFilter%",
                                                placeholder ?? "", RegexOptions.IgnoreCase);

                // `,` перед пустым значением даёт хвостовую запятую в списке
                // портов. winws её терпит, но аргумент перестаёт совпадать с
                // исходным, и круг export -> import в selftest это ловит.
                if (placeholder == null) replaced = replaced.Replace(",,", ",").TrimEnd(',');

                result.Add(replaced);
            }

            return result;
        }

        private static bool StartsOption(string token, string option)
        {
            return token.StartsWith(option, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Заменить `%BIN%`/`%LISTS%`/`%LUA%` на плейсхолдер, съев следующий за
        /// переменной разделитель.
        ///
        /// `%BIN%\x.bin` и `%BIN%/x.bin` в .bat означают одно и то же, и оба
        /// должны дать `${BIN}/x.bin`. Простая замена `%BIN%` -> `${BIN}/`
        /// оставляет второй разделитель (`${BIN}/\x.bin`), из-за чего экспорт
        /// перестаёт быть обратимым: разбор собственного .bat даёт аргумент,
        /// не совпадающий с исходным. Ловится selftest-ом (круг export -> import).
        ///
        /// Заменяем только саму переменную и ровно один разделитель: `%BIN%`
        /// внутри другого имени (`%BINPATH%`) не совпадает, потому что нет
        /// закрывающего `%`.
        /// </summary>
        private static string CollapseDirVar(string text, string variable, string placeholder)
        {
            int index = text.IndexOf(variable, StringComparison.OrdinalIgnoreCase);

            while (index >= 0)
            {
                int after = index + variable.Length;
                int skip = 0;

                if (after < text.Length && (text[after] == '\\' || text[after] == '/')) skip = 1;

                text = text.Substring(0, index) + placeholder + text.Substring(after + skip);

                index = text.IndexOf(variable, index + placeholder.Length,
                                     StringComparison.OrdinalIgnoreCase);
            }

            return text;
        }

        /// <summary>
        /// Раскрывает переменные .bat.
        ///
        /// КЛЮЧЕВОЕ РЕШЕНИЕ: %BIN%, %LISTS%, %LUA% заменяются сразу на плейсхолдеры
        /// (${BIN}/, ${LISTS}/, ${LUA}/), а не на реальные пути. Причина: эти
        /// переменные указывают на подкаталоги того каталога, где лежит .bat
        /// (например refs\zapret-discord-youtube\lists\), а движок живёт совсем в другом
        /// месте (bin\engine\lists). Если подставлять реальные пути, потом
        /// приходится угадывать их обратной заменой — и жадный regex съедает
        /// имя опции вместе с путём: "--hostlist=C:\...\lists\x.txt" превращается
        /// в "${LISTS}/x.txt", теряя --hostlist=.
        ///
        /// Спец-случаи: %GameFilterTCP%/%GameFilterUDP% — тоже плейсхолдеры,
        /// их значение считаем мы, а не .bat.
        /// </summary>
        private static string ExpandVariables(string input, Dictionary<string, string> vars)
        {
            string result = input;

            // служебные переменные Flowseal, которые мы считаем сами
            result = result.Replace("%GameFilterTCP%", "${GAME_TCP}");
            result = result.Replace("%GameFilterUDP%", "${GAME_UDP}");

            // `%BIN_PATH%` — синоним `%BIN%`.
            //
            // В наборах Zapret-Mods (игровые моды peshk0v) файл объявляет
            // `set "BIN=%~dp0bin\"`, а в аргументах пишет `%BIN_PATH%`. В cmd
            // неопределённая переменная остаётся ЛИТЕРАЛОМ, то есть winws
            // получает путь `%BIN_PATH%tls_clienthello_...bin`, которого не
            // существует, и молча ничего не делает.
            //
            // Намерение однозначно (BIN_PATH = каталог bin), поэтому считаем
            // его тем же, что BIN. Это не догадка о содержимом: оба имени
            // означают один каталог, и другого осмысленного прочтения нет.
            result = CollapseDirVar(result, "%BIN_PATH%", "${BIN}/");

            // каталоги движка -> плейсхолдеры (см. комментарий выше)
            //
            // Разделитель съедаем: `%BIN%\x.bin` и `%BIN%/x.bin` — это одно и то
            // же, и после подстановки должно получиться `${BIN}/x.bin`, а не
            // `${BIN}/\x.bin`. Двойной разделитель не ломает winws, но делает
            // аргумент непохожим на исходный, и экспорт перестаёт быть
            // обратимым (это ловил selftest: круг export -> import).
            result = CollapseDirVar(result, "%BIN%", "${BIN}/");
            result = CollapseDirVar(result, "%LISTS%", "${LISTS}/");
            result = CollapseDirVar(result, "%LUA%", "${LUA}/");

            // прочие %VAR% из set (кроме служебных ~-переменных)
            foreach (KeyValuePair<string, string> kv in vars)
            {
                if (kv.Key.StartsWith("~", StringComparison.Ordinal)) continue;
                if (string.Equals(kv.Key, "BIN", StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(kv.Key, "LISTS", StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(kv.Key, "LUA", StringComparison.OrdinalIgnoreCase)) continue;
                result = result.Replace("%" + kv.Key + "%", kv.Value);
            }

            // %~dp0 и родственные раскрываются ПОСЛЕ %VAR%: они часто вложены внутрь
            // значений (set "LISTS=%~dp0lists\"), поэтому на этом шаге уже видны как текст.
            string batDir = vars.ContainsKey("~dp0") ? vars["~dp0"] : "";
            result = result.Replace("%~dp0", batDir);
            result = result.Replace("%~f0", batDir);
            result = result.Replace("%~n0", "");

            return result;
        }

        /// <summary>
        /// Токенизация по пробелам с учётом двойных кавычек. Кавычки убираются.
        ///
        /// Отдельно обрабатывается cmd-экранирование: вне кавычек `^X` означает
        /// литеральный `X`. В конфигах Flowseal это встречается как `--dpi-desync-fake-tls=^!`
        /// (экранирование `!`, чтобы отключить delayed expansion). Если не разэкранировать,
        /// winws получает `^!` и падает с кодом 1 — именно так и ломался FAKE TLS AUTO.
        /// </summary>
        public static List<string> Tokenize(string line)
        {
            List<string> tokens = new List<string>();
            if (string.IsNullOrEmpty(line)) return tokens;

            StringBuilder sb = new StringBuilder();
            bool inQuotes = false;

            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];

                if (c == '"')
                {
                    inQuotes = !inQuotes;
                    continue;
                }

                // вне кавычек ^ экранирует следующий символ
                if (!inQuotes && c == '^' && i + 1 < line.Length)
                {
                    char next = line[i + 1];
                    // ^ в конце строки - продолжение команды, до сюда уже не доходит
                    if (next == ' ' || next == '\t')
                    {
                        // "^ " - литеральный пробел внутри аргумента
                        sb.Append(' ');
                        i++;
                        continue;
                    }
                    sb.Append(next);
                    i++;
                    continue;
                }

                if (!inQuotes && (c == ' ' || c == '\t'))
                {
                    if (sb.Length > 0) { tokens.Add(sb.ToString()); sb.Length = 0; }
                    continue;
                }
                sb.Append(c);
            }
            if (sb.Length > 0) tokens.Add(sb.ToString());
            return tokens;
        }

        /// <summary>
        /// Заменяет абсолютные пути bin/lists/lua на плейсхолдеры.
        ///
        /// Основная работа уже сделана в ExpandVariables (переменные сразу дают
        /// плейсхолдеры). Здесь — только подстраховка для случаев, когда в .bat
        /// путь прописан буквально.
        ///
        /// ВАЖНО: заменяем ТОЛЬКО когда путь начинается с буквы диска или двух
        /// слешей, иначе жадный regex съест имя опции:
        /// "--hostlist=C:\...\lists\x.txt" не должен стать "${LISTS}/x.txt".
        /// Поэтому опция и её значение обрабатываются ОТДЕЛЬНО: имя опции
        /// остаётся как есть, нормализуется только значение.
        ///
        /// Раньше форма `--hostlist=C:\...` не обрабатывалась вовсе (regex был
        /// привязан к началу токена), и путь оставался прибитым к машине автора
        /// набора. Нашлось на наборе Zapret-Mods: файл пишет
        /// `--hostlist="%~dp0lists\list-general.txt"`, после раскрытия `%~dp0`
        /// это абсолютный путь, и в каталог попадала стратегия, которая ищет
        /// список на чужом диске.
        /// </summary>
        private static List<string> NormalizePaths(List<string> tokens, string binDir, string listsDir, string luaDir)
        {
            List<string> result = new List<string>(tokens.Count);

            foreach (string token in tokens)
            {
                if (string.IsNullOrEmpty(token)) { result.Add(token); continue; }

                // Форма "опция=значение": нормализуем только значение.
                int eq = token.IndexOf('=');

                if (eq > 0 && token[0] == '-')
                {
                    string option = token.Substring(0, eq + 1);
                    string value = token.Substring(eq + 1);

                    result.Add(option + NormalizeOne(value, binDir, listsDir, luaDir));
                    continue;
                }

                result.Add(NormalizeOne(token, binDir, listsDir, luaDir));
            }

            return result;
        }

        /// <summary>Нормализовать один путь (или оставить как есть, если это не путь).</summary>
        private static string NormalizeOne(string value, string binDir, string listsDir, string luaDir)
        {
            if (string.IsNullOrEmpty(value)) return value;

            if (IsAbsolutePath(value))
            {
                string t = value;

                t = Regex.Replace(t, @"^([A-Za-z]:[\\/]|\\\\)(.+[\\/])?lua[\\/]", "${LUA}/", RegexOptions.IgnoreCase);
                t = Regex.Replace(t, @"^([A-Za-z]:[\\/]|\\\\)(.+[\\/])?lists[\\/]", "${LISTS}/", RegexOptions.IgnoreCase);
                t = Regex.Replace(t, @"^([A-Za-z]:[\\/]|\\\\)(.+[\\/])?bin[\\/]", "${BIN}/", RegexOptions.IgnoreCase);

                return t.Replace('\\', '/');
            }

            // Не абсолютный путь: возможно, это имя каталога движка внутри
            // относительного пути — заменяем только сам каталог.
            string r = ReplacePathInside(value, binDir, "${BIN}/");
            r = ReplacePathInside(r, listsDir, "${LISTS}/");
            r = ReplacePathInside(r, luaDir, "${LUA}/");

            return r;
        }

        private static bool IsAbsolutePath(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length < 3) return false;

            // "C:\..." или "\\server\..."
            if (char.IsLetter(value[0]) && value[1] == ':' && (value[2] == '\\' || value[2] == '/')) return true;
            if (value.Length >= 2 && value[0] == '\\' && value[1] == '\\') return true;

            return false;
        }

        /// <summary>Меняет известный путь на плейсхолдер, сохраняя префикс опции.</summary>
        private static string ReplacePathInside(string token, string dir, string placeholder)
        {
            if (string.IsNullOrEmpty(dir)) return token;

            string withSlash = dir.TrimEnd('\\', '/') + "\\";
            int idx = token.IndexOf(withSlash, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return token;

            return token.Substring(0, idx) + placeholder + token.Substring(idx + withSlash.Length);
        }

        private static string GuessProfileName(List<string> args)
        {
            string filterTcp = null, filterUdp = null, l7 = null, name = null, payload = null;

            foreach (string a in args)
            {
                if (a.StartsWith("--filter-tcp=", StringComparison.OrdinalIgnoreCase)) filterTcp = a.Substring(13);
                else if (a.StartsWith("--filter-udp=", StringComparison.OrdinalIgnoreCase)) filterUdp = a.Substring(13);
                else if (a.StartsWith("--filter-l7=", StringComparison.OrdinalIgnoreCase)) l7 = a.Substring(12);
                else if (a.StartsWith("--name=", StringComparison.OrdinalIgnoreCase)) name = a.Substring(7).Trim('"');
                else if (a.StartsWith("--payload=", StringComparison.OrdinalIgnoreCase)) payload = a.Substring(10);
            }

            // v2: имя профиля задано явно в конфиге — используем его
            if (!string.IsNullOrEmpty(name)) return name;

            if (l7 != null) return "L7 " + l7;
            if (filterUdp != null && filterUdp.Contains("443")) return "QUIC (UDP 443)";
            if (filterUdp != null) return "UDP " + Shorten(filterUdp);
            if (filterTcp != null) return "TCP " + Shorten(filterTcp);
            if (payload != null) return "payload " + payload;
            return "профиль";
        }

        /// <summary>Короткая подпись профиля для списка в UI.</summary>
        private static string GuessProfileLabel(List<string> args)
        {
            string filterTcp = null, filterUdp = null, l7 = null;

            foreach (string a in args)
            {
                if (a.StartsWith("--filter-tcp=", StringComparison.OrdinalIgnoreCase)) filterTcp = a.Substring(13);
                else if (a.StartsWith("--filter-udp=", StringComparison.OrdinalIgnoreCase)) filterUdp = a.Substring(13);
                else if (a.StartsWith("--filter-l7=", StringComparison.OrdinalIgnoreCase)) l7 = a.Substring(12);
            }

            if (l7 != null) return "l7:" + l7;
            if (filterUdp != null) return "udp:" + Shorten(filterUdp);
            if (filterTcp != null) return "tcp:" + Shorten(filterTcp);
            return "";
        }

        private static string Shorten(string ports)
        {
            if (ports.Length <= 24) return ports;
            return ports.Substring(0, 21) + "…";
        }

        private static List<string> GuessTargets(Strategy s)
        {
            List<string> targets = new List<string>();
            string all = string.Join(" ", s.Profiles.ConvertAll(p => string.Join(" ", p.Args)).ToArray());

            if (all.IndexOf("list-google", StringComparison.OrdinalIgnoreCase) >= 0) targets.Add("youtube");
            if (all.IndexOf("discord", StringComparison.OrdinalIgnoreCase) >= 0) targets.Add("discord");
            if (all.IndexOf("GameFilter", StringComparison.OrdinalIgnoreCase) >= 0 ||
                all.IndexOf("${GAME_TCP}", StringComparison.OrdinalIgnoreCase) >= 0) targets.Add("games");
            if (targets.Count == 0) targets.Add("general");
            return targets;
        }

        private static string Describe(Strategy s)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append(s.Profiles.Count).Append(" профилей");

            string all = string.Join(" ", s.Profiles.ConvertAll(p => string.Join(" ", p.Args)).ToArray());

            if (string.Equals(s.Engine, "v2", StringComparison.OrdinalIgnoreCase))
            {
                // v2: техника спрятана в --lua-desync=func:arg
                List<string> techniques = new List<string>();
                foreach (string func in new[] { "multisplit", "multidisorder", "fakedsplit", "hostfakesplit", "syndata", "fake" })
                {
                    if (all.IndexOf("lua-desync=" + func, StringComparison.OrdinalIgnoreCase) >= 0)
                        techniques.Add(func);
                }
                if (techniques.Count > 0) sb.Append(" · ").Append(string.Join("+", techniques.ToArray()));

                if (all.IndexOf("tcp_ts=", StringComparison.OrdinalIgnoreCase) >= 0) sb.Append(" · ts");
                if (all.IndexOf("tcp_seq=", StringComparison.OrdinalIgnoreCase) >= 0) sb.Append(" · badseq");
                if (all.IndexOf("tls_mod=", StringComparison.OrdinalIgnoreCase) >= 0) sb.Append(" · tls_mod");
                return sb.ToString();
            }

            if (all.IndexOf("multisplit", StringComparison.OrdinalIgnoreCase) >= 0) sb.Append(" · multisplit");
            else if (all.IndexOf("fakedsplit", StringComparison.OrdinalIgnoreCase) >= 0) sb.Append(" · fakedsplit");
            else if (all.IndexOf("hostfakesplit", StringComparison.OrdinalIgnoreCase) >= 0) sb.Append(" · hostfakesplit");
            else if (all.IndexOf("multidisorder", StringComparison.OrdinalIgnoreCase) >= 0) sb.Append(" · multidisorder");
            else if (all.IndexOf("syndata", StringComparison.OrdinalIgnoreCase) >= 0) sb.Append(" · syndata");

            if (all.IndexOf("--dpi-desync=fake", StringComparison.OrdinalIgnoreCase) >= 0) sb.Append(" + fake");
            if (all.IndexOf("fooling=ts", StringComparison.OrdinalIgnoreCase) >= 0) sb.Append(" · ts");
            if (all.IndexOf("fooling=badseq", StringComparison.OrdinalIgnoreCase) >= 0) sb.Append(" · badseq");

            return sb.ToString();
        }

        /// <summary>
        /// Имя файла -> идентификатор стратегии.
        /// "general (ALT12)"            -> "general-alt12"
        /// "general (FAKE TLS AUTO ALT)"-> "general-fake-tls-auto-alt"
        /// "general"                    -> "general"
        /// Читаемость важна: id попадает в настройки и в логи.
        /// </summary>
        private static string NormalizeId(string name)
        {
            StringBuilder sb = new StringBuilder(name.Length);
            bool lastDash = false;

            foreach (char raw in name.ToLowerInvariant())
            {
                char c = raw;
                if (char.IsLetterOrDigit(c))
                {
                    sb.Append(c);
                    lastDash = false;
                    continue;
                }

                // всё остальное (пробел, скобки, дефис, подчёркивание) - разделитель
                if (!lastDash && sb.Length > 0)
                {
                    sb.Append('-');
                    lastDash = true;
                }
            }

            string id = sb.ToString().Trim('-');
            return id.Length == 0 ? "strategy" : id;
        }

        /// <summary>
        /// .bat-файлы Flowseal в UTF-8 (chcp 65001), но бывают и в OEM-866.
        /// Проверяем BOM, потом пробуем UTF-8 и откатываемся на 866.
        /// </summary>
        private static Encoding DetectEncoding(string path)
        {
            byte[] head = new byte[3];
            using (FileStream fs = File.OpenRead(path))
            {
                int read = fs.Read(head, 0, 3);
                if (read >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF)
                    return new UTF8Encoding(true);
            }
            try
            {
                // CodePagesEncodingProvider есть только в .NET Core.
                // В net48 Encoding.GetEncoding(866) работает из коробки.
                return Encoding.GetEncoding(866);
            }
            catch
            {
                return new UTF8Encoding(false);
            }
        }
    }
}
