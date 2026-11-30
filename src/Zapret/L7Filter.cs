using System;
using System.Collections.Generic;
using System.IO;
using AutoZapret.Core;

namespace AutoZapret.Zapret
{
    /// <summary>
    /// Расширение L7-фильтра стратегий под первый пакет голосового Discord.
    ///
    /// ПОЧЕМУ ЭТО НУЖНО.
    /// Первый UDP-пакет голосового Discord — не STUN и не DTLS, а bencode
    /// (`d1:ad2:i...e`, «IP discovery»). В nfq/desync.c разбор идёт строго по
    /// порядку wireguard → DHT → discord → STUN, а `IsDhtD1` проверяет только
    /// `d1` в начале и `e` в конце (nfq/protocol.c). Поэтому bencode получает
    /// метку DHT, а не discord, и профиль `--filter-l7=discord,stun` его не
    /// видит.
    ///
    /// ПОЧЕМУ ЕЩЁ И `unknown`.
    /// Одного `dht` мало, и это неочевидно, поэтому проверено по коду
    /// (nfq/desync.c, `dp_match` + `l7_proto_match` + флаг `dp_search_complete`):
    ///   * профиль с `--filter-l7` отбирается ДО того, как протокол распознан,
    ///     то есть с l7proto=UNKNOWN (desync.c:2852);
    ///   * `l7_proto_match(UNKNOWN, ...)` истинно ТОЛЬКО при наличии бита
    ///     `unknown` в фильтре — UNKNOWN не является «джокером»;
    ///   * значит профиль `discord,stun` не совпадает с первым пакетом вообще
    ///     никогда, распознавание протокола до него не доходит, и `dht` в
    ///     фильтре тоже не сработает: переотбор после распознавания просто не
    ///     запустится.
    /// `unknown` в фильтре делает профиль «пробником»: первый пакет совпадает,
    /// движок распознаёт протокол и переотбирает профиль уже по факту
    /// (desync.c:3126 → dp_find с реальным l7proto). Дальше `dht` в фильтре
    /// нужен, чтобы этот переотбор остался на ТОМ ЖЕ профиле: иначе происходит
    /// «jump» на другой профиль и фейк не отправляется. Для нераспознанного
    /// пакета fake не отправляется — `--dpi-desync-any-protocol` у этих
    /// профилей выключен (desync.c:3080, `goto send_orig`), так что TRASH FLOOD
    /// не возникает. Ровно этот приём использует и сам автор набора в
    /// `general (EXP).bat` (`--filter-l7=discord,stun,unknown`).
    ///
    /// ПОЧЕМУ ПРАВКА ЗДЕСЬ, А НЕ В assets/strategies/*.json.
    /// Каталог собран из чужих .bat и сверен с ними токен в токен
    /// (`tools/compare-bats.js`). Правка JSON разошлась бы с источником и
    /// вернулась бы при следующем импорте из Flowseal. Здесь правка одна на все
    /// точки сборки аргументов (запуск, `--dry-run` в Preflight, экспорт .bat),
    /// и она видна в одном файле.
    ///
    /// ПРО ПОБОЧНЫЙ ЭФФЕКТ ДЛЯ BitTorrent.
    /// `dht` — это ещё и BitTorrent DHT (тот же bencode `d1...e`), а порт 50000
    /// попадает в диапазон 50000-50100 из этих профилей. Значит торрент-клиент
    /// на таком порту получит по 6 подставных пакетов (`--dpi-desync-repeats=6`)
    /// на каждый свой DHT-пакет. Это UDP, пакет ~100 байт, объём DHT мал —
    /// вред нулевой. `--dpi-desync-cutoff` сюда ставить НЕЛЬЗЯ: он оборвал бы
    /// фейк и для STUN/DTLS, а голос пересогласовывает DTLS прямо во время
    /// звонка и нуждается в фейке на каждое рукопожатие.
    /// </summary>
    public static class L7Filter
    {
        public const string Discord = "discord";
        public const string Stun = "stun";
        public const string Dht = "dht";
        public const string Unknown = "unknown";

        /// <summary>Имя типа payload в zapret2, которым помечается Discord IP discovery.</summary>
        public const string DiscordPayload = "discord_ip_discovery";

        public const string FakeDhtOption = "--dpi-desync-fake-dht";

        /// <summary>
        /// Файл фейка DHT. Берётся из апстрима zapret
        /// (`files/fake/dht_find_node.bin`, 98 байт) — это настоящий bencode
        /// `find_node`, а не 64 нуля, которые движок подставляет по умолчанию.
        /// </summary>
        public const string FakeDhtFile = "dht_find_node.bin";

        /// <summary>
        /// Путь фейка DHT в аргументах — КОНСТАНТА, без обращения к диску.
        ///
        /// Зачем константа, а не `EnsureFakeDht()`: сборка аргументов обязана
        /// быть детерминированной. Пока значение зависело от `File.Exists`,
        /// одна и та же стратегия давала разные аргументы на машине с движком
        /// и на чистом клоне, и сравнение с чужими `.bat` расходилось.
        /// За наличие файла отвечает `Preflight`, за копирование из
        /// `assets\fakes` — `EnsureFakeDht()` при старте движка.
        /// </summary>
        public const string FakeDhtPlaceholder = "${BIN}/" + FakeDhtFile;

        /// <summary>
        /// Чистая функция: расширить список `--filter-l7=`.
        ///
        /// `discord,stun` → `discord,stun,dht,unknown`.
        /// Списки без `discord` (quic, stun, tls) не трогаем: bencode — это
        /// именно Discord IP discovery, и расширять чужой профиль незачем.
        /// Повторный вызов ничего не дублирует, поэтому экспорт → импорт
        /// устойчив.
        /// </summary>
        public static string Expand(string list)
        {
            List<string> tokens = Split(list);
            if (tokens.Count == 0) return list;
            if (!Contains(tokens, Discord)) return list;

            bool changed = false;

            if (!Contains(tokens, Dht))
            {
                tokens.Add(Dht);
                changed = true;
            }

            if (!Contains(tokens, Unknown))
            {
                tokens.Add(Unknown);
                changed = true;
            }

            return changed ? string.Join(",", tokens.ToArray()) : list;
        }

        /// <summary>
        /// Чистая функция: расширить список `--payload=` (zapret2).
        ///
        /// В zapret2 у Discord-протокола другое имя (`discord_ip_discovery`),
        /// а тип payload для bencode называется `dht`. Без него профиль после
        /// распознавания протокола теряет пакет и не отправляет фейк.
        ///
        /// Проверено по исходникам zapret2 (`nfq2/protocol.c`): список
        /// `l7payload_name` содержит `dht` и `discord_ip_discovery`, а
        /// `l7_payload_match` требует явного бита — «джокера» нет.
        /// Список `--filter-l7` (`l7proto_name`) тоже содержит `dht` и
        /// `unknown`, поэтому расширение фильтра для v2 законно.
        /// </summary>
        public static string ExpandPayload(string list)
        {
            List<string> tokens = Split(list);
            if (tokens.Count == 0) return list;
            if (!Contains(tokens, DiscordPayload)) return list;
            if (Contains(tokens, Dht)) return list;

            tokens.Add(Dht);
            return string.Join(",", tokens.ToArray());
        }

        /// <summary>
        /// Применить расширение к аргументам одного профиля.
        ///
        /// Возвращает НОВЫЙ список: исходные аргументы стратегии не меняются,
        /// иначе экспорт .bat «зашивал» бы правку в данные, а сравнение с
        /// источником переставало бы сходиться.
        ///
        /// <paramref name="fakeDht"/> — значение для `--dpi-desync-fake-dht`
        /// (уже с плейсхолдером), либо null/пусто, чтобы не дописывать опцию.
        /// Параметром, а не поиском файла внутри: функция остаётся чистой и
        /// проверяется в selftest без движка. Для v1 опция нужна обязательно —
        /// без неё движок на DHT-пакет шлёт 64 нуля (dp_fake_defaults), а такой
        /// «фейк» DPI не разберёт как bencode, и смысла в нём нет.
        /// </summary>
        public static List<string> ApplyToProfile(IList<string> args, bool v2, string fakeDht)
        {
            List<string> result = new List<string>(args == null ? 0 : args.Count + 2);
            if (args == null) return result;

            bool touched = false;
            bool hasFakeDht = false;
            bool usesFake = false;

            foreach (string arg in args)
            {
                if (arg == null) continue;

                if (arg.StartsWith("--filter-l7=", StringComparison.OrdinalIgnoreCase))
                {
                    string value = arg.Substring("--filter-l7=".Length);
                    string expanded = Expand(value);
                    if (!string.Equals(expanded, value, StringComparison.Ordinal)) touched = true;
                    result.Add("--filter-l7=" + expanded);
                    continue;
                }

                if (arg.StartsWith("--payload=", StringComparison.OrdinalIgnoreCase))
                {
                    string value = arg.Substring("--payload=".Length);
                    string expanded = ExpandPayload(value);
                    if (!string.Equals(expanded, value, StringComparison.Ordinal)) touched = true;
                    result.Add("--payload=" + expanded);
                    continue;
                }

                if (arg.StartsWith(FakeDhtOption, StringComparison.OrdinalIgnoreCase))
                    hasFakeDht = true;

                if (arg.StartsWith("--dpi-desync=", StringComparison.OrdinalIgnoreCase) &&
                    arg.IndexOf("fake", StringComparison.OrdinalIgnoreCase) >= 0)
                    usesFake = true;

                result.Add(arg);
            }

            if (touched && !v2 && usesFake && !hasFakeDht && !string.IsNullOrEmpty(fakeDht))
                result.Add(FakeDhtOption + "=" + fakeDht);

            return result;
        }

        /// <summary>
        /// Значение для `--dpi-desync-fake-dht`, с плейсхолдером, либо null.
        ///
        /// Файл ищется в `engine\bin` (как все прочие фейки стратегий). Если
        /// его там нет, он дотягивается из `assets\fakes`: тот каталог лежит в
        /// git и едет в пакет, а `engine\` — нет. Без этого дотягивания на
        /// свежем клоне движок получил бы путь к несуществующему файлу и
        /// отказался стартовать (а виноватой была бы «стратегия»).
        ///
        /// null означает «опцию не дописывать»: лучше отправить стандартный
        /// фейк, чем не запуститься вовсе.
        /// </summary>
        public static string EnsureFakeDht()
        {
            try
            {
                string bin = Path.Combine(Paths.EngineBinDir, FakeDhtFile);

                if (File.Exists(bin)) return "${BIN}/" + FakeDhtFile;

                string source = Path.Combine(Paths.FakesDir, FakeDhtFile);

                if (!File.Exists(source)) return null;

                if (Directory.Exists(Paths.EngineBinDir))
                {
                    File.Copy(source, bin, false);
                    return "${BIN}/" + FakeDhtFile;
                }
            }
            catch (Exception ex)
            {
                // Каталог движка только для чтения — не повод ломать запуск.
                Log.Warn("WINWS", "не удалось положить " + FakeDhtFile + " в engine\\bin: " + ex.Message);
            }

            return null;
        }

        private static List<string> Split(string list)
        {
            List<string> tokens = new List<string>();
            if (string.IsNullOrEmpty(list)) return tokens;

            foreach (string part in list.Split(','))
            {
                string token = part.Trim();
                if (token.Length > 0) tokens.Add(token);
            }

            return tokens;
        }

        private static bool Contains(List<string> tokens, string value)
        {
            foreach (string token in tokens)
                if (string.Equals(token, value, StringComparison.OrdinalIgnoreCase)) return true;

            return false;
        }
    }
}
