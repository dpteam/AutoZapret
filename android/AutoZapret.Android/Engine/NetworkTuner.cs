using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Threading;

namespace AutoZapret.Android.Engine
{
    /// <summary>
    /// Найденный рабочий профиль: техника + TTL.
    ///
    /// Хранится строкой вида `fake:12` или `split1`, чтобы лежать в настройках
    /// без сериализатора.
    /// </summary>
    public sealed class TuneProfile
    {
        public string PresetId = DesyncPreset.Split1.Id;

        /// <summary>TTL фейка. 0 — не используется этой техникой.</summary>
        public int Ttl;

        public static TuneProfile Parse(string text)
        {
            TuneProfile profile = new TuneProfile();

            if (string.IsNullOrEmpty(text)) return profile;

            int colon = text.IndexOf(':');

            if (colon < 0)
            {
                profile.PresetId = DesyncPreset.ById(text).Id;
                return profile;
            }

            profile.PresetId = DesyncPreset.ById(text.Substring(0, colon)).Id;

            int ttl;

            if (int.TryParse(text.Substring(colon + 1), out ttl)) profile.Ttl = ttl;

            return profile;
        }

        public string Format()
        {
            if (Ttl > 0) return PresetId + ":" + Ttl;

            return PresetId;
        }

        /// <summary>Человеческое описание для интерфейса.</summary>
        public string Describe()
        {
            DesyncPreset preset = DesyncPreset.ById(PresetId);

            if (preset.Id == DesyncPreset.Off.Id) return "обход не нужен";

            // У фейка TTL уже в имени пресета: «Фейк + TTL 8 (TTL 8)» читается
            // как ошибка, а не как настройка.
            if (preset.Fake) return "фейк TTL " + (Ttl > 0 ? Ttl : preset.FakeTtl);

            if (Ttl > 0) return preset.Name + " (TTL " + Ttl + ")";

            return preset.Name;
        }

        /// <summary>Перенести профиль в конфигурацию прокси.</summary>
        public void ApplyTo(DesyncConfig config)
        {
            if (config == null) return;

            DesyncPreset preset = DesyncPreset.ById(PresetId);

            preset.ApplyTo(config);

            if (preset.Fake && Ttl > 0) config.FakeTtl = Ttl;
        }
    }

    public sealed class TuneOutcome
    {
        public string NetworkKey = "";
        public string NetworkName = "";

        public TuneProfile Winner;

        /// <summary>Что проверяли и чем закончилось — для отчёта в интерфейсе.</summary>
        public List<string> Rows = new List<string>();

        public int Tested;
        public bool Ok;
        public string Detail = "";

        /// <summary>
        /// Перебор остановлен человеком. Отдельное поле, а не «Ok == false»:
        /// это разные ответы. При остановке найденное остаётся и предлагается,
        /// при провале — нет, и смешивать их нельзя: человек, нажавший
        /// «Остановить», не должен читать «не удалось» и решать, что обход
        /// не работает вовсе.
        /// </summary>
        public bool Cancelled;

        /// <summary>Сколько кандидатов успело пройти до остановки.</summary>
        public int Found;

        /// <summary>
        /// Через какой путь шёл замер. Честность отчёта: в VPN-режиме трафик
        /// человека идёт `tun → hev → наш SOCKS5`, а проба поднимает СВОЙ
        /// SOCKS5 на свободном порту и в tun не заходит вовсе. Молчать об этом
        /// нельзя: иначе «подобралось» и «не подобралось» читаются как факт о
        /// туннеле, которого проба не касалась.
        /// </summary>
        public string MeasuredVia = "";
    }

    /// <summary>
    /// Чем кончилась проверка одного профиля.
    ///
    /// Отдельное значение для «движок не поднялся» — потому что это НЕ провал
    /// техники. Слить их в `false` значит объявить сеть виноватой в нашей
    /// поломке, а вердикт «блок по SNI» человек пойдёт лечить не тем.
    /// </summary>
    internal enum VerifyResult
    {
        Failed = 0,
        Passed,
        EngineFailed
    }

    /// <summary>
    /// Автоподбор техники под конкретную сеть.
    ///
    /// Зачем. TTL фейка — не константа: он равен числу хопов до DPI. В одной
    /// сети это 8, в другой 5 или 12. Подобранный на МТС профиль на домашнем
    /// Wi-Fi не работает, и наоборот. Плюс сами сети блокируют по-разному: где-то
    /// хватает разреза, где-то нужен фейк.
    ///
    /// Что делает: перебирает техники и TTL, каждую проверяет НАСТОЯЩИМ
    /// соединением через наш же прокси (SOCKS5 + TLS-рукопожатие), запоминает
    /// победителя отдельно для каждой сети.
    ///
    /// Почему проверка идёт через прокси, а не «в лоб»: нам нужен именно тот
    /// путь, которым ходит трафик. Проверка в обход прокси показала бы
    /// работоспособность сети, а не обхода.
    ///
    /// Две вещи, без которых вердикт врал (проверено на Infinix X6831):
    ///
    /// 1. Движок. Для `fake` приложение запускает byedpi (`ShouldUseEngine`),
    ///    а проба всегда мерила наш собственный разрез. Итог: «все 14 техник
    ///    провалились», хотя ciadpi с `--fake -1 --ttl 8` отдавал 200 за
    ///    0.36 с. Теперь движок выбирается тем же правилом, что в работе.
    ///
    /// 2. Адрес. Первый адрес из ответа DoH может быть мёртвым по IP:
    ///    www.youtube.com → 142.251.150.4 не отвечает, а 173.194.220.136
    ///    (youtube.com) отдаёт 200. Поэтому пробуем несколько адресов и
    ///    отдельно проверяем, открывается ли TCP вообще.
    ///
    /// Почему не переключаем сети сами: обычное приложение на Android не имеет
    /// права включать и выключать Wi-Fi (нужны привилегии системы). Поэтому
    /// «подобрать для всех сетей» запоминает, что вторая сеть ещё не подобрана,
    /// и добирает её при следующем запуске, когда она станет активной.
    /// </summary>
    public static class NetworkTuner
    {
        /// <summary>Хост для проверки. YouTube — самый показательный на этих сетях.</summary>
        private const string TargetHost = "www.youtube.com";

        /// <summary>Запасной хост: если первый недоступен сам по себе, не считаем это провалом обхода.</summary>
        private const string BackupHost = "twitch.tv";

        private const int TrialTimeoutMs = 3500;

        /// <summary>
        /// Сколько ждём строку статуса HTTP после успешного TLS-рукопожатия.
        ///
        /// ЗАЧЕМ ЭТО ВООБЩЕ НУЖНО.
        /// Раньше проба возвращала `ssl.IsAuthenticated`, то есть «рукопожатие
        /// прошло». Этого мало: есть сети, где TLS поднимается, а данные после
        /// него молча выбрасываются. Замерено 04.12.2026 на `us.aws.cdn.hf.co`
        /// (адреса 15.236.x, 13.37.x): `connect()` за 86 мс, TLS-рукопожатие
        /// висит 20 с, plain `GET /` на порт 80 не возвращает НИ БАЙТА. Проба
        /// «по рукопожатию» на такой сети проходит, а сайт не открывается —
        /// и человек ищет причину в стратегии.
        ///
        /// Что требуем: строку статуса `HTTP/1.x`. Код при этом НЕ важен:
        /// у `cdn.discordapp.com` штатный ответ — 403, у `i.ytimg.com` — 404,
        /// и оба означают «данные доходят». Важно, что сервер заговорил.
        ///
        /// 1500 мс: живой сервер отвечает за 100-300 мс после рукопожатия,
        /// а 1,5 с не удлиняет перебор заметно (проба и так до 3,5 с).
        /// </summary>
        private const int HttpProbeTimeoutMs = 1500;

        /// <summary>
        /// Сколько адресов цели пробуем на одну технику.
        ///
        /// Зачем не один. Замер на Infinix X6831 (Wi-Fi, Android 13): DoH для
        /// www.youtube.com отдаёт 142.251.150.4 первым, и TLS на нём не
        /// поднимается НИЧЕМ, а на 173.194.220.136 (это youtube.com) тот же
        /// путь отдаёт 200 за 0.36 с. То есть первый адрес из ответа — лотерея,
        /// и выбор его одного превращал вердикт в случайность.
        ///
        /// Почему не все. 14 техник × 8 адресов = 112 проб по 3,5 с — это
        /// часы. Четыре — компромисс: перебор идёт в порядке ответа DoH и
        /// выходит на первом успехе, поэтому цена растёт только там, где
        /// адреса действительно разные и живые.
        /// </summary>
        private const int MaxAddressesPerTrial = 4;

        /// <summary>
        /// Сколько адресов проверяем дешёвым TCP перед перебором техник.
        ///
        /// Это один SYN→SYN-ACK на адрес, а не рукопожатие TLS. Четыре, а не
        /// все восемь из ответа DoH: в пробы всё равно идут два адреса имени и
        /// два адреса родителя, а каждый лишний молчащий адрес — это 1,2 с
        /// ожидания до начала перебора.
        /// </summary>
        private const int MaxAddressesProbed = 4;

        /// <summary>
        /// Таймаут TCP-проверки адреса.
        ///
        /// Меньше, чем <see cref="TrialTimeoutMs"/>, потому что здесь нет TLS:
        /// либо SYN-ACK пришёл, либо адрес молчит. На живом замере мёртвый
        /// 142.251.150.4 не ответил вообще, а живой 173.194.220.136 — за 86 мс.
        /// </summary>
        private const int TcpProbeTimeoutMs = 1200;

        /// <summary>
        /// Порядок перебора: от самого мягкого вмешательства к самому шумному.
        ///
        /// ПОЧЕМУ НЕ `fake:8`, А `fake8:8`. `TuneProfile.Parse` ищет пресет по
        /// id через `DesyncPreset.ById`, а у неизвестного id тот возвращает
        /// Split1. Строка `fake:8` давала id `fake`, которого в таблице нет, —
        /// и восемь «фейковых» кандидатов на самом деле были восемью копиями
        /// «Разрез 1» с проигнорированным TTL. То есть fake не проверялся НИ
        /// РАЗУ, а отчёт показывал 14 разных вариантов. Проверено на живом
        /// замере: единственная работающая техника (ciadpi `--fake -1 --ttl 8`,
        /// 200 за 0.36 с) в переборе не участвовала вовсе.
        ///
        /// TTL идёт от проверенного 8 в обе стороны: он равен числу хопов до
        /// DPI, и на другой сети это 5 или 12.
        /// </summary>
        private static readonly string[] Candidates =
        {
            DesyncPreset.Off.Id,
            DesyncPreset.Split1.Id,
            DesyncPreset.Split2.Id,
            DesyncPreset.MultiSplit.Id,
            DesyncPreset.DisorderPreset.Id,
            DesyncPreset.OobPreset.Id,
            Fake("8"),
            Fake("6"),
            Fake("10"),
            Fake("5"),
            Fake("12"),
            Fake("4"),
            Fake("16"),
            Fake("20")
        };

        /// <summary>
        /// Кандидат «фейк с TTL» в формате, который понимает `TuneProfile`.
        /// Отдельным методом, чтобы id пресета не был литералом: `fake8` — это
        /// `DesyncPreset.FakeTtl8.Id`, и переименование не должно оставлять
        /// в переборе несуществующий id (именно так и потерялся fake).
        /// </summary>
        private static string Fake(string ttl)
        {
            return DesyncPreset.FakeTtl8.Id + ":" + ttl;
        }

        // ------------------------------------------------------------ сети

        /// <summary>Ключ текущей сети: wifi / mobile / ethernet / other.</summary>
        public static string CurrentKey(global::Android.Content.Context context)
        {
            try
            {
                global::Android.Net.ConnectivityManager manager =
                    context.GetSystemService(global::Android.Content.Context.ConnectivityService)
                    as global::Android.Net.ConnectivityManager;

                if (manager == null) return "other";

                global::Android.Net.Network network = manager.ActiveNetwork;

                if (network == null) return "none";

                global::Android.Net.NetworkCapabilities caps = manager.GetNetworkCapabilities(network);

                if (caps == null) return "other";

                if (caps.HasTransport(global::Android.Net.TransportType.Wifi)) return "wifi";
                if (caps.HasTransport(global::Android.Net.TransportType.Cellular)) return "mobile";
                if (caps.HasTransport(global::Android.Net.TransportType.Ethernet)) return "ethernet";

                return "other";
            }
            catch
            {
                return "other";
            }
        }

        public static string NameOf(string key)
        {
            if (key == "wifi") return "Wi-Fi";
            if (key == "mobile") return "мобильная сеть";
            if (key == "ethernet") return "Ethernet";
            if (key == "none") return "нет сети";

            return "другая сеть";
        }

        // ------------------------------------------------------- хранилище

        private static global::Android.Content.ISharedPreferences Prefs(global::Android.Content.Context context)
        {
            return context.GetSharedPreferences("autozapret", global::Android.Content.FileCreationMode.Private);
        }

        public static TuneProfile Load(global::Android.Content.Context context, string key)
        {
            string text = Prefs(context).GetString("tune_" + key, "");

            if (string.IsNullOrEmpty(text)) return null;

            return TuneProfile.Parse(text);
        }

        public static string LoadedAt(global::Android.Content.Context context, string key)
        {
            long stamp = Prefs(context).GetLong("tune_" + key + "_at", 0);

            if (stamp <= 0) return "";

            try
            {
                return new DateTime(stamp).ToString("dd.MM HH:mm");
            }
            catch
            {
                return "";
            }
        }

        public static void Save(global::Android.Content.Context context, string key, TuneProfile profile)
        {
            using (global::Android.Content.ISharedPreferencesEditor editor = Prefs(context).Edit())
            {
                editor.PutString("tune_" + key, profile.Format());
                editor.PutLong("tune_" + key + "_at", DateTime.Now.Ticks);
                editor.Apply();
            }
        }

        /// <summary>Профиль для текущей сети, если он есть и авто-применение включено.</summary>
        public static TuneProfile ForCurrent(global::Android.Content.Context context)
        {
            if (!Prefs(context).GetBoolean("auto_profile", true)) return null;

            return Load(context, CurrentKey(context));
        }

        public static bool AutoApplyEnabled(global::Android.Content.Context context)
        {
            return Prefs(context).GetBoolean("auto_profile", true);
        }

        public static void SetAutoApply(global::Android.Content.Context context, bool enabled)
        {
            using (global::Android.Content.ISharedPreferencesEditor editor = Prefs(context).Edit())
            {
                editor.PutBoolean("auto_profile", enabled);
                editor.Apply();
            }
        }

        // ---------------------------------------------------------- подбор

        /// <summary>
        /// Перебрать техники для текущей сети. Блокирует поток — вызывать из
        /// фонового.
        ///
        /// Перегрузка без токена: старые вызовы не должны меняться из-за того,
        /// что появилась отмена.
        /// </summary>
        public static TuneOutcome Tune(global::Android.Content.Context context, Action<string> progress)
        {
            return Tune(context, progress, CancellationToken.None);
        }

        /// <summary>
        /// То же, но с отменой.
        ///
        /// Где проверяется токен и почему этого хватает:
        /// 1) перед каждым кандидатом;
        /// 2) ВНУТРИ пробы — в `Trial`, где ждём соединения и TLS-рукопожатия.
        ///    Это главное: одна проба — до 3,5 с, и проверка «только между
        ///    кандидатами» дала бы реакцию до 3,5 с, а если проба уже висит на
        ///    рукопожатии — все 3,5 с тишины после нажатия «Остановить».
        ///    Здесь по токену закрывается сокет, и ожидание обрывается
        ///    исключением: `SslStream.AuthenticateAsClient` токена не
        ///    принимает и сам из ожидания не выйдет.
        /// </summary>
        public static TuneOutcome Tune(global::Android.Content.Context context, Action<string> progress,
                                       CancellationToken token)
        {
            TuneOutcome outcome = new TuneOutcome();

            outcome.NetworkKey = CurrentKey(context);
            outcome.NetworkName = NameOf(outcome.NetworkKey);

            if (outcome.NetworkKey == "none")
            {
                outcome.Detail = "нет активной сети";
                return outcome;
            }

            // Имя разбираем один раз: если DoH не работает, дальше проверять
            // нечего — любая техника «провалится» по чужой причине.
            List<IPAddress> addresses;

            if (!ResolveCancellable(TargetHost, token, out addresses))
            {
                outcome.Cancelled = true;
                outcome.Detail = CancelledDetail(0, null);

                return outcome;
            }

            if (addresses.Count == 0)
            {
                // Третий случай из трёх, который нельзя путать с блокировкой:
                // имя не разрешилось вовсе — виноват DNS/сеть, а не DPI.
                outcome.Detail = "не удалось разрешить " + TargetHost + " ни одним DoH-сервером — " +
                                 "это DNS или сеть, а не блокировка. Проверьте связь";
                return outcome;
            }

            Report(progress, "сеть: " + outcome.NetworkName + ", цель " + TargetHost + " -> " +
                             AddressList(addresses));

            // ДЕШЁВАЯ ПРОВЕРКА ДО ПЕРЕБОРА: пускает ли адрес TCP вообще.
            //
            // Зачем. Замер 04.12.2026 (Infinix X6831, Wi-Fi): www.youtube.com
            // отдаёт три адреса, и на 142.251.150.4 (он первый в ответе DoH)
            // не поднимается ни TLS, ни одна из 14 техник, а на 173.194.220.136
            // (youtube.com) тот же путь отдаёт 200 за 0.36 с. Раньше по
            // первому адресу выносился вердикт «блокировка не по SNI» — то есть
            // про сеть говорилось то, что было свойством одного мёртвого адреса.
            List<IPAddress> reachable = ProbeTcp(addresses, token);

            if (token.IsCancellationRequested)
            {
                outcome.Cancelled = true;
                outcome.Detail = CancelledDetail(0, null);

                return outcome;
            }

            Report(progress, "TCP отвечают: " +
                             (reachable.Count == 0 ? "ни один адрес" : AddressList(reachable)));

            // Сколько адресов реально проверяли — иначе «часть не отвечает»
            // сравнивало бы живое с непроверенным.
            int probed = Math.Min(addresses.Count, MaxAddressesProbed);

            // РОДИТЕЛЬСКОЕ имя проверяем ВСЕГДА, а не только когда адреса цели
            // не открылись по TCP.
            //
            // Почему это обязательно. Замер 04.12.2026: TCP до 142.251.150.4
            // открывается, а TLS на нём не поднимается НИЧЕМ — та же картина у
            // .152.4 и .155.4. При этом `curl --socks5-hostname
            // https://www.youtube.com/` даёт 200 за 0.36 с, потому что прокси в
            // работе умеет уходить на youtube.com (173.194.220.136), сохраняя
            // SNI www.youtube.com (`ConnectBySni`, шаг 4; сертификат общий).
            //
            // Проверка «по TCP» этого не видит: TCP-то открыт. Если пробовать
            // только адреса цели, тюнер объявит «блок по SNI» там, где
            // приложение сайт открывает. Поэтому в пробах — до двух адресов
            // имени и до двух адресов родителя.
            string parent = ParentOf(TargetHost);
            List<IPAddress> parentReachable = new List<IPAddress>();

            if (parent.Length > 0)
            {
                List<IPAddress> parentAddresses = new List<IPAddress>();

                if (ResolveCancellable(parent, token, out parentAddresses))
                    parentReachable = ProbeTcp(parentAddresses, token);

                if (token.IsCancellationRequested)
                {
                    outcome.Cancelled = true;
                    outcome.Detail = CancelledDetail(0, null);

                    return outcome;
                }

                if (parentReachable.Count > 0)
                    Report(progress, parent + " отвечает: " + AddressList(parentReachable));
            }

            if (reachable.Count == 0 && parentReachable.Count == 0)
            {
                // Ни имя, ни его родитель не пустили даже TCP. Desync
                // вмешивается в TLS-рукопожатие, до которого дело не дошло,
                // — перебирать 14 техник бессмысленно.
                outcome.Detail = "ни один из " + probed + " адресов " + TargetHost +
                                 (parent.Length > 0 ? " и " + parent : "") +
                                 " не открывается по TCP — это блок по IP. Техники desync не " +
                                 "помогут: нужен другой выход (релей или VPN)";
                return outcome;
            }

            if (reachable.Count == 0)
            {
                Report(progress, "адреса " + TargetHost + " не отвечают по TCP — иду по " + parent +
                                 ", как это делает прокси в работе");
            }
            else if (reachable.Count < probed)
            {
                Report(progress, "часть адресов не отвечает по TCP — это блок по IP, а не по имени; " +
                                 "перебираю на живых");
            }

            // Порядок проб: адреса имени первыми (SNI совпадает с адресом),
            // родитель вторым — как резерв, который в работе берёт прокси.
            // По два с каждой стороны: больше четырёх адресов на технику — это
            // уже часы перебора.
            List<IPAddress> trial = new List<IPAddress>();

            AddUpTo(reachable, 2, trial);
            AddUpTo(parentReachable, 2, trial);

            // Путь замера называем один раз и честно: проба поднимает СВОЙ
            // SOCKS5 на свободном порту и в tun не заходит. В VPN-режиме трафик
            // человека идёт `tun → hev → SOCKS5`, и это не тот же путь —
            // молчать об этом значит выдавать догадку за замер туннеля.
            outcome.MeasuredVia = "замер через свой SOCKS5 на свободном порту (не tun), движок как в работе";

            List<TuneProfile> tried = new List<TuneProfile>();
            List<bool> passed = new List<bool>();

            // Движок, которым приложение выполняет технику, не поднялся. Это
            // НЕ провал сети, и в вердикте его надо назвать отдельно.
            bool engineFailed = false;

            // Текст причины отказа движка. Нужен в итоговом вердикте: без него
            // «техника не подошла» неотличимо от «движок не запустился».
            string lastEngineReason = null;

            foreach (string candidate in Candidates)
            {
                // Перед каждым кандидатом: если человек нажал «Остановить»
                // между ними, следующую пробу уже не начинаем.
                if (token.IsCancellationRequested) break;

                TuneProfile profile = TuneProfile.Parse(candidate);

                // Страховка от «технику молча подменили». `ById` у неизвестного
                // id возвращает Split1 — так восемь fake-кандидатов и стали
                // копиями разреза, а отчёт показывал 14 разных строк.
                int colon = candidate.IndexOf(':');
                string wanted = colon > 0 ? candidate.Substring(0, colon) : candidate;

                if (profile.PresetId != wanted)
                {
                    Report(progress, "кандидат " + candidate + " неизвестен движку — пропускаю");
                    continue;
                }

                IPAddress via;
                string engineReason;

                VerifyResult result = Verify(context, profile, TargetHost, trial, token,
                                             out via, out engineReason);

                bool ok = result == VerifyResult.Passed;

                if (result == VerifyResult.EngineFailed)
                {
                    engineFailed = true;

                    // Причину сохраняем: без неё «техника не подошла» скрывает
                    // «движок не запустился», и человек меняет техники, хотя
                    // чинить надо запуск.
                    if (engineReason != null) lastEngineReason = engineReason;

                    Report(progress, "движок: " + engineReason);
                }

                // Отмена во время пробы: её результат недостоверен (соединение
                // закрыли мы, а не сеть), и записывать его в «проверено» значит
                // врать в отчёте.
                if (token.IsCancellationRequested && !ok)
                {
                    Report(progress, "остановлено на " + Describe(profile));
                    break;
                }

                tried.Add(profile);
                passed.Add(ok);

                outcome.Tested++;

                outcome.Rows.Add((ok ? "+ " : "  ") + Describe(profile) +
                                 (ok ? "  прошло, адрес " + via
                                     : (result == VerifyResult.EngineFailed && engineReason != null
                                            ? "  движок: " + engineReason
                                            : "  нет")));

                Report(progress, (ok ? "[ok] " : "[--] ") + Describe(profile) +
                                 (ok ? " — " + via : ""));
            }

            // Победитель — первый прошедший в порядке мягкости. Перебор уже
            // идёт от «ничего не делать» к «фейк с большим TTL», поэтому
            // достаточно взять первый успех.
            for (int i = 0; i < tried.Count; i++)
            {
                if (!passed[i]) continue;

                outcome.Winner = tried[i];
                break;
            }

            for (int i = 0; i < passed.Count; i++)
            {
                if (passed[i]) outcome.Found++;
            }

            // ОСТАНОВЛЕНО. Найденное оставляем в исходе (интерфейс его
            // покажет), но в настройки НЕ пишем: непроверенный на втором хосте
            // профиль — это одна случайная удача, и сохранять её значит
            // получить «подобрал, а не работает». Разница с «не удалось»
            // принципиальная: там искать нечего, здесь — уже есть что показать.
            if (token.IsCancellationRequested)
            {
                outcome.Cancelled = true;
                outcome.Detail = CancelledDetail(outcome.Found, outcome.Winner);

                return outcome;
            }

            if (outcome.Winner == null)
            {
                outcome.Detail = FailureDetail(TargetHost, trial, engineFailed, lastEngineReason) +
                                 " · " + outcome.MeasuredVia;
                return outcome;
            }

            // Победителя перепроверяем на втором хосте: одна удача могла быть
            // случайной, и сохранять её в настройки нельзя.
            if (outcome.Winner.PresetId != DesyncPreset.Off.Id)
            {
                List<IPAddress> backup;

                if (!ResolveCancellable(BackupHost, token, out backup))
                {
                    // Остановили уже на перепроверке: найденное показываем, но
                    // не сохраняем — второго подтверждения не было.
                    outcome.Cancelled = true;
                    outcome.Detail = CancelledDetail(outcome.Found, outcome.Winner);

                    return outcome;
                }

                // На втором хосте тоже берём не первый адрес: у twitch.tv та же
                // лотерея (Fastly отдаёт разные PoP, и часть может быть мертва).
                List<IPAddress> backupReachable = backup.Count > 0 ? ProbeTcp(backup, token)
                                                                  : new List<IPAddress>();

                if (token.IsCancellationRequested)
                {
                    outcome.Cancelled = true;
                    outcome.Detail = CancelledDetail(outcome.Found, outcome.Winner);

                    return outcome;
                }

                if (backupReachable.Count == 0)
                {
                    // Второй хост сам не пускает по TCP — это про него, а не про
                    // профиль. Молча пропускаем, но говорим вслух: иначе
                    // «сохранено» выглядит как проверка на двух хостах.
                    Report(progress, BackupHost + " не отвечает по TCP — перепроверку пропускаю");
                }
                else
                {
                    IPAddress via;
                    string checkReason;

                    VerifyResult check = Verify(context, outcome.Winner, BackupHost, backupReachable,
                                                token, out via, out checkReason);

                    if (token.IsCancellationRequested)
                    {
                        outcome.Cancelled = true;
                        outcome.Detail = CancelledDetail(outcome.Found, outcome.Winner);

                        return outcome;
                    }

                    if (check != VerifyResult.Passed)
                    {
                        outcome.Detail = "прошло на " + TargetHost + ", но не на " + BackupHost +
                                         " — профиль не сохранён" +
                                         (check == VerifyResult.EngineFailed && checkReason != null
                                             ? " (движок: " + checkReason + ")"
                                             : "");
                        outcome.Winner = null;
                        return outcome;
                    }
                }
            }

            Save(context, outcome.NetworkKey, outcome.Winner);

            outcome.Ok = true;
            outcome.Detail = "сохранено для «" + outcome.NetworkName + "»: " + outcome.Winner.Describe() +
                             " · " + EngineName(context, outcome.Winner) + " · " + outcome.MeasuredVia;

            return outcome;
        }

        /// <summary>
        /// Почему не нашлось ничего — ТРЕМЯ разными ответами, а не одним.
        ///
        /// Раньше здесь стояло «похоже, блокировка не по SNI (нужен внешний
        /// релей)» на любой провал. На замере 04.12.2026 это было прямо
        /// неверно: TCP до адреса открывался, а не проходил TLS — то есть блок
        /// как раз по имени, и совет «релей» подменял собой причину.
        ///
        /// Сюда мы попадаем только когда TCP до хотя бы одного адреса есть
        /// (иначе вышли раньше, на «блок по IP»).
        /// </summary>
        private static string FailureDetail(string host, List<IPAddress> reachable, bool engineFailed,
                                            string engineReason)
        {
            if (engineFailed)
            {
                // Нельзя объявлять сеть виноватой, если половину вариантов
                // нечем было проверить: fake у нас выполняет только byedpi.
                //
                // Причину называем ТЕКСТОМ: «движок не запустился» без неё
                // заставляет искать проблему в технике, хотя она в запуске.
                return "TCP открывается (" + AddressList(reachable) + "), " +
                       "но движок byedpi не запустился" +
                       (engineReason != null ? " (" + engineReason + ")" : "") +
                       " — fake-варианты остались непроверенными. " +
                       "Это не вывод о сети: сначала проверьте движок";
            }

            return "TCP открывается (" + AddressList(reachable) + "), а TLS с именем " + host +
                   " не поднялся ни одной техникой — блок по SNI. " +
                   "Техники desync на этой сети не помогают: нужен другой выход (релей или VPN)";
        }

        /// <summary>
        /// Каким движком приложение выполнит эту технику — для отчёта.
        ///
        /// Раньше тюнер всегда мерил свой разрез, а приложение для `fake`
        /// запускает byedpi (`ShouldUseEngine`). То есть замер шёл не тем
        /// движком, которым человек пользуется, и «все 14 вариантов провалились»
        /// означало «провалился не тот движок». На живом замере ciadpi с
        /// `--fake -1 --ttl 8` отдавал 200 за 0.36 с там, где свой разрез не
        /// проходил вовсе.
        /// </summary>
        private static string EngineName(global::Android.Content.Context context, TuneProfile profile)
        {
            try
            {
                DesyncConfig config = new DesyncConfig();

                profile.ApplyTo(config);

                if (!config.Enabled) return "без обхода";

                return ZapretVpnService.ShouldUseEngine(Prefs(context), config) ? "через byedpi" : "свой разрез";
            }
            catch
            {
                return "движок не определён";
            }
        }

        /// <summary>Список адресов одной строкой — для журнала и вердикта.</summary>
        private static string AddressList(List<IPAddress> addresses)
        {
            if (addresses == null || addresses.Count == 0) return "нет";

            string text = "";

            for (int i = 0; i < addresses.Count; i++)
            {
                if (i > 0) text += ", ";
                text += addresses[i];
            }

            return text;
        }

        /// <summary>
        /// Родительское имя: «www.youtube.com» → «youtube.com».
        ///
        /// Зачем. Замер 04.12.2026: www.youtube.com отдаёт 142.251.150.x, где не
        /// открывается ничего, а youtube.com — 173.194.220.x, где открывается
        /// всё. Сертификат у них общий, поэтому клиент разницы не видит. Ровно
        /// этот шаг делает прокси в работе (`ConnectBySni`, шаг 4), и тюнер
        /// обязан его повторить: иначе он объявит «блок по IP» там, где
        /// `curl --socks5-hostname` отвечает 200.
        ///
        /// Только для «www.»: у `rr1---sn-...googlevideo.com` родитель — совсем
        /// другое имя, и угадывать его нельзя.
        /// </summary>
        private static string ParentOf(string host)
        {
            if (string.IsNullOrEmpty(host)) return "";

            if (!host.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) return "";

            int dot = host.IndexOf('.');

            return dot > 0 ? host.Substring(dot + 1) : "";
        }

        /// <summary>
        /// Добавить не больше `max` адресов, пропуская уже добавленные.
        ///
        /// Нужно, чтобы список проб не разросся: DoH у Google отдаёт 8 адресов,
        /// а 8 × 14 техник × 3,5 с — это часы перебора на телефоне.
        /// </summary>
        private static void AddUpTo(List<IPAddress> from, int max, List<IPAddress> to)
        {
            if (from == null || to == null) return;

            int added = 0;

            foreach (IPAddress address in from)
            {
                if (added >= max) return;

                if (address == null) continue;
                if (to.Contains(address)) continue;

                to.Add(address);
                added++;
            }
        }

        /// <summary>
        /// Дешёвая проверка: открывается ли TCP до адреса (без TLS).
        ///
        /// Именно она отличает «блок по IP» от «блок по SNI», и это не
        /// украшение отчёта, а условие правильного совета. Мёртвый по адресу
        /// узел не лечится ни разрезом, ни фейком: пакет не доходит до точки,
        /// где DPI принимает решение по имени.
        ///
        /// Результат — только те адреса, что ответили, IPv4 вперёд (у byedpi
        /// путь через движок умеет только IPv4, и мерить технику на IPv6-адресе
        /// значило бы мерить не тот путь). Внутри семейства порядок — как в
        /// ответе DoH.
        /// </summary>
        private static List<IPAddress> ProbeTcp(List<IPAddress> addresses, CancellationToken token)
        {
            List<IPAddress> reachable = new List<IPAddress>();

            if (addresses == null || addresses.Count == 0) return reachable;

            // Ограничение на ЧИСЛО ПОПЫТОК, а не на индекс: иначе смешанный
            // ответ (A + AAAA) дал бы вдвое больше коннектов, чем задумано, и
            // проба перед перебором стоила бы лишних 7 секунд.
            int attempts = 0;

            // Два прохода вместо сортировки: порядок внутри семейства должен
            // остаться исходным (DoH отдаёт близкие адреса первыми).
            for (int pass = 0; pass < 2; pass++)
            {
                bool wantV4 = pass == 0;

                for (int i = 0; i < addresses.Count; i++)
                {
                    if (token.IsCancellationRequested) return reachable;
                    if (attempts >= MaxAddressesProbed) return reachable;

                    bool isV4 = addresses[i].AddressFamily == AddressFamily.InterNetwork;

                    if (isV4 != wantV4) continue;

                    attempts++;

                    if (TcpReachable(addresses[i], 443, token)) reachable.Add(addresses[i]);
                }
            }

            return reachable;
        }

        /// <summary>
        /// Один TCP-коннект до адреса: 443.
        ///
        /// Сокет выводим из-под VPN (`ProtectSocket`): в VPN-режиме у нашего
        /// процесса нет default-маршрута в таблице `main`, и connect() к
        /// внешнему адресу падает за 6 мс с SocketException, ни одного пакета
        /// не отправив. Без этого проверка объявила бы «блок по IP» на любой
        /// сети, где включён туннель.
        /// </summary>
        private static bool TcpReachable(IPAddress address, int port, CancellationToken token)
        {
            TcpClient client = null;

            using (token.Register(delegate { CloseQuietly(client); }))
            {
                try
                {
                    client = new TcpClient(address.AddressFamily);
                    client.NoDelay = true;

                    Socks5Proxy.ProtectSocket(client);

                    IAsyncResult ar = client.BeginConnect(address, port, null, null);

                    int signalled = WaitHandle.WaitAny(
                        new WaitHandle[] { ar.AsyncWaitHandle, token.WaitHandle }, TcpProbeTimeoutMs);

                    if (signalled != 0) return false;

                    client.EndConnect(ar);

                    return true;
                }
                catch
                {
                    return false;
                }
                finally
                {
                    CloseQuietly(client);
                }
            }
        }

        /// <summary>
        /// Строка «остановлено, найдено N вариантов». Именно «остановлено», а не
        /// «не удалось»: это разные исходы, и человек, нажавший кнопку, ждёт
        /// первый.
        /// </summary>
        private static string CancelledDetail(int found, TuneProfile best)
        {
            string text = "остановлено, найдено " + found + " " + Plural(found);

            if (best != null) text += ": лучший — " + best.Describe() + ", в настройки не сохранён";

            return text;
        }

        /// <summary>«1 вариант / 2 варианта / 5 вариантов» — иначе строка читается как машинный вывод.</summary>
        private static string Plural(int count)
        {
            int mod100 = count % 100;

            if (mod100 >= 11 && mod100 <= 14) return "вариантов";

            int mod10 = count % 10;

            if (mod10 == 1) return "вариант";
            if (mod10 >= 2 && mod10 <= 4) return "варианта";

            return "вариантов";
        }

        /// <summary>
        /// `Doh.Resolve` с возможностью не ждать. Сам метод общий с десктопом и
        /// токена не принимает, а внутри у него до четырёх HTTPS-запросов по
        /// 4 с — то есть на мёртвой сети «Остановить» ждало бы до 16 секунд.
        /// Поэтому разрешение идёт в отдельном потоке, а ждём его мы сами.
        /// Возвращает false, если отменили.
        /// </summary>
        private static bool ResolveCancellable(string host, CancellationToken token, out List<IPAddress> addresses)
        {
            addresses = new List<IPAddress>();

            if (token.IsCancellationRequested) return false;

            List<IPAddress> result = null;

            // Не `using`: поток разрешения может ещё работать, когда мы уже
            // ушли, и освобождённый объект дал бы в нём исключение. Он доживёт
            // до сборки мусора, и это дешевле гонки.
            ManualResetEventSlim done = new ManualResetEventSlim(false);

            ThreadPool.QueueUserWorkItem(delegate
            {
                try { result = Doh.Resolve(host); }
                catch { result = null; }
                finally { try { done.Set(); } catch { } }
            });

            while (!done.Wait(50))
            {
                // Поток дочитает и положит адреса в кэш — это безвредно, зато
                // мы не ждём.
                if (token.IsCancellationRequested) return false;
            }

            addresses = result ?? new List<IPAddress>();

            return true;
        }

        private static string Describe(TuneProfile profile)
        {
            DesyncPreset preset = DesyncPreset.ById(profile.PresetId);

            if (preset.Id == DesyncPreset.Off.Id) return "без обхода";

            // У фейка TTL уже в имени пресета («Фейк + TTL 8»), и дописывать
            // «TTL 8» второй раз значит показывать «Фейк + TTL 8 TTL 8».
            if (preset.Fake) return "фейк TTL " + (profile.Ttl > 0 ? profile.Ttl : preset.FakeTtl);

            return preset.Name;
        }

        /// <summary>
        /// Проверить профиль настоящим соединением.
        ///
        /// Поднимаем временный SOCKS5 на свободном порту с этим профилем,
        /// проходим SOCKS5-рукопожатие, затем TLS до целевого хоста. Успешное
        /// рукопожатие = обход сработал: сертификат получен, значит поток дошёл
        /// до настоящего сервера и не был разорван по пути.
        ///
        /// ЧТО ИМЕННО ПРОВЕРЯЕТСЯ — ТО ЖЕ, ЧТО РАБОТАЕТ У ЧЕЛОВЕКА.
        /// Раньше здесь всегда оставался наш собственный разрез, а приложение
        /// для `fake` поднимает byedpi (`ShouldUseEngine` → `ForwardPort`).
        /// Проверено на телефоне 04.12.2026: свой разрез не проходил ни одной
        /// техникой, а ciadpi с `--fake -1 --ttl 8` отдавал www.youtube.com
        /// за 0.36 с, discord.com — 200, cdn.discordapp.com — 403. То есть
        /// тюнер мерил движок, которого в работе не будет, и по его провалу
        /// объявлял сеть виноватой.
        ///
        /// Теперь движок выбирается ТЕМ ЖЕ правилом, что в работе, поэтому
        /// `fake` проверяется через byedpi, а разрез — своим кодом.
        ///
        /// Адресов несколько: блокировка по IP выбивает часть из них, и выбор
        /// одного превращал результат в лотерею. Прошли хотя бы на одном —
        /// техника считается прошедшей, и в `winner` уходит этот адрес.
        ///
        /// `winner` — адрес, который мы ЗАПРОСИЛИ, а не обязательно тот, куда
        /// в итоге ушло соединение: прокси умеет переразбор по SNI
        /// (`ConnectBySni` → `TryReroute`), и это правильное поведение — оно же
        /// работает у человека. Поэтому в отчёте пишем «адрес», а не
        /// «подключились к».
        /// </summary>
        private static VerifyResult Verify(global::Android.Content.Context context, TuneProfile profile,
                                           string host, List<IPAddress> addresses, CancellationToken token,
                                           out IPAddress winner, out string engineReason)
        {
            winner = null;
            engineReason = null;

            if (token.IsCancellationRequested) return VerifyResult.Failed;
            if (addresses == null || addresses.Count == 0) return VerifyResult.Failed;

            Socks5Proxy proxy = new Socks5Proxy();
            CiadpiEngine engine = null;

            try
            {
                proxy.Config.Port = 0;          // свободный порт
                proxy.Config.BlockQuic = false; // UDP тут не участвует
                proxy.Log = null;               // не засоряем журнал приложения

                profile.ApplyTo(proxy.Config);

                // Движок — по тем же правилам, что в работе. Пустые флаги
                // значит «этой технике движок не нужен»: ciadpi без флагов
                // просто пересылает трафик, то есть мерил бы сеть, а не обход.
                string engineArgs = ZapretVpnService.EngineArgsFor(proxy.Config);

                if (engineArgs.Length > 0 && ZapretVpnService.ShouldUseEngine(Prefs(context), proxy.Config))
                {
                    int enginePort = FreePort();

                    if (enginePort <= 0)
                    {
                        engineReason = "не нашлось свободного порта для движка";
                        return VerifyResult.EngineFailed;
                    }

                    engine = new CiadpiEngine(false);

                    // Журнал движка глушим, но НЕ передаём null: при null
                    // `StartReader` не запускается вовсе, и stdout процесса
                    // никто не читает. Заполненный буфер останавливает ciadpi —
                    // снаружи это «движок запущен и молчит».
                    string engineError = engine.Start(context, enginePort,
                                                      (engineArgs + " -I 0.0.0.0").Trim(),
                                                      delegate { });

                    // Причина ОТДЕЛЬНО от «техника не подошла».
                    //
                    // Раньше оба случая схлопывались в одно `EngineFailed`, и
                    // в отчёте было «техника не подошла», хотя движок вообще
                    // не встал. Человек менял техники, а виноват был запуск.
                    if (engineError != null)
                    {
                        engineReason = "движок не запустился: " + engineError;
                        return VerifyResult.EngineFailed;
                    }

                    if (!WaitListening(enginePort, token))
                    {
                        engineReason = "движок не начал слушать порт " + enginePort +
                                       " за отведённое время";
                        return VerifyResult.EngineFailed;
                    }

                    proxy.Config.ForwardPort = enginePort;
                }

                string error = proxy.Start();

                if (error != null) return VerifyResult.Failed;

                int limit = Math.Min(addresses.Count, MaxAddressesPerTrial);

                // Бюджет на ОДНУ технику, а не на адрес.
                //
                // Без него мёртвая по TLS сеть стоила бы 4 адреса × 3,5 с = 14 с
                // на кандидата, то есть 14 × 14 = 3,3 минуты перебора. Две
                // попытки — это уже разные адреса (смысл проверки сохранён), но
                // потолок остаётся ~7 с на технику: у DPI-тишины таймаут полный,
                // а отказ (RST, alert) возвращается за десятки миллисекунд.
                DateTime deadline = DateTime.UtcNow.AddMilliseconds(TrialTimeoutMs * 2);

                for (int i = 0; i < limit; i++)
                {
                    if (token.IsCancellationRequested) return VerifyResult.Failed;

                    // Первый адрес пробуем всегда: без него бюджет — просто
                    // «ничего не проверили».
                    if (i > 0 && DateTime.UtcNow >= deadline) break;

                    // Через движок идёт только IPv4: `ConnectViaEngine`
                    // пропускает остальные семейства молча, и такая попытка —
                    // гарантированный отказ по причине, к технике не относящейся.
                    if (proxy.Config.ForwardPort > 0 &&
                        addresses[i].AddressFamily != AddressFamily.InterNetwork) continue;

                    if (!Trial(proxy.ActualPort, host, addresses[i], token)) continue;

                    winner = addresses[i];

                    return VerifyResult.Passed;
                }

                return VerifyResult.Failed;
            }
            catch
            {
                return VerifyResult.Failed;
            }
            finally
            {
                try { proxy.Stop(); } catch { }
                try { if (engine != null) engine.Stop(); } catch { }
            }
        }

        /// <summary>
        /// Свободный порт для движка на время одной пробы.
        ///
        /// У `Socks5Proxy` это делает `Port = 0`, но ciadpi порт номером
        /// принимает, поэтому узнаём свободный у ядра и сразу отпускаем. Гонка
        /// возможна, но окно — микросекунды, а цена ошибки одна: эта проба
        /// вернёт «нет», и её повторит следующая техника.
        /// </summary>
        private static int FreePort()
        {
            TcpListener listener = null;

            try
            {
                listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();

                return ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            catch
            {
                return 0;
            }
            finally
            {
                try { if (listener != null) listener.Stop(); } catch { }
            }
        }

        /// <summary>
        /// Дождаться, что движок начал слушать порт.
        ///
        /// `CiadpiEngine.Start` возвращается сразу после `ProcessBuilder.Start`,
        /// то есть до того, как ciadpi открыл сокет. Без ожидания первая же
        /// проба получила бы «connection refused» и объявила технику мёртвой —
        /// это ровно класс ошибки «мерили не тогда».
        /// </summary>
        private static bool WaitListening(int port, CancellationToken token)
        {
            for (int i = 0; i < 40; i++)
            {
                if (token.IsCancellationRequested) return false;

                TcpClient probe = null;

                try
                {
                    probe = new TcpClient();

                    IAsyncResult ar = probe.BeginConnect(IPAddress.Loopback, port, null, null);

                    if (ar.AsyncWaitHandle.WaitOne(100))
                    {
                        probe.EndConnect(ar);

                        return true;
                    }
                }
                catch
                {
                    // ещё не слушает
                }
                finally
                {
                    CloseQuietly(probe);
                }

                Thread.Sleep(50);
            }

            return false;
        }

        /// <summary>Один проход: SOCKS5 CONNECT + TLS.</summary>
        private static bool Trial(int port, string host, IPAddress address, CancellationToken token)
        {
            TcpClient client = null;

            // Отмена обязана оборвать ожидание СРАЗУ. `AuthenticateAsClient`
            // токена не принимает и висит до таймаута чтения, поэтому по
            // сигналу закрываем сокет: TLS-рукопожатие вываливается
            // исключением, `catch` ниже возвращает false, а вызывающий уже
            // знает по токену, что это была отмена, а не провал сети.
            using (token.Register(delegate { CloseQuietly(client); }))
            {
                try
                {
                    client = new TcpClient();
                    client.NoDelay = true;

                    IAsyncResult ar = client.BeginConnect(IPAddress.Loopback, port, null, null);

                    // Не только WaitOne: ждём либо соединения, либо сигнала
                    // отмены. Иначе между нажатием «Остановить» и ответом
                    // проходит весь таймаут.
                    int signalled = WaitHandle.WaitAny(
                        new WaitHandle[] { ar.AsyncWaitHandle, token.WaitHandle }, TrialTimeoutMs);

                    if (signalled != 0) return false;

                    client.EndConnect(ar);

                    client.ReceiveTimeout = TrialTimeoutMs;
                    client.SendTimeout = TrialTimeoutMs;

                    NetworkStream stream = client.GetStream();

                    // приветствие SOCKS5 без аутентификации
                    stream.Write(new byte[] { 5, 1, 0 }, 0, 3);

                    byte[] hello = ReadExact(stream, 2);

                    if (hello == null || hello[0] != 5 || hello[1] != 0) return false;

                    if (token.IsCancellationRequested) return false;

                    // CONNECT на АДРЕС, а не на имя.
                    //
                    // Зачем именно адрес. Проверка «имя проходит» ничего не
                    // говорит о конкретном адресе: 142.251.150.4 из ответа DoH
                    // молчит, а 173.194.220.136 отдаёт 200. Отдав имя, мы
                    // позволили бы прокси самому выбрать адрес (а он берёт
                    // первый живой по TCP), и замер перестал бы различать
                    // «техника не работает» и «адрес мёртв».
                    //
                    // TLS при этом идёт с настоящим SNI: имя нужно серверу и
                    // нужно DPI, иначе проверялся бы не тот сценарий.
                    byte[] ip = address.GetAddressBytes();

                    bool v6 = address.AddressFamily == AddressFamily.InterNetworkV6;

                    byte[] request = new byte[4 + ip.Length + 2];

                    request[0] = 5;
                    request[1] = 1;
                    request[2] = 0;
                    request[3] = (byte)(v6 ? 4 : 1);

                    Buffer.BlockCopy(ip, 0, request, 4, ip.Length);

                    request[4 + ip.Length] = 0x01;   // порт 443
                    request[5 + ip.Length] = 0xBB;

                    stream.Write(request, 0, request.Length);

                    if (!ReadConnectReply(stream)) return false;

                    if (token.IsCancellationRequested) return false;

                    // TLS: сертификат не проверяем — нам важен сам факт рукопожатия,
                    // а не доверие к нему (в тесте может быть и подменённый серт).
                    using (SslStream ssl = new SslStream(stream, false, delegate { return true; }))
                    {
                        ssl.AuthenticateAsClient(host);

                        if (!ssl.IsAuthenticated) return false;

                        if (token.IsCancellationRequested) return false;

                        // Рукопожатия МАЛО: требуем, чтобы сервер заговорил.
                        //
                        // Зачем. Есть сети, где TLS поднимается, а данные после
                        // него молча выбрасываются (записано в AGENTS.md:
                        // `us.aws.cdn.hf.co`, TCP за 86 мс, TLS висит 20 с,
                        // plain GET не возвращает ни байта). Проба «по
                        // рукопожатию» на такой сети проходит, и техника
                        // объявляется рабочей, хотя сайт не открывается.
                        //
                        // Код ответа не важен: 403 у cdn.discordapp.com и 404 у
                        // i.ytimg.com — нормальные ответы, данные доходят.
                        // Важна САМА строка статуса.
                        return ServerAnswered(ssl, host, token);
                    }
                }
                catch
                {
                    return false;
                }
                finally
                {
                    CloseQuietly(client);
                }
            }
        }

        /// <summary>
        /// Спросить у сервера строку статуса HTTP.
        ///
        /// Возвращает true, если сервер ответил `HTTP/1.x ...` — код при этом
        /// любой. Это проверка «данные доходят», а не «сайт разрешён»:
        /// 403 и 404 — законные ответы.
        ///
        /// Почему `Connection: close` и `GET /`: нужен минимальный запрос,
        /// который любой HTTPS-сервер обязан разобрать. Тело не читаем —
        /// довольно строки статуса.
        /// </summary>
        private static bool ServerAnswered(SslStream ssl, string host, CancellationToken token)
        {
            try
            {
                string request =
                    "GET / HTTP/1.1\r\n" +
                    "Host: " + host + "\r\n" +
                    "User-Agent: AutoZapret\r\n" +
                    "Accept: */*\r\n" +
                    "Connection: close\r\n\r\n";

                byte[] bytes = System.Text.Encoding.ASCII.GetBytes(request);

                ssl.Write(bytes, 0, bytes.Length);
                ssl.Flush();

                byte[] buffer = new byte[64];
                long deadline = Environment.TickCount64 + HttpProbeTimeoutMs;

                int total = 0;

                // Читаем до 64 байт: строки статуса хватает с запасом.
                // Читать по байту нельзя — сокет отдаёт пакетами.
                while (total < buffer.Length)
                {
                    if (token.IsCancellationRequested) return false;

                    long left = deadline - Environment.TickCount64;

                    if (left <= 0) break;

                    ssl.ReadTimeout = (int)Math.Min(left, HttpProbeTimeoutMs);

                    int n = ssl.Read(buffer, total, buffer.Length - total);

                    if (n <= 0) break;

                    total += n;

                    // Строка статуса заканчивается переводом строки — раньше
                    // читать незачем.
                    if (total >= 5) break;
                }

                if (total < 5) return false;

                // «HTTP/» — ровно то, что обязан прислать любой HTTP-сервер.
                return buffer[0] == (byte)'H' && buffer[1] == (byte)'T' &&
                       buffer[2] == (byte)'T' && buffer[3] == (byte)'P' &&
                       buffer[4] == (byte)'/';
            }
            catch
            {
                return false;
            }
        }

        private static void CloseQuietly(TcpClient client)
        {
            try { if (client != null) client.Close(); } catch { }
        }        /// <summary>
        /// Прочитать ответ SOCKS5 на CONNECT.
        ///
        /// Длина ответа зависит от ATYP: 10 байт для IPv4, 22 для IPv6,
        /// переменная для имени. Прочитать всегда 10 — оставить хвост в потоке,
        /// и он придёт в TLS как мусор: рукопожатие развалится на ровном месте,
        /// а причина будет невидимой. Ровно та же грабля уже записана в
        /// `Socks5Proxy.ConnectViaEngine`.
        /// </summary>
        private static bool ReadConnectReply(NetworkStream stream)
        {
            byte[] head = ReadExact(stream, 4);

            if (head == null || head[0] != 5 || head[1] != 0) return false;

            int rest;

            if (head[3] == 1) rest = 4 + 2;
            else if (head[3] == 4) rest = 16 + 2;
            else if (head[3] == 3)
            {
                byte[] length = ReadExact(stream, 1);

                if (length == null) return false;

                rest = length[0] + 2;
            }
            else
            {
                return false;
            }

            return ReadExact(stream, rest) != null;
        }

        private static byte[] ReadExact(NetworkStream stream, int count)
        {
            byte[] buffer = new byte[count];
            int read = 0;

            try
            {
                while (read < count)
                {
                    int n = stream.Read(buffer, read, count - read);
                    if (n <= 0) return null;

                    read += n;
                }

                return buffer;
            }
            catch
            {
                return null;
            }
        }

        private static void Report(Action<string> progress, string line)
        {
            if (progress == null) return;

            try { progress(line); } catch { }
        }
    }
}
