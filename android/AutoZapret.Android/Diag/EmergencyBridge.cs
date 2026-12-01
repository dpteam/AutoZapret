using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using AutoZapret.Android.Engine;
using AutoZapret.Diag;
using AutoZapret.Proxy;
using Org.Json;

namespace AutoZapret.Android.Diag
{
    /// <summary>
    /// Аварийный режим — одна кнопка, которая ставит технику с наибольшим
    /// шансом, включает обход и ЧЕСТНО говорит, помогло ли.
    ///
    /// ЗАЧЕМ ОТДЕЛЬНО ОТ «ВКЛЮЧИТЬ ОБХОД»
    ///   Человек в поездке/на чужой сети: обычная техника не пробивает, DNS
    ///   подменён, обновиться нечем, а разбираться в списке из десяти техник
    ///   и трёх профилей zapret он не может. Здесь одно действие и один ответ:
    ///   «работает» или «вот что именно не так».
    ///
    /// ПОЧЕМУ ИМЕННО fake, А НЕ РАЗРЕЗ
    ///   Замерено на Nothing A015 (Android 16), MTS LTE, 5 целей:
    ///     fake8          -> 5/5 (youtube 1-2 с, google 0.6 с)
    ///     fake-split     -> 4/5
    ///     oob            -> 4/5
    ///     disorder-oob   -> 3/5
    ///     split1/split2/multisplit/disorder/без обхода -> 2/5
    ///   То есть разрез на этой сети не помогает ВООБЩЕ, а подставное
    ///   рукопожатие с TTL 8 пробивает всё. Поэтому аварийный выбор — `fake8`
    ///   (id из `DesyncPresets`, не выдуманный здесь литерал).
    ///
    /// ПОЧЕМУ ПРОВЕРКА ИДЁТ ЧЕРЕЗ СОБСТВЕННЫЙ SOCKS5, А НЕ «ПРОСТО В ИНТЕРНЕТ»
    ///   Приложение исключено из своего же туннеля
    ///   (`AddDisallowedApplication(PackageName)` в `ZapretVpnService`, иначе
    ///   петля), поэтому прямой `TcpClient`/`HttpClient` из нашего процесса
    ///   обход НЕ испытывает: он идёт по физической сети, где DPI работает как
    ///   обычно. Проверка «напрямую» сказала бы «не помогло» при полностью
    ///   рабочем обходе — ровно та ложь, из-за которой человек меняет рабочую
    ///   стратегию.
    ///
    ///   Трафик телефона идёт так: приложение → tun → hev → SOCKS5
    ///   127.0.0.1:порт → (движок) → интернет. Значит проверять надо ровно
    ///   этот SOCKS5: тот же разрез, тот же `ForwardPort` в движок.
    ///
    ///   Прямая проба (`ConnectivityProbe.CheckOne`, тот же путь, что у
    ///   диагностики) при этом не выбрасывается: она нужна, чтобы ОТЛИЧИТЬ
    ///   «сеть блокирует по адресу» от «мешает сама техника». Совет без этого
    ///   различия — гадание.
    ///
    /// ЧТО ВОЗВРАЩАЕТСЯ ВСЕГДА
    ///   Терминальное сообщение: успех, провал, исключение, «VPN не включился».
    ///   Молчание в интерфейсе неотличимо от поломки кнопки.
    /// </summary>
    internal static class EmergencyBridge
    {
        /// <summary>Имя файла настроек — то же, что у активности и сервиса.</summary>
        private const string PrefsName = "autozapret";

        /// <summary>
        /// Куда кладём снимок прежних настроек. Отдельный ключ, а не файл:
        /// настройки уже живут в `SharedPreferences`, и второй источник правды
        /// на диске разошёлся бы с первым.
        /// </summary>
        private const string BackupKey = "emergency_backup";

        /// <summary>
        /// Техника аварийного режима. Значение обязано существовать в
        /// `DesyncPresets.All` — иначе `ById` молча вернёт `split1`, то есть
        /// ровно ту технику, которая на живой сети не пробивает ничего.
        /// </summary>
        private const string EmergencyTechnique = "fake8";

        /// <summary>Сколько ждём подъёма VPN. Сервис поднимает туннель и движок.</summary>
        private const int VpnUpTimeoutMs = 8000;

        /// <summary>Сколько ждём, пока прежний туннель отпустит драйвер и порт.</summary>
        private const int VpnDownTimeoutMs = 6000;

        /// <summary>Таймаут одной проверки через обход.</summary>
        private const int BypassTimeoutMs = 8000;

        /// <summary>Таймаут прямой пробы: она нужна только для совета.</summary>
        private const int DirectTimeoutSec = 6;

        /// <summary>Потолок заголовков ответа: защита от мусора вместо ответа.</summary>
        private const int MaxHeaderBytes = 32 * 1024;

        /// <summary>1 = аварийный режим уже идёт. Второй запуск не нужен: он
        /// перезапустит VPN под руками и даст два ответа на одну кнопку.</summary>
        private static int _running;

        /// <summary>1 = возврат настроек уже идёт.</summary>
        private static int _restoring;

        // --------------------------------------------------------------- цели

        /// <summary>
        /// Цели проверки. Две, и обе обязательные:
        ///   * `example.com` — «есть ли вообще интернет»: его почти нигде не
        ///     блокируют, и его провал означает «сети нет», а не «обход не тот»;
        ///   * `www.youtube.com` — то, ради чего обход и включают.
        ///
        /// Больше целей — дольше ожидание, а аварийный режим нужен за секунды.
        /// </summary>
        private sealed class Target
        {
            public string Host;
            public string Path;
            public string Url;
        }

        private static readonly Target[] Targets = new[]
        {
            new Target { Host = "example.com",     Path = "/", Url = "https://example.com/" },
            new Target { Host = "www.youtube.com", Path = "/", Url = "https://www.youtube.com/" }
        };

        // -------------------------------------------------------------- вход

        /// <summary>
        /// Взяли действие — вернуть true (и обязательно ответить). Не взяли —
        /// false, дальше разбирает общий switch активности.
        /// </summary>
        public static bool Handle(MainActivity owner, string action, JSONObject msg)
        {
            if (string.Equals(action, "emergency.run", StringComparison.Ordinal))
            {
                Start(owner);
                return true;
            }

            if (string.Equals(action, "emergency.restore", StringComparison.Ordinal))
            {
                StartRestore(owner);
                return true;
            }

            if (string.Equals(action, "emergency.state", StringComparison.Ordinal))
            {
                // Состояние читается из настроек и статического признака —
                // это мгновенно, поток здесь был бы лишним.
                EmitState(owner);
                return true;
            }

            return false;
        }

        // ------------------------------------------------------- запуск прогона

        private static void Start(MainActivity owner)
        {
            if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            {
                // Молча проигнорировать — значит оставить кнопку в «…».
                owner.EmitLog("EMERG: аварийный режим уже идёт — повторный запрос отклонён");
                EmitFailure(owner, "аварийный режим уже идёт — дождитесь ответа", "");
                return;
            }

            // Приведение к ThreadStart обязательно: без него анонимный делегат
            // неоднозначен между ThreadStart и ParameterizedThreadStart (CS0121).
            Thread thread = new Thread((ThreadStart)delegate { Run(owner); })
            {
                IsBackground = true,
                Name = "emergency"
            };

            try
            {
                thread.Start();
            }
            catch (Exception ex)
            {
                // Поток не поднялся — это тоже терминальный исход, а не тишина.
                Interlocked.Exchange(ref _running, 0);

                owner.EmitLog("EMERG: поток не запустился — " + ex.GetType().Name);
                EmitFailure(owner, "не удалось запустить аварийный режим: " + ex.Message, "");
            }
        }

        // ------------------------------------------------------------- прогон

        private static void Run(MainActivity owner)
        {
            Stopwatch watch = Stopwatch.StartNew();

            JSONArray checkedList = new JSONArray();
            int passed = 0;
            int total = Targets.Length;
            bool ok = false;

            string verdict;
            string advice = "";
            string problem = "";

            List<ProbeOutcome> viaBypass = new List<ProbeOutcome>();
            List<ProbeOutcome> direct = new List<ProbeOutcome>();

            try
            {
                // ---- 1. снимок прежних настроек
                owner.EmitLog("EMERG: " + Backup(owner));

                // ---- 2. техника аварийного режима
                ApplyEmergency(owner);

                // ---- 3. VPN тем же путём, что кнопка «VPN-режим»
                //
                // Если обход уже работал, техника в нём старая: настройки
                // читаются один раз при старте сервиса. Сменить на ходу нельзя —
                // это разорвало бы открытые соединения. Поэтому перезапуск, и
                // ждём, пока сервис действительно отпустит туннель.
                if (ZapretVpnService.IsRunning)
                {
                    owner.EmitLog("EMERG: перезапускаю VPN — техника применяется при старте");

                    RunOnUi(owner, delegate { owner.EmergencyVpnOff(); });

                    if (!WaitForRunning(false, VpnDownTimeoutMs))
                        owner.EmitLog("EMERG: прежний VPN не остановился за " +
                                      (VpnDownTimeoutMs / 1000) + " с — запускаю поверх");
                }

                RunOnUi(owner, delegate { owner.EmergencyVpnOn(); });

                if (!WaitForRunning(true, VpnUpTimeoutMs))
                {
                    string last = ZapretVpnService.LastStartProblem;

                    if (last != null && last.Length > 0)
                    {
                        problem = last;
                    }
                    else if (NeedsVpnConsent(owner))
                    {
                        // Разрешение спрашивается системным диалогом, и человек
                        // мог его не выдать. Это не «сломалось» — это «нажмите
                        // ещё раз и согласитесь», и сказать надо именно так.
                        problem = "система не выдала разрешение VPN: подтвердите запрос и нажмите кнопку ещё раз";
                    }
                    else
                    {
                        problem = "VPN не поднялся за " + (VpnUpTimeoutMs / 1000) +
                                  " с — причина в журнале выше";
                    }
                }
                else
                {
                    owner.EmitLog("EMERG: VPN поднялся за " + watch.ElapsedMilliseconds + " мс");
                }

                // ---- 4. проверка
                int port = problem.Length == 0 ? WaitBypassPort(2000) : 0;

                if (problem.Length == 0 && port <= 0)
                    problem = "обход поднялся, но его SOCKS5 не отвечает — трафик идёт мимо него";

                if (problem.Length == 0)
                {
                    foreach (Target target in Targets)
                    {
                        ProbeOutcome outcome = ThroughBypass(port, target, BypassTimeoutMs);

                        viaBypass.Add(outcome);
                        checkedList.Put(Describe(outcome));

                        if (outcome.Ok) passed++;

                        owner.EmitLog("EMERG: " + target.Host + " — " +
                                      (outcome.Ok
                                          ? "открылся за " + outcome.Ms + " мс"
                                          : "не открылся: " + outcome.Error));
                    }

                    // ---- 5. прямые пробы только для совета: без них нельзя
                    // отличить «блокируют по адресу» от «мешает техника».
                    if (passed < total)
                    {
                        ConnectivityProbe probe = new ConnectivityProbe();

                        foreach (Target target in Targets)
                        {
                            ProbeOutcome outcome = ThroughDirect(probe, target);

                            direct.Add(outcome);

                            owner.EmitLog("EMERG: напрямую " + target.Host + " — " +
                                          (outcome.Ok ? "открывается" : outcome.Error));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // Исключение внутри потока не должно уносить ответ с собой:
                // снаружи это выглядело бы как «нажал и ничего».
                problem = "аварийный режим упал: " + Describe(ex);
            }
            finally
            {
                Interlocked.Exchange(ref _running, 0);
            }

            watch.Stop();

            if (problem.Length > 0)
            {
                verdict = "аварийный режим не помог: обход не включился";
                advice = problem;
            }
            else if (passed == total)
            {
                ok = true;
                verdict = "обход работает: " + passed + " из " + total + " целей открылись";
            }
            else if (passed == 0)
            {
                verdict = "аварийный режим не помог: 0 из " + total + " целей";
                advice = BuildAdvice(viaBypass, direct, passed, total);
            }
            else
            {
                verdict = "аварийный режим помог частично: " + passed + " из " + total + " целей";
                advice = BuildAdvice(viaBypass, direct, passed, total);
            }

            try
            {
                JSONObject payload = new JSONObject();

                payload.Put("ok", ok);
                payload.Put("technique", EmergencyTechnique);
                payload.Put("vpn", ZapretVpnService.IsRunning);
                payload.Put("checked", checkedList);
                payload.Put("passed", passed);
                payload.Put("total", total);
                payload.Put("verdict", verdict);
                payload.Put("advice", advice);
                payload.Put("backup", HasBackup(owner));
                payload.Put("ms", (int)watch.ElapsedMilliseconds);

                // Тип ответа — `emergency.result` (контракт), поэтому имя
                // действия здесь без хвоста: `EmitResult` сам добавит ".result".
                owner.EmitResult("emergency", payload);

                owner.EmitLog("EMERG: " + verdict +
                              (advice.Length > 0 ? " · " + advice : "") +
                              " · " + watch.ElapsedMilliseconds + " мс");
            }
            catch
            {
                // Экран уже мог быть уничтожен (человек закрыл приложение).
                // Отправлять больше некуда, и падать здесь незачем.
            }
        }

        // ------------------------------------------------------ настройки

        /// <summary>
        /// Снять текущие настройки в `emergency_backup`.
        ///
        /// Уже существующий снимок НЕ перезаписываем: иначе второе нажатие
        /// «Включить аварийный режим» сохранило бы в качестве «как было» сам
        /// аварийный `fake8`, и «Вернуть как было» вернуло бы ровно то же
        /// самое — кнопка выглядела бы рабочей и ничего не меняла.
        /// </summary>
        private static string Backup(MainActivity owner)
        {
            try
            {
                global::Android.Content.ISharedPreferences prefs = Prefs(owner);

                string existing = prefs.GetString(BackupKey, "");

                if (existing != null && existing.Length > 0)
                    return "прежние настройки уже сохранены — оставляю их как «как было»";

                JSONObject backup = new JSONObject();

                backup.Put("technique", prefs.GetString("technique", ZapretVpnService.DefaultTechnique));
                backup.Put("zapret_preset", prefs.GetString("zapret_preset", ""));
                backup.Put("port", prefs.GetInt("port", 1080));
                backup.Put("delay", prefs.GetInt("delay", 0));
                backup.Put("block_quic", prefs.GetBoolean("block_quic", true));
                backup.Put("network_mode", prefs.GetString("network_mode", NetworkBinding.ModeAuto));

                using (global::Android.Content.ISharedPreferencesEditor editor = prefs.Edit())
                {
                    editor.PutString(BackupKey, backup.ToString());
                    editor.Apply();
                }

                return "прежние настройки сохранены: техника «" +
                       DesyncPreset.ById(backup.OptString("technique", "")).Name + "»" +
                       (backup.OptString("zapret_preset", "").Length > 0
                           ? ", профиль zapret " + backup.OptString("zapret_preset", "")
                           : "");
            }
            catch (Exception ex)
            {
                // Не сохранили — не повод не включать обход, но человек должен
                // знать, что вернуть «как было» не получится.
                return "не удалось сохранить прежние настройки: " + Describe(ex) +
                       " — вернуть их будет нечем";
            }
        }

        /// <summary>
        /// Есть ли снимок прежних настроек. От этого зависит, показывать ли
        /// «Вернуть как было»: кнопка, которая ничего не вернёт, — хуже её
        /// отсутствия.
        /// </summary>
        private static bool HasBackup(MainActivity owner)
        {
            try
            {
                string raw = Prefs(owner).GetString(BackupKey, "");

                return raw != null && raw.Length > 0;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Поставить технику аварийного режима и сбросить профиль zapret.
        ///
        /// Профиль сбрасывается потому, что техника и профиль
        /// взаимоисключающие: профиль важнее ручной техники (см. `ApplyTechnique`
        /// в активности), и оставленный профиль молча перекрыл бы `fake8` —
        /// снаружи это «кнопка нажата, а работает не то».
        /// </summary>
        private static void ApplyEmergency(MainActivity owner)
        {
            try
            {
                global::Android.Content.ISharedPreferences prefs = Prefs(owner);

                string previous = prefs.GetString("technique", "");
                string previousZapret = prefs.GetString("zapret_preset", "");

                using (global::Android.Content.ISharedPreferencesEditor editor = prefs.Edit())
                {
                    editor.PutString("technique", EmergencyTechnique);
                    editor.PutString("zapret_preset", "");
                    editor.Apply();
                }

                // Поля в памяти активности — второй источник правды: без этого
                // экран показывал бы прежнюю технику, а `settings.set` из
                // интерфейса записал бы её обратно.
                RunOnUi(owner, delegate { owner.EmergencyReloadSettings(); });

                owner.EmitLog("EMERG: техника «" + DesyncPreset.ById(EmergencyTechnique).Name +
                              "»" +
                              (previousZapret.Length > 0 ? ", профиль zapret сброшен" : "") +
                              (previous.Length > 0 && previous != EmergencyTechnique
                                  ? " (было «" + DesyncPreset.ById(previous).Name + "»)"
                                  : ""));
            }
            catch (Exception ex)
            {
                owner.EmitLog("EMERG: не удалось поставить технику — " + Describe(ex));
                throw;
            }
        }

        // ------------------------------------------------------ возврат

        private static void StartRestore(MainActivity owner)
        {
            if (Interlocked.CompareExchange(ref _restoring, 1, 0) != 0)
            {
                owner.EmitLog("EMERG: возврат настроек уже идёт — повторный запрос отклонён");
                EmitRestore(owner, false, "", "возврат настроек уже идёт");
                return;
            }

            Thread thread = new Thread((ThreadStart)delegate { RunRestore(owner); })
            {
                IsBackground = true,
                Name = "emergency-restore"
            };

            try
            {
                thread.Start();
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref _restoring, 0);

                owner.EmitLog("EMERG: поток возврата не запустился — " + ex.GetType().Name);
                EmitRestore(owner, false, "", "не удалось запустить возврат: " + ex.Message);
            }
        }

        private static void RunRestore(MainActivity owner)
        {
            bool ok = false;
            string technique = "";
            string note;

            try
            {
                global::Android.Content.ISharedPreferences prefs = Prefs(owner);

                string raw = prefs.GetString(BackupKey, "");

                if (raw == null || raw.Length == 0)
                {
                    note = "аварийный режим не включали — возвращать нечего";
                }
                else
                {
                    JSONObject backup = new JSONObject(raw);

                    technique = DesyncPreset.ById(
                        backup.OptString("technique", ZapretVpnService.DefaultTechnique)).Id;

                    using (global::Android.Content.ISharedPreferencesEditor editor = prefs.Edit())
                    {
                        editor.PutString("technique", technique);
                        editor.PutString("zapret_preset", backup.OptString("zapret_preset", ""));
                        editor.PutInt("port", backup.OptInt("port", 1080));
                        editor.PutInt("delay", backup.OptInt("delay", 0));
                        editor.PutBoolean("block_quic", backup.OptBoolean("block_quic", true));
                        editor.PutString("network_mode",
                            backup.OptString("network_mode", NetworkBinding.ModeAuto));

                        // Снимок одноразовый: после возврата он больше не
                        // описывает «как было», и повторное нажатие «вернуть»
                        // не должно откатывать настройки к устаревшим.
                        editor.Remove(BackupKey);
                        editor.Apply();
                    }

                    RunOnUi(owner, delegate { owner.EmergencyReloadSettings(); });

                    ok = true;

                    note = "вернул технику «" + DesyncPreset.ById(technique).Name + "»" +
                           (ZapretVpnService.IsRunning
                               ? " · перезапустите VPN, чтобы она применилась"
                               : "");
                }
            }
            catch (Exception ex)
            {
                note = "возврат не удался: " + Describe(ex);
            }
            finally
            {
                Interlocked.Exchange(ref _restoring, 0);
            }

            try
            {
                owner.EmitLog("EMERG: " + note);
            }
            catch
            {
            }

            EmitRestore(owner, ok, technique, note);
        }

        // ------------------------------------------------------ состояние

        private static void EmitState(MainActivity owner)
        {
            try
            {
                global::Android.Content.ISharedPreferences prefs = Prefs(owner);

                string raw = prefs.GetString(BackupKey, "");
                bool available = raw != null && raw.Length > 0;

                JSONObject payload = new JSONObject();

                payload.Put("ok", true);
                payload.Put("available", available);
                payload.Put("technique", prefs.GetString("technique", ZapretVpnService.DefaultTechnique));
                payload.Put("vpn", ZapretVpnService.IsRunning);
                payload.Put("note", available
                    ? "аварийный режим включали — «Вернуть как было» вернёт прежнюю технику"
                    : "");

                owner.EmitResult("emergency.state", payload);
            }
            catch (Exception ex)
            {
                owner.EmitLog("EMERG: состояние не прочиталось — " + Describe(ex));

                try
                {
                    JSONObject payload = new JSONObject();

                    payload.Put("ok", false);
                    payload.Put("available", false);
                    payload.Put("technique", "");
                    payload.Put("vpn", ZapretVpnService.IsRunning);
                    payload.Put("note", "состояние не прочиталось: " + Describe(ex));

                    owner.EmitResult("emergency.state", payload);
                }
                catch
                {
                }
            }
        }

        // --------------------------------------------------------- проверка

        /// <summary>Итог одной проверки — то, что уйдёт в `checked`.</summary>
        private sealed class ProbeOutcome
        {
            public string Host = "";
            public bool Ok;
            public int Ms;
            public int Status;

            /// <summary>Вердикт по HTTP-ответу: 451 и чужие редиректы — не успех.</summary>
            public HttpVerdict Verdict = HttpVerdict.Ok;

            /// <summary>Причина отказа словами. Пустая у успеха.</summary>
            public string Error = "";
        }

        private static JSONObject Describe(ProbeOutcome outcome)
        {
            JSONObject item = new JSONObject();

            item.Put("host", outcome.Host);
            item.Put("ok", outcome.Ok);
            item.Put("ms", outcome.Ms);
            item.Put("status", outcome.Status);
            item.Put("error", outcome.Error);

            return item;
        }

        /// <summary>
        /// Проба через SOCKS5 обхода — тот же путь, которым идёт трафик
        /// телефона. TLS с проверкой сертификата: «прошло» иначе означало бы
        /// «нам ответил кто угодно», включая заглушку провайдера.
        /// </summary>
        private static ProbeOutcome ThroughBypass(int proxyPort, Target target, int timeoutMs)
        {
            ProbeOutcome outcome = new ProbeOutcome();
            outcome.Host = target.Host;

            Stopwatch watch = Stopwatch.StartNew();

            TcpClient client = null;
            Stream stream = null;

            try
            {
                string error;

                // По имени, а не по адресу: резолвит прокси, своим DoH. На
                // телефоне системный DNS отдаёт подлоги, и прямой резолв увёл
                // бы проверку в чёрную дыру.
                client = Socks5Client.Connect("127.0.0.1", proxyPort,
                                              target.Host, 443, timeoutMs, out error);

                if (client == null)
                {
                    outcome.Error = error != null && error.Length > 0 ? error : "обход не соединил";
                    outcome.Ms = (int)watch.ElapsedMilliseconds;
                    return outcome;
                }

                client.ReceiveTimeout = timeoutMs;
                client.SendTimeout = timeoutMs;

                stream = client.GetStream();

                SslStream ssl = new SslStream(stream, false);
                ssl.AuthenticateAsClient(target.Host);
                stream = ssl;

                string request =
                    "GET " + target.Path + " HTTP/1.1\r\n" +
                    "Host: " + target.Host + "\r\n" +
                    "User-Agent: AutoZapret-emergency/1.0 (Android)\r\n" +
                    "Accept: */*\r\n" +
                    "Accept-Encoding: identity\r\n" +
                    "Connection: close\r\n\r\n";

                byte[] head = Encoding.ASCII.GetBytes(request);

                stream.Write(head, 0, head.Length);
                stream.Flush();

                MemoryStream got = new MemoryStream();
                byte[] buffer = new byte[2048];
                int split = -1;

                while (split < 0)
                {
                    int left = timeoutMs - (int)watch.ElapsedMilliseconds;

                    if (left <= 0)
                    {
                        outcome.Error = "ответ не начался за " + (timeoutMs / 1000) + " с";
                        outcome.Ms = (int)watch.ElapsedMilliseconds;
                        return outcome;
                    }

                    if (stream.CanTimeout) stream.ReadTimeout = Math.Max(1, left);

                    int n;

                    try
                    {
                        n = stream.Read(buffer, 0, buffer.Length);
                    }
                    catch (IOException)
                    {
                        outcome.Error = "ответ не пришёл (таймаут или сброс)";
                        outcome.Ms = (int)watch.ElapsedMilliseconds;
                        return outcome;
                    }

                    if (n <= 0)
                    {
                        outcome.Error = "соединение закрыто до ответа";
                        outcome.Ms = (int)watch.ElapsedMilliseconds;
                        return outcome;
                    }

                    got.Write(buffer, 0, n);

                    if (got.Length > MaxHeaderBytes)
                    {
                        outcome.Error = "заголовки ответа длиннее " + (MaxHeaderBytes / 1024) + " КБ";
                        outcome.Ms = (int)watch.ElapsedMilliseconds;
                        return outcome;
                    }

                    split = HeaderEnd(got.ToArray());
                }

                byte[] all = got.ToArray();
                string header = Encoding.ASCII.GetString(all, 0, split + 4);

                int status = StatusOf(header);
                string location = HeaderValue(header, "location");

                outcome.Status = status;
                outcome.Verdict = ConnectivityProbe.JudgeHttp(status, location, target.Host);
                outcome.Ok = outcome.Verdict == HttpVerdict.Ok;
                outcome.Ms = (int)watch.ElapsedMilliseconds;

                if (!outcome.Ok)
                {
                    if (outcome.Verdict == HttpVerdict.Blocked)
                        outcome.Error = "HTTP " + status + " — доступ закрыт по требованию закона";
                    else if (outcome.Verdict == HttpVerdict.RedirectSuspect)
                        outcome.Error = "HTTP " + status + " — уводит на чужой адрес (" + location + ")";
                    else
                        outcome.Error = "HTTP " + status;
                }

                return outcome;
            }
            catch (Exception ex)
            {
                outcome.Error = Describe(ex);
                outcome.Ms = (int)watch.ElapsedMilliseconds;

                return outcome;
            }
            finally
            {
                try { if (stream != null) stream.Dispose(); } catch { }
                try { if (client != null) client.Close(); } catch { }
            }
        }

        /// <summary>
        /// Прямая проба — тот же `ConnectivityProbe.CheckOne`, что у диагностики.
        /// Она НЕ показывает работу обхода (приложение исключено из туннеля) и
        /// нужна ровно для одного: понять, что мешает — сеть или техника.
        /// </summary>
        private static ProbeOutcome ThroughDirect(ConnectivityProbe probe, Target target)
        {
            ProbeOutcome outcome = new ProbeOutcome();
            outcome.Host = target.Host;

            try
            {
                ProbeResult result = probe.CheckOne(
                    new ProbeTarget(target.Host, target.Url, false), DirectTimeoutSec);

                outcome.Ok = result.Ok;
                outcome.Ms = result.ElapsedMs;
                outcome.Status = result.Status;

                if (!result.Ok)
                {
                    outcome.Error = result.Truncated
                        ? "ответ обрезан"
                        : (result.Error != null && result.Error.Length > 0
                            ? result.Error
                            : "нет ответа");
                }
            }
            catch (Exception ex)
            {
                outcome.Error = Describe(ex);
            }

            return outcome;
        }

        /// <summary>
        /// Совет, когда не всё открылось. Называет МЕХАНИЗМ, а не «попробуйте
        /// ещё раз»: у каждой причины своё лечение, и путать их — значит гонять
        /// человека по кругу.
        /// </summary>
        private static string BuildAdvice(List<ProbeOutcome> viaBypass, List<ProbeOutcome> direct,
                                          int passed, int total)
        {
            // 451 и редирект на чужой домен не лечатся ни одной desync-техникой:
            // это ответ провайдера, а не фильтр по рукопожатию.
            foreach (ProbeOutcome outcome in viaBypass)
            {
                if (outcome.Verdict == HttpVerdict.Blocked)
                    return "провайдер отдаёт заглушку «заблокировано по закону» (HTTP 451) — " +
                           "обходом это не лечится, нужен туннель или прокси";

                if (outcome.Verdict == HttpVerdict.RedirectSuspect)
                    return "провайдер подменяет ответ и уводит на свою страницу — " +
                           "нужен туннель или прокси";
            }

            bool directOpens = false;
            bool directSilent = false;

            foreach (ProbeOutcome outcome in direct)
            {
                if (outcome.Ok) directOpens = true;
                else if (outcome.Status == 0) directSilent = true;
            }

            if (passed == 0)
            {
                // Напрямую открывается, а через обход нет — виновата техника,
                // а не сеть. Это редкий, но самый обидный случай: человек
                // включил обход и получил хуже, чем без него.
                if (directOpens)
                    return "напрямую эти сайты открываются, а через обход нет — мешает сама техника: " +
                           "выберите «Без обхода» или другую технику";

                if (directSilent)
                    return "сеть блокирует по адресу — нужен туннель или другой провайдер";

                return "ни одна цель не открылась ни через обход, ни напрямую — " +
                       "похоже, интернета нет вовсе: проверьте Wi-Fi или мобильные данные";
            }

            List<string> names = new List<string>();

            foreach (ProbeOutcome outcome in viaBypass)
                if (!outcome.Ok) names.Add(outcome.Host);

            return "часть сайтов не открылась (" + string.Join(", ", names.ToArray()) + ") — " +
                   "техника помогает не везде: попробуйте VPN-режим или другую технику";
        }

        // ---------------------------------------------------------- разбор HTTP

        /// <summary>Позиция CRLFCRLF — конец заголовков. -1, если ещё не пришёл.</summary>
        private static int HeaderEnd(byte[] data)
        {
            for (int i = 0; i + 3 < data.Length; i++)
            {
                if (data[i] == 13 && data[i + 1] == 10 && data[i + 2] == 13 && data[i + 3] == 10)
                    return i;
            }

            return -1;
        }

        /// <summary>Код ответа из первой строки. 0 — строку не разобрать.</summary>
        private static int StatusOf(string header)
        {
            int space = header.IndexOf(' ');

            if (space < 0) return 0;

            int code = 0;
            int digits = 0;

            for (int i = space + 1; i < header.Length && digits < 3; i++)
            {
                if (header[i] < '0' || header[i] > '9') break;

                code = code * 10 + (header[i] - '0');
                digits++;
            }

            return digits == 3 ? code : 0;
        }

        /// <summary>Значение заголовка (без учёта регистра имени). Пустая строка — нет такого.</summary>
        private static string HeaderValue(string header, string name)
        {
            string[] lines = header.Split('\n');

            for (int i = 1; i < lines.Length; i++)
            {
                string line = lines[i].TrimEnd('\r');

                int colon = line.IndexOf(':');

                if (colon <= 0) continue;

                if (!string.Equals(line.Substring(0, colon).Trim(), name,
                                   StringComparison.OrdinalIgnoreCase))
                    continue;

                return line.Substring(colon + 1).Trim();
            }

            return "";
        }

        // ------------------------------------------------------- вспомогательное

        private static global::Android.Content.ISharedPreferences Prefs(MainActivity owner)
        {
            return owner.GetSharedPreferences(PrefsName,
                                              global::Android.Content.FileCreationMode.Private);
        }

        /// <summary>
        /// Выполнить на UI-потоке: разрешение VPN спрашивается диалогом
        /// (`StartActivityForResult`), а из фонового потока его не показать.
        /// </summary>
        private static void RunOnUi(MainActivity owner, Action action)
        {
            owner.RunOnUiThread(action);
        }

        /// <summary>
        /// Ждать нужного состояния VPN. Опрос, а не `Thread.Sleep(5 c)`: туннель
        /// обычно поднимается за секунду, и ждать фиксированное время — это
        /// «кнопка думает ни о чём».
        /// </summary>
        private static bool WaitForRunning(bool want, int timeoutMs)
        {
            Stopwatch watch = Stopwatch.StartNew();

            while (watch.ElapsedMilliseconds < timeoutMs)
            {
                if (ZapretVpnService.IsRunning == want) return true;

                Thread.Sleep(150);
            }

            return ZapretVpnService.IsRunning == want;
        }

        /// <summary>
        /// Нужно ли ещё согласие системы на VPN. `VpnService.Prepare` возвращает
        /// intent, когда разрешения нет — значит диалог либо висит на экране,
        /// либо человек его закрыл, и повторять запуск бессмысленно, пока он не
        /// согласится.
        /// </summary>
        private static bool NeedsVpnConsent(MainActivity owner)
        {
            try
            {
                return global::Android.Net.VpnService.Prepare(owner) != null;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Порт SOCKS5 живого обхода или 0.
        ///
        /// Берём у работающего прокси, а не из настроек: `ActualPort` — это то,
        /// что реально слушает. Запасной путь через настройки нужен на случай
        /// гонки: `IsRunning` уже true, а статическая ссылка на прокси ещё не
        /// присвоена (в сервисе это две соседние строки).
        /// </summary>
        private static int WaitBypassPort(int timeoutMs)
        {
            Stopwatch watch = Stopwatch.StartNew();

            while (watch.ElapsedMilliseconds < timeoutMs)
            {
                Socks5Proxy bypass = ZapretVpnService.Running;

                if (bypass != null && bypass.IsRunning && bypass.ActualPort > 0)
                    return bypass.ActualPort;

                Thread.Sleep(100);
            }

            return 0;
        }

        /// <summary>
        /// Причина отказа словами. Имя класса исключения человеку ничего не
        /// говорит: «AuthenticationException» не отвечает на вопрос, ждать,
        /// менять технику или звонить провайдеру.
        /// </summary>
        private static string Describe(Exception ex)
        {
            if (ex == null) return "неизвестная ошибка";

            if (ex is System.Security.Authentication.AuthenticationException)
                return "рукопожатие TLS не прошло (обрыв или подмена сертификата)";

            SocketException se = ex as SocketException;

            if (se == null && ex.InnerException != null)
                se = ex.InnerException as SocketException;

            if (se != null)
            {
                switch (se.SocketErrorCode)
                {
                    case SocketError.TimedOut:
                        return "таймаут: ответа нет";

                    case SocketError.ConnectionRefused:
                        return "соединение отклонено";

                    case SocketError.ConnectionReset:
                        return "соединение сброшено";

                    case SocketError.NetworkUnreachable:
                    case SocketError.HostUnreachable:
                        return "сеть недоступна";
                }
            }

            return ex.GetType().Name + ": " + ex.Message;
        }

        // ---------------------------------------------------------- отказы

        private static void EmitFailure(MainActivity owner, string verdict, string advice)
        {
            try
            {
                JSONObject payload = new JSONObject();

                payload.Put("ok", false);
                payload.Put("technique", EmergencyTechnique);
                payload.Put("vpn", ZapretVpnService.IsRunning);
                payload.Put("checked", new JSONArray());
                payload.Put("passed", 0);
                payload.Put("total", Targets.Length);
                payload.Put("verdict", verdict);
                payload.Put("advice", advice);
                payload.Put("backup", HasBackup(owner));

                owner.EmitResult("emergency", payload);
            }
            catch
            {
            }
        }

        private static void EmitRestore(MainActivity owner, bool ok, string technique, string note)
        {
            try
            {
                JSONObject payload = new JSONObject();

                payload.Put("ok", ok);
                payload.Put("technique", technique ?? "");
                payload.Put("note", note ?? "");

                owner.EmitResult("emergency.restore", payload);
            }
            catch
            {
            }
        }
    }
}
