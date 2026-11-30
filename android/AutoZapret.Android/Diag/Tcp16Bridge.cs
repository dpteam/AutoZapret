using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using AutoZapret.Core;
using AutoZapret.Diag;
using Org.Json;

namespace AutoZapret.Android.Diag
{
    /// <summary>
    /// Обрыв по объёму (порог 12 КиБ) — обработчик `diag.tcp16`.
    ///
    /// Почему именно эта проверка нужна на телефоне. Операторский DPI в РФ чаще
    /// всего не рвёт соединение сразу: TCP устанавливается, TLS проходит, а
    /// после ~16 КБ поток замолкает. Сайт «открывается» и висит, и ни одна
    /// проверка по коду ответа этого не ловит — код ответа приходит до обрыва.
    /// Отсюда и вопрос, на который отвечает этот мост: переживает ли поток
    /// 12 КиБ (12 * 1024 = 12288 Б) или обрывается раньше.
    ///
    /// Вся логика (порог, вердикты, таймаут от RTT) живёт в общем
    /// `AutoZapret.Diag.Tcp16Test` — том же файле, что у десктопа. Здесь только
    /// то, чего у десктопа нет: поток, ассеты Android и отправка в интерфейс.
    ///
    /// ПРАВИЛО, ради которого файл вообще отдельный: любое завершение работы
    /// обязано отправить терминальное сообщение (`ok:true` или `ok:false`).
    /// Молчание неотличимо от поломки, и человек ищет причину там, где её нет.
    /// </summary>
    internal static class Tcp16Bridge
    {
        /// <summary>Имя ассета. Тот же файл, что читает десктоп.</summary>
        private const string AssetName = "diag/tcp16.json";

        /// <summary>Сколько целей проверяем, если интерфейс не попросил иначе.</summary>
        private const int DefaultCount = 6;

        /// <summary>
        /// Потолок целей. Больше десятка на телефоне — это уже минуты ожидания
        /// и мегабайты трафика: каждая цель прокачивает до 40 КБ в обе стороны.
        /// </summary>
        private const int MaxCount = 16;

        /// <summary>Одновременно проверяемых целей: четыре не забивают мобильный канал.</summary>
        private const int Parallel = 4;

        /// <summary>
        /// Таймаут подключения. Дальше Tcp16Test пересчитывает свой таймаут
        /// чтения от измеренного RTT, поэтому фиксированное число здесь — только
        /// про установку TCP, а не про передачу.
        /// </summary>
        private const int BaseTimeoutMs = 6000;

        /// <summary>
        /// 1 = прогон уже идёт. Два одновременных прогона не просто удваивают
        /// время: они конкурируют за канал, и обе проверки врут в сторону
        /// «обрыв», потому что канал честно не успевает.
        /// </summary>
        private static int _running;

        /// <summary>
        /// ASN для встроенного списка: если файла в APK нет, показать номер
        /// сети всё равно нужно, иначе в интерфейсе будет пустое поле.
        /// Номера взяты из того же tcp16.json (те же провайдеры).
        /// </summary>
        private static readonly Dictionary<string, string> BuiltinAsn =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "HE-01", "24940" },   // Hetzner
                { "CF-01", "13335" },   // Cloudflare
                { "CDN-02", "60068" },  // CDN77 / Datacamp
                { "AK-01", "20940" },   // Akamai
                { "AWS-02", "16509" },  // Amazon
                { "DO-01", "14061" }    // DigitalOcean
            };

        /// <summary>
        /// Взяли действие — обязаны отправить результат. Не взяли — вернуть false.
        /// </summary>
        public static bool Handle(MainActivity owner, string action, JSONObject msg)
        {
            if (!string.Equals(action, "diag.tcp16", StringComparison.Ordinal)) return false;

            int count = msg != null ? msg.OptInt("count", DefaultCount) : DefaultCount;

            // Ноль и отрицательное число — это не «проверь ничего», а
            // отсутствующее значение: интерфейс прислал пустое поле.
            if (count < 1) count = DefaultCount;
            if (count > MaxCount) count = MaxCount;

            if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            {
                // Второй запрос при живом прогоне. Отвечаем сразу и честно:
                // молча проигнорировать — значит оставить кнопку в «…».
                owner.EmitLog("TCP16: запрос отклонён — проверка уже идёт");

                JSONObject busy = new JSONObject();
                busy.Put("ok", false);
                busy.Put("error", "проверка уже идёт");
                busy.Put("verdict", "проверка уже идёт — дождитесь окончания");
                busy.Put("passed", 0);
                busy.Put("total", 0);
                busy.Put("timedOut", 0);
                busy.Put("detected", 0);
                busy.Put("unknown", 0);
                busy.Put("items", new JSONArray());

                owner.EmitResult(action, busy);
                return true;
            }

            // Приведение к ThreadStart обязательно: без него анонимный делегат
            // неоднозначен между ThreadStart и ParameterizedThreadStart (CS0121).
            Thread thread = new Thread((ThreadStart)delegate { Run(owner, action, count); })
            {
                IsBackground = true,
                Name = "diag-tcp16"
            };

            try
            {
                thread.Start();
            }
            catch (Exception ex)
            {
                // Поток не поднялся — это тоже терминальный исход, а не тишина.
                Interlocked.Exchange(ref _running, 0);
                owner.EmitLog("TCP16: поток не запустился — " + ex.GetType().Name);
                Fail(owner, action, "не удалось запустить проверку: " + ex.Message, 0);
            }

            return true;
        }

        // ------------------------------------------------------------- прогон

        private static void Run(MainActivity owner, string action, int count)
        {
            Stopwatch total = Stopwatch.StartNew();

            try
            {
                // Порог печатаем в байтах: «12 КиБ» и «12288 Б» человек сверяет
                // с тем, что видит в интерфейсе, и не спрашивает, откуда 12000.
                owner.EmitLog("TCP16: обрыв по объёму, порог " +
                              (Tcp16Test.MinBlockKb * 1024) + " Б (" +
                              Tcp16Test.MinBlockKb + " КБ)");

                Dictionary<string, string> asnById =
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                string source;
                List<Tcp16Target> all = LoadTargets(owner, asnById, out source);

                List<Tcp16Target> picked = Pick(all, count, asnById);

                if (picked.Count == 0)
                {
                    total.Stop();
                    owner.EmitLog("TCP16: целей нет — проверять нечего");
                    Fail(owner, action, "нет целей для проверки", total.ElapsedMilliseconds);
                    return;
                }

                owner.EmitLog("TCP16: целей " + picked.Count + " · источник: " + source +
                              " · параллельно " + Parallel);

                List<Tcp16Result> results = Tcp16Test.ProbeAll(picked, BaseTimeoutMs, Parallel);

                if (results.Count == 0)
                {
                    total.Stop();
                    owner.EmitLog("TCP16: ни одна цель не ответила за отведённое время");
                    Fail(owner, action, "ни одна цель не проверена за отведённое время",
                         total.ElapsedMilliseconds);
                    return;
                }

                int passed = 0, timedOut = 0, detected = 0, unknown = 0;

                JSONArray items = new JSONArray();

                foreach (Tcp16Result r in results)
                {
                    if (r.Verdict == Tcp16Verdict.Ok) passed++;
                    else if (r.Verdict == Tcp16Verdict.Detected) detected++;
                    else if (r.Verdict == Tcp16Verdict.Timeout) timedOut++;
                    else unknown++;

                    // Построчно в журнал: в интерфейсе помещается вердикт, а
                    // причина («обрыв: ConnectionReset», RTT, таймаут) видна
                    // только здесь — и именно она нужна при разборе архива.
                    owner.EmitLog("TCP16: " + r.ToLine());

                    string id = IdFor(picked, r);

                    JSONObject item = new JSONObject();
                    item.Put("id", id);
                    item.Put("asn", AsnFor(asnById, id));
                    item.Put("ip", r.Ip);
                    item.Put("bytes", r.BytesSent);
                    item.Put("kind", r.Verdict.ToString());
                    item.Put("ms", r.ElapsedMs);

                    items.Put(item);
                }

                string verdict = Tcp16Test.Verdict(results);

                total.Stop();

                JSONObject payload = new JSONObject();
                payload.Put("ok", true);
                payload.Put("verdict", verdict);
                payload.Put("passed", passed);
                payload.Put("total", results.Count);
                payload.Put("timedOut", timedOut);
                payload.Put("detected", detected);
                payload.Put("unknown", unknown);
                payload.Put("source", source);
                payload.Put("ms", (int)total.ElapsedMilliseconds);
                payload.Put("items", items);

                owner.EmitLog("TCP16: " + verdict + " · " + total.ElapsedMilliseconds + " мс");

                // Ответ целиком — в журнал. Это не дублирование ради красоты:
                // именно эти поля читает интерфейс, и в архиве поддержки они
                // должны быть видны без экрана. Если ключ переименуется и
                // экран перестанет показывать результат, здесь это будет
                // видно сразу, а не «кнопка нажалась и ничего».
                owner.EmitLog("TCP16: ответ " + payload.ToString());

                owner.EmitResult(action, payload);
            }
            catch (Exception ex)
            {
                // Исключение внутри потока не должно уносить ответ с собой:
                // снаружи это выглядело бы как «нажал и ничего».
                total.Stop();

                try { owner.EmitLog("TCP16: ОШИБКА — " + ex.GetType().Name + ": " + ex.Message); }
                catch { }

                Fail(owner, action, ex.GetType().Name + ": " + ex.Message,
                     total.ElapsedMilliseconds);
            }
            finally
            {
                Interlocked.Exchange(ref _running, 0);
            }
        }

        // ------------------------------------------------------------ цели

        /// <summary>
        /// Список целей. Сначала ассет (тот же tcp16.json, что у десктопа),
        /// при любой неудаче — встроенный список: пустой список выглядит как
        /// «проверка не нашла целей», хотя виновата упаковка.
        /// </summary>
        private static List<Tcp16Target> LoadTargets(MainActivity owner,
                                                     Dictionary<string, string> asnById,
                                                     out string source)
        {
            string text = ReadAsset(owner, AssetName);

            if (string.IsNullOrEmpty(text))
            {
                // Молчать здесь нельзя: список молча урезается до шести
                // встроенных целей, а человек уверен, что проверил 110.
                // Причину называем прямо в журнале.
                owner.EmitLog("TCP16: ассета " + AssetName +
                              " нет в APK — беру встроенный список (6 целей)");
            }
            else
            {
                string temp = null;

                try
                {
                    // Ассет в APK — запись zip, а не файл: Tcp16Test.LoadTargets
                    // принимает путь. Кладём копию в кэш приложения, читаем
                    // общим разборщиком и сразу удаляем.
                    temp = Path.Combine(owner.CacheDir.AbsolutePath, "tcp16.json");
                    File.WriteAllText(temp, text, new UTF8Encoding(false));

                    List<Tcp16Target> targets = Tcp16Test.LoadTargets(temp);

                    if (targets.Count > 0)
                    {
                        CollectAsn(text, asnById);
                        source = "assets/" + AssetName;
                        return targets;
                    }
                }
                catch (Exception ex)
                {
                    owner.EmitLog("TCP16: список из ассета не прочитан (" +
                                  ex.GetType().Name + ") — беру встроенный");
                }
                finally
                {
                    try { if (temp != null && File.Exists(temp)) File.Delete(temp); }
                    catch { }
                }
            }

            source = "встроенный список";
            return Tcp16Test.BuiltinTargets();
        }

        /// <summary>
        /// Цели для прогона: разные СЕТИ, а не первые N подряд.
        ///
        /// Сначала по одной цели на каждый ASN, и только потом добираем
        /// остальные. Ключ по провайдеру здесь не годится: в tcp16.json одна
        /// и та же автономная система подписана по-разному («Hetzner»,
        /// «Hetzner Cloud 2», «Hetzner Cloud 3»), и отбор «по провайдеру»
        /// давал 5 целей из 6 в одной сети — то есть проверял одну точку
        /// вмешательства шесть раз. Проверка задумана как «режет ли провайдер
        /// объём ВООБЩЕ», поэтому шесть целей должны быть в шести сетях.
        ///
        /// Обход идёт «шагом», а не подряд: файл сгруппирован по провайдерам,
        /// и первые записи — девять Hetzner. Даже с отбором по ASN это давало
        /// четыре сети одного оператора из шести, то есть проверку одной
        /// магистрали. Шаг по всему файлу даёт Cloudflare, CDN77, Akamai,
        /// AWS и DigitalOcean в одном прогоне.
        ///
        /// Провайдер остаётся запасным ключом: у цели может не быть ASN.
        /// </summary>
        private static List<Tcp16Target> Pick(List<Tcp16Target> all, int count,
                                             Dictionary<string, string> asnById)
        {
            List<Tcp16Target> picked = new List<Tcp16Target>();
            HashSet<string> networks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            List<Tcp16Target> order = Spread(all, count);

            // первый проход: по одной цели на сеть
            foreach (Tcp16Target target in order)
            {
                string asn;
                if (!asnById.TryGetValue(target.Id, out asn)) asn = "";
                if (asn.Length == 0) BuiltinAsn.TryGetValue(target.Id, out asn);

                string network = asn.Length > 0 ? "as" + asn : "p:" + target.Provider;

                if (!networks.Add(network)) continue;

                picked.Add(target);
                taken.Add(target.Ip + ":" + target.Port);

                if (picked.Count >= count) return picked;
            }

            // второй проход: сетей меньше, чем просили — добираем остальными,
            // чтобы «проверено 4 из 6» не выглядело как потеря целей
            foreach (Tcp16Target target in order)
            {
                if (!taken.Add(target.Ip + ":" + target.Port)) continue;

                picked.Add(target);
                if (picked.Count >= count) break;
            }

            return picked;
        }

        /// <summary>
        /// Порядок обхода списка: каждый k-й элемент, затем всё оставшееся.
        /// Детерминированно (в отличие от перемешивания): два прогона подряд
        /// проверяют одни и те же цели, и результаты сравнимы между собой.
        /// </summary>
        private static List<Tcp16Target> Spread(List<Tcp16Target> all, int count)
        {
            List<Tcp16Target> order = new List<Tcp16Target>(all.Count);

            int step = Math.Max(1, all.Count / Math.Max(1, count));

            for (int i = 0; i < all.Count; i += step) order.Add(all[i]);

            HashSet<Tcp16Target> placed = new HashSet<Tcp16Target>(order);

            foreach (Tcp16Target target in all)
                if (placed.Add(target)) order.Add(target);

            return order;
        }

        /// <summary>
        /// Идентификатор цели по результату. В Tcp16Result его нет (тест живёт
        /// по IP), поэтому ищем по адресу и порту: пара уникальна в списке.
        /// </summary>
        private static string IdFor(List<Tcp16Target> targets, Tcp16Result result)
        {
            foreach (Tcp16Target t in targets)
            {
                if (string.Equals(t.Ip, result.Ip, StringComparison.Ordinal) &&
                    t.Port == result.Port)
                {
                    return t.Id;
                }
            }

            return "";
        }

        private static string AsnFor(Dictionary<string, string> asnById, string id)
        {
            if (id.Length == 0) return "";

            string asn;
            if (asnById.TryGetValue(id, out asn) && asn.Length > 0) return asn;
            if (BuiltinAsn.TryGetValue(id, out asn)) return asn;

            return "";
        }

        /// <summary>
        /// Номер ASN по id. Нужен только для показа — сам тест работает по IP.
        /// В исходном файле после номера стоит символ флага страны, который до
        /// нас дошёл как «?», поэтому берём ведущие цифры: иначе в интерфейс
        /// попадёт «24940?».
        /// </summary>
        private static void CollectAsn(string text, Dictionary<string, string> map)
        {
            List<object> items = Json.ParseSafe(text) as List<object>;
            if (items == null) return;

            foreach (object item in items)
            {
                Dictionary<string, object> m = item as Dictionary<string, object>;
                if (m == null) continue;

                string id = Json.GetString(m, "id", "");
                if (id.Length == 0) continue;

                string digits = Digits(Json.GetString(m, "asn", ""));
                if (digits.Length > 0) map[id] = digits;
            }
        }

        private static string Digits(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";

            int end = 0;
            while (end < text.Length && text[end] >= '0' && text[end] <= '9') end++;

            return text.Substring(0, end);
        }

        /// <summary>
        /// Прочитать ассет. Путь зависит от того, как задан Link в csproj,
        /// поэтому пробуем оба варианта — ошибка здесь стоит дорого: список
        /// целей молча окажется пустым.
        /// </summary>
        private static string ReadAsset(MainActivity owner, string assetName)
        {
            string[] candidates = { assetName, "Assets/" + assetName };

            foreach (string path in candidates)
            {
                try
                {
                    using (Stream stream = owner.Assets.Open(path))
                    using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
                    {
                        string text = reader.ReadToEnd();

                        if (!string.IsNullOrEmpty(text)) return text;
                    }
                }
                catch
                {
                }
            }

            return null;
        }

        // ---------------------------------------------------------- отказы

        /// <summary>
        /// Терминальное сообщение об отказе. Не бросает: вызывается из catch,
        /// и второе исключение здесь уронило бы поток без ответа.
        /// </summary>
        private static void Fail(MainActivity owner, string action, string reason, long elapsedMs)
        {
            try
            {
                JSONObject payload = new JSONObject();
                payload.Put("ok", false);
                payload.Put("error", reason);
                payload.Put("verdict", "проверка не выполнена: " + reason);
                payload.Put("passed", 0);
                payload.Put("total", 0);
                payload.Put("timedOut", 0);
                payload.Put("detected", 0);
                payload.Put("unknown", 0);
                payload.Put("ms", (int)elapsedMs);
                payload.Put("items", new JSONArray());

                owner.EmitResult(action, payload);
            }
            catch
            {
            }
        }
    }
}
