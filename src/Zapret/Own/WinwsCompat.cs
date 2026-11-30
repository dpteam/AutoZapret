using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using AutoZapret.Core;

namespace AutoZapret.Zapret.Own
{
    /// <summary>
    /// Что получилось из разбора стратегии winws.
    ///
    /// Неподдержанное собирается списком, а не глотается молча. Это главное
    /// решение всего файла: стратегия, из которой тихо выкинули половину
    /// опций, «работает» ровно настолько, чтобы человек решил, что виноват
    /// движок. Лучше честно сказать «вот это я не умею».
    /// </summary>
    public sealed class CompatResult
    {
        public OwnProfileSet Profiles = new OwnProfileSet();

        /// <summary>Опции, которые наш движок не умеет. С причиной.</summary>
        public List<string> Unsupported = new List<string>();

        /// <summary>Профили, которые пришлось выбросить целиком.</summary>
        public List<string> Dropped = new List<string>();

        public int ProfilesTotal;
        public int ProfilesUsable;

        /// <summary>
        /// Стратегия написана на Lua (zapret 2) — исполнять её нашим движком
        /// нельзя в принципе.
        ///
        /// Отдельный флаг, а не «просто ноль профилей»: у v2-стратегии есть
        /// `--filter-tcp` и списки, поэтому она РАЗБИРАЕТСЯ в набор профилей —
        /// только техники в них нет, и получилось бы «работает, но ничего не
        /// делает». Это худший из возможных исходов.
        /// </summary>
        public bool Lua;

        /// <summary>
        /// Файлы списков не найдены (движок не установлен, каталога lists нет).
        ///
        /// Отдельный флаг, потому что иначе это выглядит как «стратегия плохая»:
        /// профили выбрасываются один за другим с причиной «нет списков целей»,
        /// и человек решает, что наш движок не умеет исполнять стратегии.
        /// На самом деле не хватает данных, а не возможностей.
        /// </summary>
        public bool ListsMissing;

        /// <summary>Сколько файлов списков не нашлось.</summary>
        public int MissingFiles;


        /// <summary>Порты для WinDivert из `--wf-tcp` / `--wf-udp`.</summary>
        public string WfTcp = "";
        public string WfUdp = "";

        /// <summary>
        /// Что профили просят сделать с TTL пакетов (`--orig-*`, `--dup-*`).
        ///
        /// Список, а не одно поле: в winws это параметры ПРОФИЛЯ, и у одного
        /// профиля бывает своя модификация TTL, а у соседнего — никакой.
        /// Хранится отдельно от `OwnProfile`, потому что наш движок TTL не
        /// правит вовсе: значения нужны для честного отчёта и для того, чтобы
        /// будущая поддержка TTL начиналась с модели, а не с повторного
        /// разбора конфига.
        /// </summary>
        public List<ProfileTtl> TtlMods = new List<ProfileTtl>();

        /// <summary>
        /// Запрошенная фрагментация IP-пакета (`--dpi-desync=ipfrag1|ipfrag2`).
        ///
        /// Тоже параметр профиля, и тоже отдельно от `OwnProfile`: фрагментации
        /// IP у нас нет вовсе, поэтому запоминаем её только чтобы назвать в
        /// отчёте точную позицию и вид. См. ProfileFrag.
        /// </summary>
        public List<ProfileFrag> FragMods = new List<ProfileFrag>();

        /// <summary>
        /// Параметры `udplen` (`--dpi-desync-udplen-increment` и `-pattern`).
        ///
        /// Наш `udplen` исполняется, но иначе: он меняет поле длины в заголовке,
        /// а winws добавляет байты в хвост датаграммы. Поэтому число из конфига
        /// не применяется, и его надо сохранить — иначе из отчёта непонятно,
        /// чего именно мы не сделали.
        /// </summary>
        public List<ProfileUdpLen> UdpLenMods = new List<ProfileUdpLen>();

        public bool Ok { get { return ProfilesUsable > 0 && !Lua && !ListsMissing; } }

        public string Summary()
        {
            if (Lua) return "zapret 2 (Lua) — своим движком не исполнить";

            if (ListsMissing)
                return "нет файлов списков (" + MissingFiles + " шт.) — движок не установлен, " +
                       "исполнять нечего: без списков обход трогал бы весь трафик";

            if (ProfilesTotal == 0) return "в стратегии нет профилей";

            string text = "профилей " + ProfilesUsable + " из " + ProfilesTotal;

            if (Unsupported.Count > 0) text += ", не поддержано опций: " + Unsupported.Count;
            if (Dropped.Count > 0) text += ", выброшено: " + Dropped.Count;

            return text;
        }

        /// <summary>Строка для лога: неподдержанное — по одному в строке.</summary>
        public string Detail()
        {
            List<string> lines = new List<string>();

            lines.Add(Summary());

            foreach (string d in Dropped) lines.Add("выброшен профиль: " + d);
            foreach (string u in Unsupported) lines.Add("не поддержано: " + u);

            return string.Join("\n", lines.ToArray());
        }
    }

    /// <summary>
    /// TTL-модификация, которую просит профиль.
    ///
    /// Это параметры ПРОФИЛЯ, а не процесса. Признаки: в справке движка они
    /// стоят в одном ряду с `--dpi-desync-*` («set TTL for original packets»),
    /// а blockcheck.sh передаёт их В ОДНОЙ команде с техникой, то есть они
    /// меняют пакеты конкретного профиля, а не фильтр перехвата. Глобальные
    /// флаги (`--wf-*`) живут до первого `--new` и на технику не влияют.
    ///
    /// Зачем вообще разбирать то, чего мы не исполняем: `--orig-ttl=1` и
    /// `--dup-ttl` меняют поведение обхода, и «не поддержано» без значения
    /// ничего не объясняет. Плюс это ловит опечатку в чужом конфиге до запуска.
    /// </summary>
    public sealed class ProfileTtl
    {
        /// <summary>Имя профиля, к которому относятся значения.</summary>
        public string Profile = "";

        /// <summary>TTL настоящих (не подставных) пакетов. 0 — не задан.</summary>
        public int OrigTtl;
        public int OrigTtl6;

        /// <summary>
        /// Авто-TTL как в конфиге: `-3`, `+1`, `2:2-12`, `-`.
        ///
        /// Строкой, а не числом: у winws это выражение (дельта и границы), и
        /// разбирать его в int значило бы соврать про половину вариантов.
        /// </summary>
        public string OrigAutoTtl = "";
        public string OrigAutoTtl6 = "";

        /// <summary>Условие применения модификации: `s1`, `d1`, `n5`.</summary>
        public string OrigModStart = "";
        public string OrigModCutoff = "";

        /// <summary>TTL дублей (тех самых, что шлёт `--dup`). 0 — не задан.</summary>
        public int DupTtl;
        public int DupTtl6;
        public string DupAutoTtl = "";
        public string DupAutoTtl6 = "";

        public bool Any
        {
            get
            {
                return OrigTtl > 0 || OrigTtl6 > 0 ||
                       OrigAutoTtl.Length > 0 || OrigAutoTtl6.Length > 0 ||
                       OrigModStart.Length > 0 || OrigModCutoff.Length > 0 ||
                       DupTtl > 0 || DupTtl6 > 0 ||
                       DupAutoTtl.Length > 0 || DupAutoTtl6.Length > 0;
            }
        }

        public string Describe()
        {
            List<string> parts = new List<string>();

            if (OrigTtl > 0) parts.Add("orig-ttl=" + OrigTtl);
            if (OrigTtl6 > 0) parts.Add("orig-ttl6=" + OrigTtl6);
            if (OrigAutoTtl.Length > 0) parts.Add("orig-autottl=" + OrigAutoTtl);
            if (OrigAutoTtl6.Length > 0) parts.Add("orig-autottl6=" + OrigAutoTtl6);
            if (OrigModStart.Length > 0) parts.Add("mod-start=" + OrigModStart);
            if (OrigModCutoff.Length > 0) parts.Add("mod-cutoff=" + OrigModCutoff);
            if (DupTtl > 0) parts.Add("dup-ttl=" + DupTtl);
            if (DupTtl6 > 0) parts.Add("dup-ttl6=" + DupTtl6);
            if (DupAutoTtl.Length > 0) parts.Add("dup-autottl=" + DupAutoTtl);
            if (DupAutoTtl6.Length > 0) parts.Add("dup-autottl6=" + DupAutoTtl6);

            return parts.Count == 0 ? "" : string.Join(" ", parts.ToArray());
        }
    }

    /// <summary>
    /// Запрошенная фрагментация IP-пакета: `--dpi-desync=ipfrag1` / `ipfrag2`
    /// и позиция `--dpi-desync-ipfrag-pos-tcp` / `-udp`.
    ///
    /// Это ПАРАМЕТР ПРОФИЛЯ, а не процесса. Признак тот же, что у TTL: в
    /// справке движка позиции стоят рядом с `--dpi-desync-*`, а `--new`
    /// разделяет профили — то есть у каждого профиля своя позиция, и общий
    /// фильтр перехвата тут ни при чём.
    ///
    /// Почему в модели, хотя мы этого не делаем: `ipfrag2` режет НАСТОЯЩИЙ
    /// пакет на два IP-фрагмента (см. `ip_frag` в `darkmagic.c`), и профиль с
    /// ним ведёт себя иначе, чем без него. Молча выкинуть — значит получить
    /// «стратегия работает» и виноватый движок. А позиция нужна, чтобы
    /// отчёт называл конкретику, а не «что-то не поддержано».
    ///
    /// У `ipfrag1` и `ipfrag2` разный смысл, и путать их нельзя:
    ///   * `ipfrag1` — ПЕРВАЯ стадия: в отправляемый пакет добавляется
    ///     заголовок fragment (`FOOL_IPFRAG1` в `darkmagic.c:333`), то есть
    ///     это модификация того пакета, который уходит;
    ///   * `ipfrag2` — ВТОРАЯ стадия: настоящий пакет разрезается по позиции
    ///     и уходит двумя фрагментами (`desync.c:2677` для TCP и `:3344`
    ///     для UDP).
    /// </summary>
    public sealed class ProfileFrag
    {
        /// <summary>Имя профиля, к которому относится запрос.</summary>
        public string Profile = "";

        /// <summary>Просили `ipfrag1` (заголовок fragment, первая стадия).</summary>
        public bool First;

        /// <summary>Просили `ipfrag2` (разрез настоящего пакета, вторая стадия).</summary>
        public bool Second;

        /// <summary>Позиция для TCP. 0 — не задана.</summary>
        public int PosTcp;

        /// <summary>Позиция для UDP. 0 — не задана.</summary>
        public int PosUdp;

        /// <summary>
        /// Позиция, заданная БЕЗ семейства (`--dpi-desync-ipfrag-pos`).
        ///
        /// В winws такой опции нет — там раздельно `-tcp` и `-udp`. Но
        /// намерение однозначно, а имя опции могли написать по памяти, поэтому
        /// разбираем и говорим, как она называется на самом деле.
        /// </summary>
        public int PosAny;

        /// <summary>
        /// Фрагментацию просили ОПЦИЕЙ (`--dpi-desync-ipfrag2=1`), а не режимом.
        ///
        /// В winws такой опции нет. Нужно это, чтобы профиль без
        /// `--dpi-desync` не получил технику по умолчанию: он просил
        /// фрагментацию, и подменить её разрезом значило бы соврать.
        /// </summary>
        public bool AliasUsed;

        public bool Any
        {
            get
            {
                return First || Second || PosTcp > 0 || PosUdp > 0 || PosAny > 0;
            }
        }

        public string Describe()
        {
            List<string> parts = new List<string>();

            if (First) parts.Add("ipfrag1");
            if (Second) parts.Add("ipfrag2");
            if (PosTcp > 0) parts.Add("pos-tcp=" + PosTcp);
            if (PosUdp > 0) parts.Add("pos-udp=" + PosUdp);
            if (PosAny > 0) parts.Add("pos=" + PosAny);

            return parts.Count == 0 ? "" : string.Join(" ", parts.ToArray());
        }
    }

    /// <summary>
    /// Параметры `udplen`: на сколько удлинить датаграмму и чем заполнить хвост.
    ///
    /// Параметр ПРОФИЛЯ: в справке движка обе опции стоят в ряду
    /// `--dpi-desync-*`, и в zapret2 тот же приём задаётся на профиль
    /// (`--lua-desync=udplen:increment=32`).
    ///
    /// Что делает winws (проверено по исходникам, а не по названию):
    /// `prepare_udp_segment4` дописывает `increment` байт в КОНЕЦ payload,
    /// заполняя их `udplen-pattern` (или нулями), и отправляет этот пакет
    /// ВМЕСТО настоящего (`desync.c:3302-3312`). Отрицательный increment
    /// укорачивает payload (`darkmagic.c:402-408`).
    ///
    /// Наш `Technique.UdpLen` — другая техника с тем же именем: он меняет поле
    /// длины в заголовке UDP, а payload не трогает, и отправляет такой пакет
    /// ПЕРЕД настоящим. Поэтому профиль исполняется, но ведёт себя иначе, и
    /// число из конфига мы не применяем — о чём и говорим в отчёте.
    /// </summary>
    public sealed class ProfileUdpLen
    {
        /// <summary>Имя профиля, к которому относятся значения.</summary>
        public string Profile = "";

        /// <summary>
        /// Значение по умолчанию самого движка: `UDPLEN_INCREMENT_DEFAULT` = 2
        /// (`params.h:37`, `params.c:238`). Не ноль: если опции нет, winws всё
        /// равно добавляет два байта, и «0» в модели соврал бы.
        /// </summary>
        public int Increment = 2;

        /// <summary>Была ли опция increment в конфиге (или остался дефолт).</summary>
        public bool IncrementSet;

        /// <summary>Заполнение хвоста как в конфиге: `@file`, `0xHEX`, пусто.</summary>
        public string Pattern = "";

        /// <summary>Стал ли `udplen` техникой этого профиля (а не просто опцией).</summary>
        public bool Used;

        /// <summary>
        /// `udplen` написан ОПЦИЕЙ (`--dpi-desync-udplen=N`), а не режимом.
        ///
        /// В winws такой опции нет. Признак нужен, чтобы профиль без
        /// `--dpi-desync` получил именно udplen, а не технику по умолчанию
        /// (`TechniqueOptions.Kind` по умолчанию — split).
        /// </summary>
        public bool AliasUsed;

        public bool Any
        {
            get { return IncrementSet || Pattern.Length > 0 || Used; }
        }

        public string Describe()
        {
            List<string> parts = new List<string>();

            if (IncrementSet) parts.Add("increment=" + Increment);
            if (Pattern.Length > 0) parts.Add("pattern=" + Pattern);
            if (Used) parts.Add("используется");

            return parts.Count == 0 ? "" : string.Join(" ", parts.ToArray());
        }
    }

    /// <summary>
    /// Разбор аргументов `winws` в нашу внутреннюю модель (ROADMAP P10.5).
    ///
    /// Зачем это вообще: у нас 22 стратегии Flowseal уже разобраны в
    /// `strategies.json` — то есть работа проделана, и она проверена на живых
    /// провайдерах. Если наш движок умеет исполнять те же описания, человек
    /// переключает «движок: встроенный / zapret» и видит ТЕ ЖЕ стратегии.
    /// Иначе выбор движка означал бы «другие стратегии», и сравнивать нечего.
    ///
    /// Что разбирается: порты (`--filter-tcp` / `--filter-udp`), списки
    /// (`--hostlist`, `--ipset` и их исключения), техника (`--dpi-desync` с
    /// параметрами), fooling, повторы, файлы фейков.
    ///
    /// Что не разбирается и почему — см. Unsupported. Ключевое:
    ///   * `--filter-l7` (discord/stun/quic) требует распознавания протокола
    ///     по содержимому: у нас его нет, и притворяться нельзя;
    ///   * `--lua-desync` (весь zapret2) — это исполняемый Lua, а не опции;
    ///   * `ts` в fooling — нужны TCP timestamps, которых мы не ставим;
    ///   * `--orig-ttl` / `--dup-ttl` и родня — TTL пакетов мы не правим вовсе,
    ///     а blockcheck.sh строит на этом два отдельных приёма (см. ProfileTtl);
    ///   * `ipfrag1` / `ipfrag2` — фрагментации IP у нас нет: ни сборки, ни
    ///     разрезания пакета по позиции (см. ProfileFrag);
    ///   * `udplen` — исполняется, но ДРУГИМ приёмом: winws дописывает байты
    ///     в хвост датаграммы, наш движок меняет поле длины в заголовке
    ///     (см. ProfileUdpLen).
    /// </summary>
    public static class WinwsCompat
    {
        /// <summary>Разобрать стратегию. placeholders — ${BIN}, ${LISTS} и прочее.</summary>
        public static CompatResult Parse(Strategy strategy, Dictionary<string, string> placeholders)
        {
            CompatResult result = new CompatResult();

            if (strategy == null) return result;

            // ---- глобальные опции: они про перехват, а не про технику
            foreach (string raw in strategy.GlobalArgs)
            {
                string arg = Substitute(raw, placeholders);

                string name, value;
                SplitOption(arg, out name, out value);

                switch (name)
                {
                    case "--wf-tcp":
                    case "--wf-tcp-out":
                        result.WfTcp = value;
                        break;

                    case "--wf-udp":
                    case "--wf-udp-out":
                        result.WfUdp = value;
                        break;

                    case "--debug":
                    case "--lua-init":
                    case "--blob":
                    case "--payload":
                        break;      // к обходу не относится

                    default:
                        Note(result, name + " (глобальная)");
                        break;
                }
            }

            // ---- профили: каждый — свой набор опций, как `--new` у winws
            result.ProfilesTotal = strategy.Profiles.Count;

            foreach (StrategyProfile source in strategy.Profiles)
            {
                string reason;
                OwnProfile profile = ParseProfile(source, placeholders, result, out reason);

                if (profile == null)
                {
                    string name = source.Name.Length > 0 ? source.Name : source.Label;

                    result.Dropped.Add(name + (reason.Length > 0 ? " (" + reason + ")" : ""));
                    continue;
                }

                result.Profiles.Add(profile);
                result.ProfilesUsable++;
            }

            if (result.Lua)
            {
                // Профили уже разобраны, но техники в них нет: у v2 всё
                // поведение живёт в Lua-скрипте. Оставлять набор в таком виде
                // нельзя — он бы «работал» и не делал ничего.
                result.Profiles = new OwnProfileSet();
                result.ProfilesUsable = 0;
            }

            // Списки не найдены — это не «стратегия плохая», а «движок не
            // установлен». Различать обязательно: на чистой машине и в CI
            // иначе получается «профилей 1 из 9» и виноват наш движок.
            //
            // Условие «хоть один файл не найден», а не «ни одного профиля»:
            // часть профилей живёт на inline-доменах (--hostlist-domains) и
            // выживает без файлов, из-за чего «1 из 9» выглядело как успех.
            if (result.MissingFiles > 0) result.ListsMissing = true;

            return result;
        }

        private static OwnProfile ParseProfile(StrategyProfile source,
                                               Dictionary<string, string> placeholders,
                                               CompatResult result,
                                               out string reason)
        {
            reason = "";

            OwnProfile profile = new OwnProfile
            {
                Name = source.Name.Length > 0 ? source.Name : source.Label,
                TcpPorts = new List<int>(),
                UdpPorts = new List<int>(),
                Technique = new TechniqueOptions()
            };

            OwnFilter filter = new OwnFilter();

            bool anyProtocol = false;
            bool udpProfile = false;

            // Был ли в профиле `--dpi-desync` вообще. Нужно для «опций, которые
            // в winws называются режимами»: без этой строки профиль с
            // `--dpi-desync-udplen=64` получил бы технику по умолчанию (split),
            // то есть делал бы не то, что просили.
            bool desyncSeen = false;

            string fakeTls = "", fakeQuic = "", fakeHttp = "", fakeStun = "", fakeDiscord = "";

            ProfileTtl ttl = new ProfileTtl { Profile = profile.Name };

            // Фрагментация IP и параметры udplen — тоже параметры профиля,
            // поэтому у каждого профиля своя запись (см. ProfileFrag, ProfileUdpLen).
            ProfileFrag frag = new ProfileFrag { Profile = profile.Name };
            ProfileUdpLen udplen = new ProfileUdpLen { Profile = profile.Name };

            foreach (string raw in source.Args)
            {
                string arg = Substitute(raw, placeholders);

                string name, value;
                SplitOption(arg, out name, out value);

                switch (name)
                {
                    // ---- порты
                    case "--filter-tcp":
                        AddPorts(profile.TcpPorts, value, result, name);
                        break;

                    case "--filter-udp":
                        AddPorts(profile.UdpPorts, value, result, name);
                        udpProfile = true;
                        break;

                    case "--filter-l3":
                        // ipv4/ipv6: наш движок разбирает только IPv4
                        if (value.IndexOf("ipv6", StringComparison.OrdinalIgnoreCase) >= 0)
                            Note(result, name + "=" + value + " (только IPv4)");
                        break;

                    case "--filter-l7":
                        // Распознавание протокола по содержимому — единственное,
                        // чего у нас нет принципиально. Профиль выбросить целиком
                        // нельзя: у него бывают и порты. Оставляем, но говорим.
                        Note(result, name + "=" + value +
                                     " (нет распознавания протокола — профиль работает по портам)");
                        break;

                    // ---- списки
                    case "--hostlist":
                        LoadList(filter, value, false, result);
                        break;

                    case "--hostlist-exclude":
                        LoadList(filter, value, true, result);
                        break;

                    case "--ipset":
                        LoadIpSet(filter, value, false, result);
                        break;

                    case "--ipset-exclude":
                        LoadIpSet(filter, value, true, result);
                        break;

                    case "--hostlist-domains":
                        foreach (string d in value.Split(','))
                            filter.AddHost(d.Trim());
                        break;

                    case "--hostlist-exclude-domains":
                        foreach (string d in value.Split(','))
                            filter.AddExcludeHost(d.Trim());
                        break;

                    // ---- техника
                    case "--dpi-desync":
                        desyncSeen = true;
                        ParseDesync(value, profile.Technique, result, frag);
                        break;

                    case "--dpi-desync-split-pos":
                        AddPositions(profile.Technique, value);
                        break;

                    case "--dpi-desync-repeats":
                        profile.Technique.Repeats = Clamp(Int(value, profile.Technique.Repeats), 1, 16);
                        break;

                    case "--dpi-desync-split-seqovl":
                        profile.Technique.Overlap = Clamp(Int(value, 0), 0, 1400);
                        break;

                    case "--dpi-desync-fooling":
                        ParseFooling(value, profile.Technique, result);
                        break;

                    case "--dpi-desync-badseq-increment":
                        // шаг для badseq у нас равен длине payload; своё значение
                        // поддержим, только если оно осмысленное
                        Note(result, name + "=" + value + " (шаг берётся из длины payload)");
                        break;

                    case "--dpi-desync-any-protocol":
                        anyProtocol = true;
                        break;

                    case "--dpi-desync-cutoff":
                        // «перестать после N срабатываний в соединении»: у нас
                        // нет учёта соединений, только пакетов
                        Note(result, name + "=" + value + " (нет учёта соединений)");
                        break;

                    // ---- длина UDP (udplen) и фрагментация IP (ipfrag)
                    //
                    // Обе группы — параметры ПРОФИЛЯ: в справке движка они стоят
                    // рядом с `--dpi-desync-*`, а `--new` разделяет профили.
                    //
                    // Имена ниже — настоящие, из самого winws
                    // (`nfqws.c:2220-2239`): раздельно `-ipfrag-pos-tcp` и
                    // `-ipfrag-pos-udp`, а `--dpi-desync-udplen` и
                    // `--dpi-desync-ipfrag2` в движке НЕ существуют — это
                    // РЕЖИМЫ `--dpi-desync=`. Проверено поиском литерала в
                    // winws.exe и winws2.exe.
                    //
                    // Поэтому «опции без семейства» и «режим, написанный как
                    // опция» разбираются отдельно: намерение в чужом конфиге
                    // однозначно, но человек должен узнать, что в движке это
                    // называется иначе — иначе он будет искать опечатку не там.
                    case "--dpi-desync-udplen-increment":
                    {
                        int increment = Clamp(Int(value, udplen.Increment), -32768, 32767);

                        udplen.Increment = increment;
                        udplen.IncrementSet = true;

                        // winws дописывает |N| байт в хвост payload и отправляет
                        // этот пакет вместо настоящего (`desync.c:3302-3312`,
                        // `darkmagic.c:422-426`). Наш udplen меняет поле длины в
                        // заголовке — то есть другое действие с другим
                        // результатом на проводе. Значение поэтому не
                        // применяется, и об этом надо сказать числом.
                        Note(result, name + "=" + value +
                                     " (winws дописывает байты в хвост датаграммы, " +
                                     "наш udplen меняет поле длины заголовка — значение не применяется)");
                        break;
                    }

                    case "--dpi-desync-udplen-pattern":
                        udplen.Pattern = value;

                        // Хвост в нашей реализации не дописывается вовсе (меняется
                        // только поле длины в заголовке), поэтому шаблону некуда
                        // деться. «Добиваем нулями» было бы неправдой.
                        Note(result, name + "=" + value +
                                     " (хвост датаграммы мы не дописываем — шаблон не подставляем)");
                        break;

                    case "--dpi-desync-udplen":
                        // Не опция движка, а режим. Значение всё равно читаем:
                        // `--dpi-desync-udplen=64` пишут именно в смысле
                        // «удлинить на 64», и терять это число незачем.
                        udplen.AliasUsed = true;

                        if (value.Length > 0)
                        {
                            udplen.Increment = Clamp(Int(value, udplen.Increment), -32768, 32767);
                            udplen.IncrementSet = true;
                        }

                        Note(result, name + "=" + value +
                                     " (в winws это режим --dpi-desync=udplen, " +
                                     "длина задаётся --dpi-desync-udplen-increment)");
                        break;

                    case "--dpi-desync-ipfrag-pos-tcp":
                    case "--dpi-desync-ipfrag-pos-udp":
                    {
                        int pos = Int(value, 0);

                        if (name == "--dpi-desync-ipfrag-pos-tcp") frag.PosTcp = pos;
                        else frag.PosUdp = pos;

                        // Проверки движка (`nfqws.c:2964-2986`): 1..9216 и кратность
                        // восьми, иначе winws не стартует вовсе. Ловить это ДО
                        // запуска дешевле, чем объяснять «стратегия не помогла».
                        if (pos < 1 || pos > 9216)
                            Note(result, name + "=" + value + " (вне 1..9216 — winws такую не примет)");
                        else if ((pos & 7) != 0)
                            Note(result, name + "=" + value + " (не кратна 8 — winws такую не примет)");

                        Note(result, name + "=" + value +
                                     " (позиция разобрана, но фрагментацию IP мы не делаем)");
                        break;
                    }

                    case "--dpi-desync-ipfrag-pos":
                        // В winws такой опции нет: там раздельно -tcp и -udp.
                        // Намерение однозначно, поэтому разбираем и называем
                        // настоящее имя — а не «не разбирается».
                        frag.PosAny = Int(value, 0);
                        Note(result, name + "=" + value +
                                     " (в winws раздельно: -ipfrag-pos-tcp и -ipfrag-pos-udp)");
                        break;

                    case "--dpi-desync-ipfrag2":
                        // В winws это режим, а не опция. `=0` — «выключено»,
                        // и такой строке технику приписывать нельзя.
                        if (!IsOff(value))
                        {
                            frag.Second = true;
                            frag.AliasUsed = true;
                        }

                        Note(result, name + "=" + value +
                                     " (в winws это режим --dpi-desync=ipfrag2, " +
                                     "а фрагментацию IP мы не делаем)");
                        break;

                    case "--dpi-desync-split-seqovl-pattern":
                        // Опция есть в движке и в наших стратегиях, но у нас
                        // перекрытие заполняется своим фейком: свой шаблон
                        // подставить некуда. Без причины в отчёте строка
                        // «--dpi-desync-split-seqovl-pattern» ничего не объясняет.
                        Note(result, name + "=" + Path.GetFileName(value) +
                                     " (перекрытие заполняем своим фейком, шаблон не подставляем)");
                        break;

                    // ---- файлы фейков
                    case "--dpi-desync-fake-tls":
                        fakeTls = value;
                        break;

                    case "--dpi-desync-fake-quic":
                    case "--dpi-desync-fake-unknown-udp":
                        fakeQuic = value;
                        break;

                    case "--dpi-desync-fake-http":
                        fakeHttp = value;
                        break;

                    case "--dpi-desync-fake-stun":
                        fakeStun = value;
                        break;

                    // Discord-голос: у Flowseal это отдельная опция, но payload
                    // тот же STUN-совместимый. Игнорировать её значит потерять
                    // именно тот файл, которым обходится голос.
                    case "--dpi-desync-fake-discord":
                        fakeDiscord = value;
                        break;

                    case "--dpi-desync-fake-tls-mod":
                    case "--dpi-desync-hostfakesplit-mod":
                    case "--dpi-desync-fakedsplit-pattern":
                    case "--dpi-desync-fake-unknown":
                    case "--ip-id":
                        Note(result, name);
                        break;

                    // ---- TTL подставного пакета
                    //
                    // Наш движок TTL не ставит (см. ниже), но значение всё
                    // равно проверяем: winws читает его как `(uint8_t)atoi()`
                    // (refs/zapret-upstream/nfq/nfqws.c:2811), и `300` молча
                    // превращается в 44. Без этой строки в отчёте было бы
                    // только «опция не разбирается», а настоящая причина
                    // («в конфиге написано одно, работает другое») не названа.
                    //
                    // Ветка нужна именно потому, что опция уходила в default:
                    // там нельзя добавить причину, не потеряв общую фразу.
                    case "--dpi-desync-ttl":
                    case "--dpi-desync-ttl6":
                    {
                        Note(result, name + " (наш движок такую опцию не разбирает)");

                        string ttlNote = Preflight.TtlProblemText(name, value);
                        if (ttlNote.Length > 0) Note(result, ttlNote);

                        break;
                    }

                    // ---- TTL пакетов профиля
                    //
                    // blockcheck.sh применяет два приёма, которых нет ни в одной
                    // нашей стратегии:
                    //   * `--orig-ttl=1 --orig-mod-start=s1 --orig-mod-cutoff=d1` —
                    //     пустой ACK в ответ на SYN,ACK умирает, не дойдя ни до DPI,
                    //     ни до сервера, а недостающий ACK уезжает в первом пакете
                    //     данных;
                    //   * `--dup-ttl` / `--dup-autottl` — дубли (`--dup` вместе с
                    //     `--dup-fooling=md5sig`) умирают по дороге; без этого
                    //     сервер видит два рукопожатия подряд и отвечает с
                    //     задержкой около секунды.
                    //
                    // Наш движок TTL не правит вовсе, поэтому ни один из приёмов
                    // не воспроизводится. Молчать нельзя: стратегия с этими
                    // опциями ведёт себя иначе, чем без них, и человек должен
                    // видеть, чего именно не хватает.
                    case "--orig-ttl":
                        ttl.OrigTtl = Int(value, 0);
                        Note(result, name + "=" + value + " (TTL пакетов не правим)");
                        break;

                    case "--orig-ttl6":
                        ttl.OrigTtl6 = Int(value, 0);
                        Note(result, name + "=" + value + " (TTL пакетов не правим)");
                        break;

                    case "--orig-autottl":
                        ttl.OrigAutoTtl = TtlText(value);
                        Note(result, name + "=" + value + " (авто-TTL не считаем)");
                        break;

                    case "--orig-autottl6":
                        ttl.OrigAutoTtl6 = TtlText(value);
                        Note(result, name + "=" + value + " (авто-TTL не считаем)");
                        break;

                    case "--orig-mod-start":
                        ttl.OrigModStart = TtlText(value);
                        Note(result, name + "=" + value + " (условие TTL-модификации, а её нет)");
                        break;

                    case "--orig-mod-cutoff":
                        ttl.OrigModCutoff = TtlText(value);
                        Note(result, name + "=" + value + " (условие TTL-модификации, а её нет)");
                        break;

                    case "--dup-ttl":
                    case "--dup-ttl6":
                    case "--dup-autottl":
                    case "--dup-autottl6":
                        if (name == "--dup-ttl") ttl.DupTtl = Int(value, 0);
                        else if (name == "--dup-ttl6") ttl.DupTtl6 = Int(value, 0);
                        else if (name == "--dup-autottl") ttl.DupAutoTtl = TtlText(value);
                        else ttl.DupAutoTtl6 = TtlText(value);

                        // TTL дублей: сами дубли (`--dup`) мы не отправляем, поэтому
                        // ограничивать нечего. Говорим об этом всегда, а не только
                        // когда `--dup` есть в профиле: человек видит в конфиге
                        // настройку, и «она у нас не работает» — факт, а не догадка.
                        // Делать исключение «без --dup это ни на что не влияет»
                        // значило бы завести правило, которое молча устареет, как
                        // только движок научится отправлять дубли.
                        Note(result, name + "=" + value +
                                     " (дубли не отправляем: --dup не поддержан)");
                        break;

                    // ---- zapret2
                    case "--lua-desync":
                        result.Lua = true;
                        Note(result, "--lua-desync (это Lua, а не опции)");
                        break;

                    case "--new":
                        break;

                    default:
                        if (name.StartsWith("--", StringComparison.Ordinal))
                        {
                            // Незнакомая опция: не глотаем молча, но и причину не
                            // выдумываем. «Наш движок её не разбирает» — правда
                            // независимо от того, есть ли она в winws: разбирает
                            // её в итоге наш код, а не чужой бинарник.
                            Note(result, name + " (наш движок такую опцию не разбирает)");
                        }
                        break;
                }
            }

            // ---- собираем профиль
            if (profile.TcpPorts.Count == 0 && profile.UdpPorts.Count == 0)
            {
                // Профиль без портов у winws значит «все порты из --wf-*».
                // У нас «все» — это весь TCP, то есть банк и госуслуги тоже.
                // Такой профиль честнее выбросить, чем включить вслепую.
                reason = "нет портов";
                return null;
            }

            profile.Technique.AnyProtocol = anyProtocol;

            // Техника не задана `--dpi-desync`, но задана опцией, которая в
            // winws режим. Разбирать это молча нельзя: `TechniqueOptions.Kind`
            // по умолчанию — split, и профиль с `--dpi-desync-udplen=64`
            // резал бы TCP вместо того, чтобы менять длину UDP.
            if (!desyncSeen)
            {
                if (udplen.AliasUsed) profile.Technique.Kind = Technique.UdpLen;
                else if (frag.AliasUsed) profile.Technique.Kind = Technique.Off;
            }

            // UDP: «fake» здесь — самостоятельная техника, а не префикс
            // к TCP-разрезанию. В TCP-разборе `fake` идёт перед основной
            // техникой, и парсер ставит Kind=Off + префикс. Для UDP основной
            // техники нет вовсе, значит было бы «ничего не делать».
            if (udpProfile &&
                profile.Technique.Kind == Technique.Off &&
                profile.Technique.Prefix != null &&
                profile.Technique.Prefix.Contains(Technique.Fake))
            {
                profile.Technique.Kind = Technique.Fake;
                profile.Technique.Prefix.Clear();
            }

            // `udplen` — единственный приём, который из этой группы мы реально
            // исполняем (в своём виде). Запоминаем, что он стал техникой
            // профиля: по этому признаку в отчёт идёт строка о том, ЧЕМ наш
            // udplen отличается от winws, а не только «опция разобрана».
            bool udplenTechnique = profile.Technique.Kind == Technique.UdpLen;

            udplen.Used = udplenTechnique && udpProfile;

            // udplen существует только для UDP (`desync_valid_second_stage_udp`
            // в desync.c:179-182): в TCP-профиле winws такую комбинацию не
            // примет вовсе. У нас же Kind=UdpLen в TCP-ветке не даёт ничего —
            // то есть профиль выглядел бы рабочим и молчал.
            if (udplenTechnique && !udpProfile)
            {
                profile.Technique.Kind = Technique.Off;

                Note(result, "udplen в TCP-профиле (в winws он только для UDP)");
            }

            if (udplen.Used)
                Note(result, "udplen (winws дописывает байты в хвост датаграммы, " +
                             "наш udplen меняет поле длины заголовка — исполняется иначе)");

            // `fake,udplen` на UDP: winws отправляет фейк, потом датаграмму с
            // хвостом, а наш `Desync.BuildUdp` делает ОДНУ технику и префикс не
            // смотрит вовсе. Оставить префикс в модели значило бы показать в
            // отчёте «fake+udplen», чего движок не сделает.
            if (udplen.Used &&
                profile.Technique.Prefix != null &&
                profile.Technique.Prefix.Count > 0)
            {
                Note(result, "--dpi-desync=fake,udplen (наш UDP-путь делает одну технику: " +
                             "фейк не отправляем)");

                profile.Technique.Prefix.Clear();
            }

            // ---- профиль, который ничего не делает, — не профиль
            //
            // Сюда попадает конфиг, где единственная техника — фрагментация IP
            // (`--dpi-desync=ipfrag1` или `ipfrag2`) или udplen в TCP-профиле:
            // у нас от них не остаётся ничего, то есть Kind стал Off и префикса
            // нет. Такой профиль в работе молча пропускал бы пакеты, а в отчёте
            // считался бы исполнённым — ровно тот обман, из-за которого
            // виноватым выглядит движок. Поэтому выбрасываем, но с причиной.
            //
            // Профиль, где ipfrag идёт ВТОРОЙ стадией после настоящей техники
            // (`--dpi-desync=fake,ipfrag2`), сюда не попадает: фейк работает,
            // а про потерянную фрагментацию уже сказано в Unsupported.
            //
            // Условие намеренно узкое (только наши две группы), а не «любой
            // профиль без техники»: `--dpi-desync=off` в чужих наборах значит
            // «этот профиль ничего не делает» осознанно, и трогать его — уже
            // другая задача с другими последствиями для счётчиков.
            if (profile.Technique.Kind == Technique.Off &&
                (profile.Technique.Prefix == null || profile.Technique.Prefix.Count == 0) &&
                (frag.Any || udplenTechnique))
            {
                reason = frag.Any
                    ? "только фрагментация IP (" + frag.Describe() + ") — её мы не делаем"
                    : "udplen только для UDP — в этом профиле он ничего бы не менял";

                return null;
            }

            // Файл фейка. У UDP приоритет у того, что относится к голосу:
            // STUN и discord — это и есть RTC, ради которого всё делается.
            string fakeFile = udpProfile
                ? FirstFake(fakeStun, fakeDiscord, fakeQuic)
                : fakeTls;

            if (fakeFile.Length == 0) fakeFile = udpProfile ? "" : fakeHttp;
            if (fakeFile.Length == 0 && fakeStun.Length > 0) fakeFile = fakeStun;

            if (fakeFile.Length > 0)
            {
                if (fakeFile == "!")
                {
                    // `!` в конфигах zapret — «фейк не из файла, а свой».
                    // Для нас это ровно то, что мы и так делаем генератором.
                }
                else if (File.Exists(fakeFile))
                {
                    profile.Technique.FakeFile = fakeFile;
                }
                else
                {
                    // Не ошибка: фейк сгенерируем сами, и это лучше, чем
                    // отправить мусор из несуществующего файла. Полный путь
                    // в отчёте — чтобы было видно, чего именно не хватает.
                    Note(result, "файл фейка не найден: " + fakeFile + " (сгенерируем сами)");
                }
            }

            if (filter.HasLimits)
            {
                profile.Filter = filter;
            }
            else if (IsPortOnlyUdp(profile))
            {
                // Профиль по UDP-портам без списков — это норма, а не ошибка.
                //
                // Голосовой Discord/STUN у Flowseal задан именно так:
                // `--filter-udp=19294-19344,50000-50100` и `--filter-l7=...`.
                // Списков доменов там нет и быть не может: у STUN нет SNI,
                // а цели определяются портами. Если такой профиль выбрасывать,
                // голос не обходится вообще — что и наблюдалось.
                //
                // Безопасность сохраняется: порты взяты из конфига стратегии,
                // а не «весь UDP».
            }
            else
            {
                // Без списков TCP-профиль трогал бы весь трафик на своих
                // портах, то есть весь интернет. Не то, чего ждёт человек,
                // включивший стратегию.
                reason = "нет списков целей — работал бы на весь трафик";
                return null;
            }

            // TTL-опции — часть профиля, поэтому запоминаем их только у профиля,
            // который реально пойдёт в работу: у выброшенного они ни на что не
            // влияют (в отчёте они уже названы строками Unsupported).
            if (ttl.Any) result.TtlMods.Add(ttl);

            // То же правило для фрагментации и udplen: модель нужна по тем
            // профилям, которые исполняются, иначе отчёт смешает «вот что
            // просили» с «вот что выбросили».
            if (frag.Any) result.FragMods.Add(frag);
            if (udplen.Any) result.UdpLenMods.Add(udplen);

            return profile;
        }

        /// <summary>
        /// UDP-профиль, у которого нет TCP-портов, а техника работает по UDP.
        ///
        /// Только такие профили можно оставить без списков целей: их границы —
        /// это порты из конфига. Всё остальное без списков трогало бы лишнее.
        /// </summary>
        private static bool IsPortOnlyUdp(OwnProfile profile)
        {
            if (profile == null) return false;
            if (profile.TcpPorts != null && profile.TcpPorts.Count > 0) return false;
            if (profile.UdpPorts == null || profile.UdpPorts.Count == 0) return false;

            TechniqueOptions technique = profile.Technique;

            return technique != null &&
                   (technique.Kind == Technique.Fake || technique.Kind == Technique.UdpLen);
        }

        /// <summary>Первый непустой путь — приоритет у STUN/Discord.</summary>
        private static string FirstFake(params string[] candidates)
        {
            foreach (string value in candidates)
                if (!string.IsNullOrEmpty(value)) return value;

            return "";
        }

        // ------------------------------------------------------------------ desync

        /// <summary>
        /// Разобрать `--dpi-desync=...` в набор техник.
        ///
        /// `frag` может быть null (публичный `ParseTechnique`): тогда имена
        /// `ipfrag1`/`ipfrag2` только называются в отчёте, а в модель профиля
        /// их некуда положить.
        /// </summary>
        private static void ParseDesync(string value, TechniqueOptions options,
                                        CompatResult result, ProfileFrag frag)
        {
            // `fake,multisplit` — цепочка: сначала фейк, потом основная техника.
            // `syndata,multidisorder` — то же с SYN.
            string main = "";

            foreach (string part in value.Split(','))
            {
                string name = part.Trim().ToLowerInvariant();
                if (name.Length == 0) continue;

                switch (name)
                {
                    case "fake":
                        options.Prefix.Add(Technique.Fake);
                        break;

                    case "syndata":
                        options.Prefix.Add(Technique.SynData);
                        break;

                    // ---- фрагментация IP: разбираем, но не исполняем
                    //
                    // `ipfrag1` — ПЕРВАЯ стадия (`desync_valid_first_stage`,
                    // desync.c:167): в пакет добавляется заголовок fragment,
                    // то есть это модификация того, что мы отправляем
                    // (`FOOL_IPFRAG1`, darkmagic.c:333 — и только для IPv6).
                    // `ipfrag2` — ВТОРАЯ стадия (desync.c:177 и :181): настоящий
                    // пакет режется на два IP-фрагмента по позиции
                    // (`ip_frag`, darkmagic.c; отправка — desync.c:2677 для TCP
                    // и :3344 для UDP).
                    //
                    // У нас нет ни сборки, ни разборки IP-фрагментов, поэтому
                    // оба имени уходят в Unsupported с причиной. Но именно
                    // ИМЕНЕМ, а не общим «--dpi-desync=ipfrag2» из default:
                    // иначе из отчёта не понять, фрагментация это или опечатка.
                    case "ipfrag1":
                        if (frag != null) frag.First = true;
                        Note(result, "--dpi-desync=ipfrag1 (заголовок fragment не ставим — " +
                                     "фрагментации IP у нас нет)");
                        break;

                    case "ipfrag2":
                        if (frag != null) frag.Second = true;
                        Note(result, "--dpi-desync=ipfrag2 (фрагментацию IP-пакета не делаем)");
                        break;

                    // ---- длина UDP
                    //
                    // `udplen` — вторая стадия для UDP (desync.c:179-182):
                    // winws отправляет датаграмму с дописанным хвостом ВМЕСТО
                    // настоящей. Наш `Technique.UdpLen` — свой приём с тем же
                    // именем (меняет поле длины в заголовке), поэтому техника
                    // ставится, а разница называется отдельной строкой в
                    // ParseProfile — там, где известно, стал ли udplen техникой
                    // профиля.
                    case "udplen":
                        if (main.Length > 0)
                        {
                            Note(result, "--dpi-desync: вторая техника udplen пропущена " +
                                         "(наш UDP-путь делает одну технику)");
                            break;
                        }

                        main = "udplen";
                        break;

                    case "split":
                    case "multisplit":
                    case "multidisorder":
                    case "hostfakesplit":
                    case "fakedsplit":
                        if (main.Length > 0)
                        {
                            // Две основные техники в одной строке наш движок не
                            // умеет: они по-разному меняют seq, и совместить их
                            // без полноценного конвейера winws нельзя.
                            Note(result, "--dpi-desync: вторая техника " + name + " пропущена");
                            break;
                        }

                        main = name;
                        break;

                    // Псевдонимы winws (`desync_mode_from_string`, desync.c:203-210).
                    // Без них `--dpi-desync=fakeddisorder` попадал в default, и
                    // стратегия оставалась вообще без техники. В каталоге v1
                    // таких стратегий четыре (stressozz.gVideo9/10/11, Yv17),
                    // и все — одиночный `fakeddisorder`.
                    //
                    // `main` здесь — КАНОНИЧЕСКОЕ имя, а не то, что написано в
                    // конфиге: ниже по нему выбирается техника.
                    case "disorder":
                    case "fakeddisorder":
                        // в winws это DESYNC_FAKEDDISORDER: разрез с обратным
                        // порядком кусков, то есть наш multidisorder
                        if (main.Length > 0)
                        {
                            Note(result, "--dpi-desync: вторая техника " + name + " пропущена");
                            break;
                        }

                        main = "multidisorder";
                        break;

                    case "split2":
                        // в winws это псевдоним multisplit (desync.c:207)
                        if (main.Length > 0)
                        {
                            Note(result, "--dpi-desync: вторая техника " + name + " пропущена");
                            break;
                        }

                        main = "multisplit";
                        break;

                    case "none":
                    case "off":
                        break;

                    // `tamper` (desync.c:223) правит payload DHT-пакета — это
                    // тоже вторая стадия, и её у нас нет. Называем отдельно,
                    // чтобы не смешивать с опечаткой.
                    case "tamper":
                        Note(result, "--dpi-desync=tamper (правку payload DHT не делаем)");
                        break;

                    default:
                        Note(result, "--dpi-desync=" + name);
                        break;
                }
            }

            switch (main)
            {
                case "split": options.Kind = Technique.Split; break;
                case "multisplit": options.Kind = Technique.MultiSplit; break;
                case "multidisorder": options.Kind = Technique.MultiDisorder; break;
                case "hostfakesplit": options.Kind = Technique.HostFakeSplit; break;
                case "fakedsplit": options.Kind = Technique.FakeSplit; break;
                case "udplen": options.Kind = Technique.UdpLen; break;
                default:
                    // Техника названа, но основной у нас не будет: это либо
                    // `none`/`off`, либо приём, которого мы не умеем
                    // (`ipfrag1`, `ipfrag2`, `tamper`). Оставлять Kind по
                    // умолчанию нельзя — `TechniqueOptions.Kind` инициализирован
                    // как split, и профиль с `--dpi-desync=ipfrag2` начинал бы
                    // РЕЗАТЬ TCP там, где просили фрагментацию. Это ровно тот
                    // случай, когда «работает, но не то» хуже отказа.
                    options.Kind = Technique.Off;
                    break;
            }
        }

        private static void ParseFooling(string value, TechniqueOptions options, CompatResult result)
        {
            foreach (string part in value.Split(','))
            {
                switch (part.Trim().ToLowerInvariant())
                {
                    case "badsum": options.BadSum = true; break;
                    case "badseq": options.BadSeq = true; break;
                    case "md5sig": options.Md5Sig = true; break;
                    case "datanoack": options.DataNoAck = true; break;
                    case "": break;

                    case "ts":
                        Note(result, "fooling ts (нужны TCP timestamps, мы их не ставим)");
                        break;

                    case "hopbyhop":
                        Note(result, "fooling hopbyhop (только IPv6)");
                        break;

                    default:
                        Note(result, "fooling " + part.Trim());
                        break;
                }
            }
        }

        // ------------------------------------------------------------------ helpers

        /// <summary>
        /// Разобрать только строку `--dpi-desync=...` в набор техник.
        ///
        /// Отдельный вход для тестов: цепочки вида `fake,multisplit` — это
        /// свойство парсера, а не конкретной стратегии из assets. Проверять их
        /// на живом наборе значит зависеть от того, что сегодня лежит в данных.
        /// </summary>
        public static TechniqueOptions ParseTechnique(string desync, out List<string> unsupported)
        {
            CompatResult scratch = new CompatResult();
            TechniqueOptions options = new TechniqueOptions();

            // frag = null: сюда приходят для проверки одной строки, и модель
            // профиля (позиции фрагментации) тут ни при чём — её место в Parse.
            if (!string.IsNullOrEmpty(desync)) ParseDesync(desync, options, scratch, null);

            unsupported = scratch.Unsupported;

            return options;
        }

        private static void AddPorts(List<int> ports, string value, CompatResult result, string option)
        {
            foreach (string part in value.Split(','))
            {
                string p = part.Trim();
                if (p.Length == 0) continue;

                if (p == "*")
                {
                    // «все порты» — нам нечего с этим сделать безопасно
                    Note(result, option + "=* (все порты не поддерживаются)");
                    continue;
                }

                int dash = p.IndexOf('-');

                if (dash > 0)
                {
                    int from = Int(p.Substring(0, dash), 0);
                    int to = Int(p.Substring(dash + 1), 0);

                    // диапазон разворачиваем в список: у нас порты — список,
                    // а не интервалы, и придумывать интервалы ради 50000-50100
                    // значит усложнить горячий путь ради одного конфига
                    if (from <= 0 || to < from || to - from > 512)
                    {
                        Note(result, option + "=" + p + " (диапазон слишком широкий)");
                        continue;
                    }

                    for (int port = from; port <= to; port++)
                        if (!ports.Contains(port)) ports.Add(port);

                    continue;
                }

                int single = Int(p, 0);
                if (single > 0 && single < 65536 && !ports.Contains(single)) ports.Add(single);
            }
        }

        private static void AddPositions(TechniqueOptions options, string value)
        {
            options.Positions.Clear();

            foreach (string part in value.Split(','))
            {
                int p = Int(part.Trim(), 0);
                if (p > 0 && !options.Positions.Contains(p)) options.Positions.Add(p);
            }

            if (options.Positions.Count > 0) options.Position = options.Positions[0];
        }

        private static void LoadList(OwnFilter filter, string path, bool exclude, CompatResult result)
        {
            if (!File.Exists(path))
            {
                // `*-user.txt` — личные дополнения, их отсутствие это норма:
                // поставка может их не содержать, а zapret работает и без них.
                // Считать их пропажей значит объявить «движок не установлен»
                // там, где всё в порядке.
                if (IsOptionalList(Path.GetFileName(path))) return;

                result.MissingFiles++;
                Note(result, "список не найден: " + Path.GetFileName(path));
                return;
            }

            filter.LoadHosts(path, exclude);
        }

        private static void LoadIpSet(OwnFilter filter, string path, bool exclude, CompatResult result)
        {
            if (!File.Exists(path))
            {
                if (IsOptionalList(Path.GetFileName(path))) return;

                result.MissingFiles++;
                Note(result, "ipset не найден: " + Path.GetFileName(path));
                return;
            }

            filter.LoadIpSet(path, exclude);
        }

        /// <summary>Файл, которого может не быть, и это не поломка.</summary>
        private static bool IsOptionalList(string fileName)
        {
            string name = (fileName ?? "").ToLowerInvariant();

            return name.EndsWith("-user.txt", StringComparison.Ordinal);
        }

        private static void SplitOption(string arg, out string name, out string value)
        {
            int eq = arg.IndexOf('=');

            if (eq < 0)
            {
                name = arg.Trim();
                value = "";
                return;
            }

            name = arg.Substring(0, eq).Trim();
            value = arg.Substring(eq + 1).Trim();
        }

        private static string Substitute(string arg, Dictionary<string, string> placeholders)
        {
            return Strategy.Substitute(arg, placeholders);
        }

        private static int Int(string text, int fallback)
        {
            int value;
            return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value)
                ? value
                : fallback;
        }

        /// <summary>
        /// Значение TTL-опции как есть, но приведённое к одному виду.
        ///
        /// `S1` и `s1` для winws — одно и то же, а `--orig-autottl=+1` встречается
        /// в blockcheck.sh рядом с `-3` и `2:2-12`. Поэтому не число, а строка:
        /// у авто-TTL это выражение (дельта и границы), и int соврал бы про
        /// половину вариантов.
        /// </summary>
        private static string TtlText(string value)
        {
            return (value ?? "").Trim().ToLowerInvariant();
        }

        private static int Clamp(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        /// <summary>
        /// Значение опции значит «выключено» (`0`, `off`, `no`, `false`).
        ///
        /// Нужно там, где чужой конфиг пишет режим как опцию: `--dpi-desync-ipfrag2=0`
        /// — это «не надо», и считать его запросом фрагментации значило бы
        /// выбросить рабочий профиль из-за строки, которая ничего не просит.
        /// </summary>
        private static bool IsOff(string value)
        {
            string text = (value ?? "").Trim().ToLowerInvariant();

            return text == "0" || text == "off" || text == "no" || text == "false" || text == "none";
        }

        /// <summary>
        /// Запомнить неподдержанное. Дубликаты не плодим: одна и та же опция
        /// в девяти профилях — это одна строка в отчёте, а не девять.
        /// </summary>
        private static void Note(CompatResult result, string what)
        {
            if (what.Length == 0) return;
            if (result.Unsupported.Contains(what)) return;

            result.Unsupported.Add(what);
        }
    }
}
