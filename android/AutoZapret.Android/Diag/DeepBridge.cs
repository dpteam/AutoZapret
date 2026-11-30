using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using AutoZapret.Diag;
using Org.Json;

namespace AutoZapret.Android.Diag
{
    /// <summary>
    /// Глубокая проверка целей: не «открылось / не открылось», а «на какой
    /// стадии и почему».
    ///
    /// Зачем это отдельно от пробы. Проба отвечает одним словом, и на телефоне
    /// это слово почти всегда «таймаут»: DPI молчит, а человек не знает, чинить
    /// ему DNS, стратегию или вообще идти за прокси. Стадийный вердикт
    /// (`SynDrop` = не пускают по адресу, `TlsDrop` = не пускают по имени в SNI,
    /// `TlsMitm` = сертификат подменяют до нас) отвечает на вопрос «что делать»,
    /// и это разные ответы с разным лечением.
    ///
    /// Логика разбора живёт в переносимом `src/Diag/DeepProbe.cs` — тот же файл,
    /// что у десктопа. Здесь только обвязка Android: фоновый поток, JSON и
    /// терминальное сообщение. Дублировать классификацию нельзя: разойдясь,
    /// она начнёт называть одну и ту же блокировку по-разному на телефоне и на
    /// компьютере, и виноватой окажется «программа».
    ///
    /// ПРАВИЛО, ради которого всё написано именно так: `OnMessage` работает на
    /// UI-потоке. Проба восьми целей с таймаутами — это десятки секунд, и в
    /// UI-потоке они превращаются в «приложение зависло». Поэтому вся сеть —
    /// в `new Thread { IsBackground = true }`, а результат уходит через
    /// `EmitResult` уже оттуда (`Deliver` сам переходит в UI-поток).
    /// </summary>
    internal static class DeepBridge
    {
        /// <summary>
        /// Сколько целей проверяем за один запуск.
        ///
        /// Восемь — тот же потолок, что у `ProbeTargets.MaxOwn` на десктопе.
        /// Одна цель — это до нескольких таймаутов подряд, поэтому «проверить
        /// тридцать» означает «ждать и закрыть окно».
        /// </summary>
        private const int MaxHosts = 8;

        /// <summary>
        /// Таймаут одной стадии одного домена.
        ///
        /// Шесть секунд, а не восемь: `DeepProbe` внутри делает до двух адресов
        /// и до двух версий TLS, то есть один домен — это до четырёх ожиданий.
        /// Восемь секунд на стадию давали бы полминуты на один домен.
        /// </summary>
        private const int StageTimeoutSec = 6;

        /// <summary>
        /// Сколько целей проверяем одновременно.
        ///
        /// Три, а не восемь. Один поток на цель — это восемь одновременных
        /// TLS-рукопожатий к заблокированным именам: DPI видит всплеск, и вердикт
        /// перестаёт быть про одну цель. Один поток на всё — минуты ожидания.
        /// </summary>
        private const int Workers = 3;

        /// <summary>Общий бюджет на разрешение имён для списка целей.</summary>
        private const int DnsBudgetMs = 4000;

        /// <summary>Таймаут одной пробы URL: она одна, и её не жалко.</summary>
        private const int ProbeTimeoutSec = 10;

        public static bool Handle(MainActivity owner, string action, JSONObject msg)
        {
            switch (action)
            {
                case "diag.deep":
                    StartDeep(owner, msg);
                    return true;

                case "diag.probe":
                    StartProbe(owner, msg);
                    return true;

                case "diag.targets":
                    StartTargets(owner);
                    return true;

                default:
                    return false;
            }
        }

        // ------------------------------------------------------------------ deep

        /// <summary>
        /// `diag.deep`: стадийный разбор списка целей.
        ///
        /// Разбор параметров делаем ДО запуска потока: если `hosts` — мусор,
        /// честнее ответить сразу и тем же путём, а не внутри потока, где
        /// исключение пришлось бы ловить отдельно.
        /// </summary>
        private static void StartDeep(MainActivity owner, JSONObject msg)
        {
            List<string> hosts = new List<string>();
            string note;

            try
            {
                ReadHosts(msg, hosts, out note);
            }
            catch (Exception ex)
            {
                hosts.Clear();
                note = "параметр hosts не разобрался: " + Describe(ex);
            }

            if (hosts.Count == 0)
            {
                // Список целей по умолчанию — те же встроенные цели, что
                // проверяет перебор стратегий. Свои домены на Android пока не
                // читаются (нет общего с десктопом каталога списков), и молчать
                // об этом нельзя: иначе «проверил свои» окажется неправдой.
                foreach (ProbeTarget target in ConnectivityProbe.ZapretTargets())
                {
                    string host = HostOf(target.Url);
                    if (host.Length == 0 || hosts.Contains(host)) continue;
                    if (hosts.Count >= MaxHosts) break;
                    hosts.Add(host);
                }

                note = note.Length > 0
                    ? note + "; цели по умолчанию (встроенные)"
                    : "цели по умолчанию (встроенные)";
            }

            if (hosts.Count == 0)
            {
                // Нет ни своих, ни встроенных — это поломка данных, а не «всё
                // хорошо». Ответ обязателен: иначе кнопка останется в «…».
                JSONObject empty = ErrorPayload("diag.deep", "нет ни одной цели для проверки");
                owner.EmitResult("diag.deep", empty);
                owner.EmitLog("DIAG: глубокая проверка не запущена — нет целей");
                return;
            }

            // ThreadStart явно: анонимный делегат без параметров иначе
            // неоднозначен между ThreadStart и ParameterizedThreadStart.
            Thread thread = new Thread(new ThreadStart(delegate { RunDeep(owner, hosts, note); }));

            thread.IsBackground = true;   // выход из приложения не должен ждать пробу
            thread.Name = "diag-deep";
            thread.Start();
        }

        private static void RunDeep(MainActivity owner, List<string> hosts, string note)
        {
            try
            {
                owner.EmitLog("DIAG: глубокая проверка " + hosts.Count + " целей — " + note);

                Stopwatch watch = Stopwatch.StartNew();

                // Результаты раскладываем по индексу исходного списка, а не по
                // порядку готовности: иначе экран переставляет цели местами
                // между запусками, и сравнить два прогона глазами невозможно.
                JSONObject[] items = new JSONObject[hosts.Count];

                object gate = new object();
                int next = 0;
                int done = 0;

                int workers = Math.Min(Workers, hosts.Count);
                Thread[] threads = new Thread[workers];

                for (int i = 0; i < workers; i++)
                {
                    Thread thread = new Thread(new ThreadStart(delegate
                    {
                        while (true)
                        {
                            int index;

                            lock (gate)
                            {
                                if (next >= hosts.Count) return;
                                index = next++;
                            }

                            JSONObject item;

                            try
                            {
                                item = ProbeHost(hosts[index]);
                            }
                            catch (Exception ex)
                            {
                                // Упавшая цель не должна уносить весь прогон:
                                // остальные цели ещё можно проверить.
                                item = FailureItem(hosts[index], ex);
                            }

                            items[index] = item;

                            int passed;

                            lock (gate) passed = ++done;

                            // Прогресс — единственное, что отличает «долго» от
                            // «зависло». Ошибка отправки прогресса не должна
                            // ронять поток: терминальное сообщение важнее.
                            try { Report(owner, item, passed, hosts.Count); }
                            catch { }
                        }
                    }));

                    thread.IsBackground = true;
                    thread.Name = "diag-deep-" + (i + 1);
                    threads[i] = thread;
                    thread.Start();
                }

                foreach (Thread thread in threads) thread.Join();

                watch.Stop();

                JSONArray list = new JSONArray();
                int okCount = 0;

                for (int i = 0; i < items.Length; i++)
                {
                    JSONObject item = items[i] ?? FailureItem(hosts[i], null);
                    if (item.OptBoolean("ok", false)) okCount++;
                    list.Put(item);
                }

                string summary = "проверено " + items.Length + " за " + ElapsedText(watch.ElapsedMilliseconds) +
                                 ": открывается " + okCount + ", с блокировкой " + (items.Length - okCount);

                JSONObject payload = new JSONObject();
                payload.Put("ok", true);
                payload.Put("note", JoinNote(note, summary));
                payload.Put("items", list);

                // Сводка отдельными полями: интерфейсу не нужно пересчитывать
                // её из items, а расчёт «в двух местах» рано или поздно разойдётся.
                payload.Put("okCount", okCount);
                payload.Put("total", items.Length);
                payload.Put("ms", (int)watch.ElapsedMilliseconds);

                owner.EmitResult("diag.deep", payload);
                owner.EmitLog("DIAG: " + summary);
            }
            catch (Exception ex)
            {
                // Терминальное сообщение обязательно даже здесь: без него
                // кнопка в интерфейсе останется в «…» навсегда.
                owner.EmitLog("DIAG: глубокая проверка упала — " + Describe(ex));
                owner.EmitResult("diag.deep", ErrorPayload("diag.deep", "глубокая проверка упала: " + Describe(ex)));
            }
        }

        /// <summary>
        /// Одна цель: стадия, вердикт, время.
        ///
        /// Свой экземпляр `DeepProbe` на цель — у него внутри кеш IP-заглушек,
        /// и общий экземпляр на три потока означал бы синхронизацию там, где
        /// она ничего не даёт (заглушки мы всё равно не изучаем).
        /// </summary>
        private static JSONObject ProbeHost(string host)
        {
            Stopwatch watch = Stopwatch.StartNew();

            BlockKind kind = BlockKind.Unknown;
            string detail = "";

            try
            {
                kind = new DeepProbe().Classify(host, StageTimeoutSec, out detail);
            }
            catch (Exception ex)
            {
                // Классификация не имеет права уронить прогон: непроверенная
                // цель с причиной полезнее, чем «ничего не произошло».
                kind = BlockKind.OsError;
                detail = Describe(ex);
            }

            watch.Stop();

            JSONObject item = new JSONObject();
            item.Put("host", host);
            item.Put("kind", kind.ToString());
            item.Put("short", BlockKindText.Short(kind));
            item.Put("russian", BlockKindText.Russian(kind));
            item.Put("suggest", Suggest(kind));
            item.Put("ms", (int)watch.ElapsedMilliseconds);
            item.Put("ok", BlockKindText.IsOk(kind));

            // Подробность стадии («TLS 1.3: таймаут рукопожатия (TimedOut)») —
            // отдельным полем. `russian` — общий смысл, и подменять его
            // подробностью значило бы сделать его непригодным для списка.
            item.Put("detail", detail ?? "");

            return item;
        }

        /// <summary>Цель, которую не удалось проверить: тоже строка в списке, а не пропуск.</summary>
        private static JSONObject FailureItem(string host, Exception ex)
        {
            JSONObject item = new JSONObject();
            item.Put("host", host);
            item.Put("kind", BlockKind.OsError.ToString());
            item.Put("short", BlockKindText.Short(BlockKind.OsError));
            item.Put("russian", BlockKindText.Russian(BlockKind.OsError));
            item.Put("suggest", "");
            item.Put("ms", 0);
            item.Put("ok", false);
            item.Put("detail", ex != null ? Describe(ex) : "проверка не выполнена");

            return item;
        }

        /// <summary>
        /// Семейства стратегий одной строкой.
        ///
        /// `Suggest` возвращает массив, потому что «попробуйте эти три» — это
        /// три разных варианта, а не одна фраза. В интерфейсе они идут подряд
        /// через запятую: отдельные поля заставили бы разметку знать, что их
        /// бывает несколько.
        /// </summary>
        private static string Suggest(BlockKind kind)
        {
            string[] families = BlockKindText.Suggest(kind);
            if (families == null || families.Length == 0) return "";

            return string.Join(", ", families);
        }

        private static void Report(MainActivity owner, JSONObject item, int passed, int total)
        {
            string host = item.OptString("host", "");
            string kind = item.OptString("kind", "");
            string shortText = item.OptString("short", "");
            string russian = item.OptString("russian", "");
            int ms = item.OptInt("ms");

            owner.EmitLog("DIAG: " + host + " -> " + shortText + " (" + russian + "), " + ms + " мс");

            JSONObject progress = new JSONObject();
            progress.Put("type", "diag.deep.progress");
            progress.Put("done", passed);
            progress.Put("total", total);
            progress.Put("host", host);
            progress.Put("kind", kind);
            progress.Put("short", shortText);
            progress.Put("ms", ms);

            owner.EmitMessage(progress);
        }

        // ----------------------------------------------------------------- probe

        private static void StartProbe(MainActivity owner, JSONObject msg)
        {
            string url = msg != null ? msg.OptString("url", "") : "";

            Thread thread = new Thread(new ThreadStart(delegate { RunProbe(owner, url); }));

            thread.IsBackground = true;
            thread.Name = "diag-probe";
            thread.Start();
        }

        private static void RunProbe(MainActivity owner, string url)
        {
            try
            {
                string error;
                string address = NormalizeUrl(url, out error);

                if (address.Length == 0)
                {
                    JSONObject bad = new JSONObject();
                    bad.Put("ok", false);
                    bad.Put("note", error);
                    bad.Put("url", url ?? "");
                    bad.Put("blocked", false);
                    bad.Put("redirectTo", "");

                    owner.EmitResult("diag.probe", bad);
                    owner.EmitLog("DIAG: проба не запущена — " + error);
                    return;
                }

                string host = HostOf(address);

                owner.EmitLog("DIAG: проба " + address);

                // Тот же путь, что у перебора стратегий (`ConnectivityProbe`),
                // а не своя проверка: иначе диагностика и подбор оценивают один
                // и тот же сайт по-разному, и виноватой оказывается стратегия.
                ProbeResult result = new ConnectivityProbe().CheckOne(
                    new ProbeTarget(host, address, false), ProbeTimeoutSec);

                string verdict = VerdictText(result);
                string reason = result.Ok
                    ? "открывается"
                    : (result.Error != null && result.Error.Length > 0 ? result.Error : "нет ответа");

                JSONObject payload = new JSONObject();
                payload.Put("ok", true);   // запрос выполнен; про сайт говорит verdict
                payload.Put("url", address);
                payload.Put("host", host);
                payload.Put("status", result.Status);
                payload.Put("ms", result.ElapsedMs);
                payload.Put("verdict", verdict);
                payload.Put("reason", reason);
                payload.Put("blocked", result.Blocked);
                payload.Put("redirectTo", result.RedirectTo ?? "");
                payload.Put("reachable", result.Ok);
                payload.Put("truncated", result.Truncated);
                payload.Put("size", result.Size);

                owner.EmitResult("diag.probe", payload);
                owner.EmitLog("DIAG: " + address + " -> " + verdict + ", " + reason +
                              ", HTTP " + result.Status + ", " + result.ElapsedMs + " мс");
            }
            catch (Exception ex)
            {
                owner.EmitLog("DIAG: проба упала — " + Describe(ex));

                JSONObject payload = new JSONObject();
                payload.Put("ok", false);
                payload.Put("note", "проба упала: " + Describe(ex));
                payload.Put("url", url ?? "");
                payload.Put("blocked", false);
                payload.Put("redirectTo", "");

                owner.EmitResult("diag.probe", payload);
            }
        }

        /// <summary>
        /// Вердикт одной строкой.
        ///
        /// `Truncated` и `NoResponse` — не из `HttpVerdict`, а добавлены здесь
        /// намеренно. Обрезка тела (16–20 КБ) и полное отсутствие ответа — это
        /// две разные поломки, и обе снаружи выглядят как «не открылось»;
        /// `Ok` в их случае был бы прямой ложью, а «HttpError» без статуса
        /// ничего не объясняет.
        /// </summary>
        private static string VerdictText(ProbeResult result)
        {
            if (result.Ok) return "Ok";
            if (result.Truncated) return "Truncated";

            if (result.Verdict == HttpVerdict.Blocked) return "Blocked";
            if (result.Verdict == HttpVerdict.RedirectSuspect) return "RedirectSuspect";
            if (result.Status == 0) return "NoResponse";

            return "HttpError";
        }

        /// <summary>
        /// Приводит адрес к виду, который понимает HttpClient.
        ///
        /// Без схемы подставляем https: проверяем обход TLS, а не HTTP.
        /// Схемы кроме http/https отвергаем явно — `file://` и `ftp://` это не
        /// проверка обхода, и «попробуем, вдруг» здесь означало бы чтение
        /// локального файла по просьбе из интерфейса.
        /// </summary>
        private static string NormalizeUrl(string url, out string error)
        {
            error = "";

            string value = (url ?? "").Trim();

            if (value.Length == 0)
            {
                error = "не указан url";
                return "";
            }

            if (value.IndexOf("://", StringComparison.Ordinal) < 0)
                value = "https://" + value;

            Uri uri;

            if (!Uri.TryCreate(value, UriKind.Absolute, out uri))
            {
                error = "url не разбирается: " + Shorten(url);
                return "";
            }

            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            {
                error = "проверяются только http и https, а не " + uri.Scheme;
                return "";
            }

            if (uri.Host.Length == 0)
            {
                error = "в url нет имени хоста";
                return "";
            }

            return uri.AbsoluteUri;
        }

        // --------------------------------------------------------------- targets

        private static void StartTargets(MainActivity owner)
        {
            Thread thread = new Thread(new ThreadStart(delegate { RunTargets(owner); }));

            thread.IsBackground = true;
            thread.Name = "diag-targets";
            thread.Start();
        }

        /// <summary>
        /// `diag.targets`: что вообще будет проверяться.
        ///
        /// Группы — по исполнителю, а не по «важности»: у zapret и у прокси
        /// разное лечение, и смешивать их в один список значит предлагать
        /// человеку desync для Telegram, которому нужен WS-прокси.
        /// </summary>
        private static void RunTargets(MainActivity owner)
        {
            try
            {
                List<ProbeTarget> all = ConnectivityProbe.DefaultTargets();

                List<ProbeTarget> zapret = new List<ProbeTarget>();
                List<ProbeTarget> proxy = new List<ProbeTarget>();

                foreach (ProbeTarget target in all)
                {
                    if (string.Equals(target.Engine, "proxy", StringComparison.Ordinal)) proxy.Add(target);
                    else zapret.Add(target);
                }

                // Адреса разрешаем пачкой и с общим бюджетом: список нужен сразу,
                // а `Dns.GetHostAddresses` своего таймаута не имеет — один
                // молчащий резолвер иначе задержал бы экран на минуту.
                Dictionary<string, string> ips = ResolveAll(all, DnsBudgetMs);

                JSONArray groups = new JSONArray();

                if (zapret.Count > 0)
                    groups.Put(Group("zapret", "Цели обхода (zapret)", zapret, ips, ""));

                if (proxy.Count > 0)
                    groups.Put(Group("proxy", "Через прокси (Telegram)", proxy, ips,
                                     "desync не помогает — нужен WS-прокси"));

                JSONObject payload = new JSONObject();
                payload.Put("ok", true);
                payload.Put("groups", groups);
                payload.Put("note", TargetsNote(all.Count, zapret.Count, proxy.Count, ips));

                owner.EmitResult("diag.targets", payload);
                owner.EmitLog("DIAG: целей " + all.Count + " (zapret " + zapret.Count +
                              ", прокси " + proxy.Count + ") — " + payload.OptString("note", ""));
            }
            catch (Exception ex)
            {
                owner.EmitLog("DIAG: список целей упал — " + Describe(ex));
                owner.EmitResult("diag.targets", ErrorPayload("diag.targets", "список целей упал: " + Describe(ex)));
            }
        }

        private static JSONObject Group(string id, string name, List<ProbeTarget> targets,
                                        Dictionary<string, string> ips, string commonNote)
        {
            JSONArray items = new JSONArray();

            foreach (ProbeTarget target in targets)
            {
                string host = HostOf(target.Url);
                if (host.Length == 0) continue;

                string ip;
                if (!ips.TryGetValue(host, out ip)) ip = "";

                List<string> notes = new List<string>();
                if (commonNote.Length > 0) notes.Add(commonNote);
                if (target.Critical) notes.Add("критичная: без неё обход считается провальным");

                JSONObject item = new JSONObject();
                item.Put("host", host);
                item.Put("ip", ip ?? "");
                item.Put("note", string.Join("; ", notes.ToArray()));

                // Адрес целиком — отдельным полем: по нему интерфейс может
                // передать цель в `diag.probe` как есть, не собирая его заново.
                item.Put("url", target.Url);

                items.Put(item);
            }

            JSONObject group = new JSONObject();
            group.Put("id", id);
            group.Put("name", name);
            group.Put("items", items);

            return group;
        }

        private static string TargetsNote(int total, int zapret, int proxy, Dictionary<string, string> ips)
        {
            int resolved = 0;
            int empty = 0;

            foreach (KeyValuePair<string, string> pair in ips)
            {
                if (string.IsNullOrEmpty(pair.Value)) empty++;
                else resolved++;
            }

            string text = "встроенные цели: " + total + " (обход " + zapret + ", прокси " + proxy + ")";

            // «Адрес не получили» — не ошибка списка, но знать о ней надо:
            // по пустому ip видно, что резолвер молчит, и это отдельная причина.
            if (empty > 0) text += "; адрес не разрешился у " + empty + " из " + ips.Count;

            return text;
        }

        /// <summary>
        /// Адреса всех целей, разрешённые параллельно и в общем бюджете.
        ///
        /// Поток на имя, а не цикл: одно медленное имя иначе задерживает все
        /// остальные, хотя они уже готовы. `Join` с остатком бюджета, а не без
        /// таймаута — незавершённые остаются фоновыми и просто не попадут в
        /// ответ: пустой ip честнее, чем «список не открылся».
        /// </summary>
        private static Dictionary<string, string> ResolveAll(List<ProbeTarget> targets, int budgetMs)
        {
            Dictionary<string, string> result = new Dictionary<string, string>(StringComparer.Ordinal);
            List<string> hosts = new List<string>();

            foreach (ProbeTarget target in targets)
            {
                string host = HostOf(target.Url);
                if (host.Length == 0 || hosts.Contains(host)) continue;

                hosts.Add(host);
                result[host] = "";
            }

            object gate = new object();
            List<Thread> threads = new List<Thread>();

            foreach (string host in hosts)
            {
                string name = host;   // своя копия: замыкание на переменную цикла — грабля

                Thread thread = new Thread(new ThreadStart(delegate
                {
                    string ip = "";

                    try
                    {
                        foreach (IPAddress address in Dns.GetHostAddresses(name))
                        {
                            // IPv4 первым: на мобильных сетях IPv6 часто объявлен,
                            // но не работает, и адрес «есть» ничего не значит.
                            if (address.AddressFamily != AddressFamily.InterNetwork) continue;
                            ip = address.ToString();
                            break;
                        }
                    }
                    catch { }

                    lock (gate) result[name] = ip;
                }));

                thread.IsBackground = true;
                thread.Name = "diag-dns";
                thread.Start();
                threads.Add(thread);
            }

            Stopwatch watch = Stopwatch.StartNew();

            foreach (Thread thread in threads)
            {
                int left = budgetMs - (int)watch.ElapsedMilliseconds;
                if (left <= 0) break;

                thread.Join(left);
            }

            return result;
        }

        // --------------------------------------------------------------- helpers

        /// <summary>
        /// Разбор параметра `hosts`.
        ///
        /// Принимаем и массив, и одну строку через запятую: интерфейс может
        /// прислать «youtube.com, discord.com», и отвечать на понятный запрос
        /// «параметр неверный» — это перекладывать свою работу на человека.
        /// </summary>
        private static void ReadHosts(JSONObject msg, List<string> hosts, out string note)
        {
            note = "";

            int skipped = 0;
            int trimmed = 0;

            JSONArray array = msg != null ? msg.OptJSONArray("hosts") : null;

            if (array != null)
            {
                for (int i = 0; i < array.Length(); i++)
                {
                    string host = HostOf(array.OptString(i, ""));

                    if (host.Length == 0) { skipped++; continue; }
                    if (hosts.Contains(host)) continue;

                    if (hosts.Count >= MaxHosts) { trimmed++; continue; }
                    hosts.Add(host);
                }
            }
            else if (msg != null)
            {
                string single = msg.OptString("hosts", "");

                char[] separators = new[] { ',', ' ', ';', '\t', '\r', '\n' };

                foreach (string part in single.Split(separators, StringSplitOptions.RemoveEmptyEntries))
                {
                    string host = HostOf(part);

                    if (host.Length == 0) { skipped++; continue; }
                    if (hosts.Contains(host)) continue;

                    if (hosts.Count >= MaxHosts) { trimmed++; continue; }
                    hosts.Add(host);
                }
            }

            List<string> notes = new List<string>();

            if (skipped > 0) notes.Add("пропущено не-доменов: " + skipped);
            if (trimmed > 0) notes.Add("сверх " + MaxHosts + " не проверяю: " + trimmed);

            note = string.Join("; ", notes.ToArray());
        }

        /// <summary>
        /// Имя хоста из адреса или из записи списка.
        ///
        /// Принимаем и `https://a.com/x`, и `a.com`, и `a.com:8443`: человек
        /// вставляет то, что у него есть, и отказ на `youtube.com` выглядел бы
        /// поломкой. Порт не часть имени — по нему идёт отдельная проверка.
        /// </summary>
        private static string HostOf(string value)
        {
            string text = (value ?? "").Trim();
            if (text.Length == 0) return "";

            int scheme = text.IndexOf("://", StringComparison.Ordinal);
            if (scheme >= 0) text = text.Substring(scheme + 3);

            int cut = text.IndexOfAny(new[] { '/', '?', '#' });
            if (cut >= 0) text = text.Substring(0, cut);

            int at = text.LastIndexOf('@');            // user:pass@host
            if (at >= 0) text = text.Substring(at + 1);

            int colon = text.LastIndexOf(':');         // host:443
            if (colon > 0 && text.IndexOf(']') < 0) text = text.Substring(0, colon);

            text = text.Trim().TrimEnd('.').ToLowerInvariant();

            return LooksLikeHost(text) ? text : "";
        }

        /// <summary>
        /// Похоже ли на имя домена.
        ///
        /// Требуем точку: `localhost` и односложные имена через SNI не
        /// проверяются, и «TCP не встал» про них сказало бы не то. Молча
        /// пропускать их тоже нельзя — счётчик пропущенных уходит в `note`.
        /// </summary>
        private static bool LooksLikeHost(string host)
        {
            if (host.Length == 0 || host.IndexOf('.') < 0) return false;

            foreach (char c in host)
            {
                bool ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '.';
                if (!ok) return false;
            }

            return host[0] != '.' && host[host.Length - 1] != '.';
        }

        /// <summary>
        /// Ответ «ничего не вышло» с теми же полями, что и у успеха.
        ///
        /// Пустой `items`/`groups` вместо отсутствия поля: интерфейс, который
        /// читает `payload.items.length`, иначе упадёт на успешном ответе.
        /// </summary>
        private static JSONObject ErrorPayload(string action, string note)
        {
            JSONObject payload = new JSONObject();
            payload.Put("ok", false);
            payload.Put("note", note ?? "");

            if (action == "diag.deep") payload.Put("items", new JSONArray());
            if (action == "diag.targets") payload.Put("groups", new JSONArray());

            return payload;
        }

        private static string JoinNote(string first, string second)
        {
            if (string.IsNullOrEmpty(first)) return second ?? "";
            if (string.IsNullOrEmpty(second)) return first;

            return first + "; " + second;
        }

        private static string ElapsedText(long ms)
        {
            if (ms < 1000) return ms + " мс";

            return (ms / 1000.0).ToString("0.0") + " с";
        }

        /// <summary>
        /// Причина одной строкой.
        ///
        /// Берём самое глубокое исключение: у сетевых ошибок настоящая причина
        /// всегда внутри, а снаружи лежит «ошибка при отправке запроса».
        /// Переносы строк убираем — строка уходит и в журнал, а он однострочный.
        /// </summary>
        private static string Describe(Exception ex)
        {
            if (ex == null) return "неизвестно";

            Exception inner = ex;
            while (inner.InnerException != null) inner = inner.InnerException;

            string message = (inner.Message ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();

            string type = inner.GetType().Name;
            if (message.Length == 0) return type;

            if (message.Length > 120) message = message.Substring(0, 120) + "…";

            return type + ": " + message;
        }

        private static string Shorten(string text)
        {
            string value = (text ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
            return value.Length > 90 ? value.Substring(0, 90) + "…" : value;
        }
    }
}
