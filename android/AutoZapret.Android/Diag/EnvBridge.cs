using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using Android.App;
using Android.Content;
using Android.Net;
using Android.OS;
using AutoZapret.Android.Engine;
using AutoZapret.Proxy;
using Org.Json;

namespace AutoZapret.Android.Diag
{
    /// <summary>
    /// Проверки окружения Android и мелкие действия — обработчики `env.*` и
    /// `logs.*`, `secret.regenerate`.
    ///
    /// ПОЧЕМУ ОТДЕЛЬНЫЙ ФАЙЛ
    ///   `diag.deep`/`diag.tcp16`/`diag.dns` отвечают «что с сетью». Здесь —
    ///   ответ на другой, самый частый вопрос: «вчера работало, сегодня нет».
    ///   Обычно виноват не обход, а среда: система выгрузила сервис, отозвала
    ///   разрешение на уведомления или согласие VPN, включился чужой VPN, а
    ///   под рукой не оказалось именно того варианта `libciadpi.so`. Всё это
    ///   проверяется ФАКТОМ — вызовом системных API, чтением ELF-заголовка, —
    ///   а не догадкой.
    ///
    /// ПРАВИЛО: взяли действие — обязаны отправить терминальное сообщение
    /// (`owner.EmitResult`). Иначе кнопка останется в «…» навсегда.
    ///
    /// БЕЗОПАСНОСТЬ: секрет Telegram-прокси НЕ выводится ни в журнал, ни в
    /// результат, ни в интерфейс. Здесь он только перезаписывается.
    /// </summary>
    internal static class EnvBridge
    {
        /// <summary>Защита от двойного запуска проверки окружения.</summary>
        private static int _checking;

        /// <summary>
        /// Приватные поля `TgProxyHost`, к которым нужен доступ для смены
        /// секрета. Файл TgProxyHost.cs по условию задачи не трогаем, а
        /// публичного «сменить секрет» у него нет — поэтому работаем через
        /// отражение. Поля кэшируем: `typeof(...).GetField` на каждом вызове
        /// дороже, чем нужно для одного нажатия.
        /// </summary>
        private static readonly FieldInfo SecretField =
            typeof(TgProxyHost).GetField("_secret", BindingFlags.NonPublic | BindingFlags.Static);

        private static readonly FieldInfo ServerField =
            typeof(TgProxyHost).GetField("_server", BindingFlags.NonPublic | BindingFlags.Static);

        /// <summary>
        /// Взяли действие — обязаны отправить результат. Не взяли — вернуть false.
        /// </summary>
        public static bool Handle(MainActivity owner, string action, JSONObject msg)
        {
            if (owner == null) return false;

            switch (action)
            {
                case "env.check":
                    return StartEnvCheck(owner, action);

                // Кнопка «исправить» у пункта проверки: открыть нужный экран
                // настроек. Настройки меняет человек, а не программа.
                case "env.fix":
                    return Fix(owner, msg);

                case "logs.get":
                    return LogsGet(owner, action);

                case "logs.clear":
                    return LogsClear(owner, action);

                case "secret.regenerate":
                    return RegenerateSecret(owner, action);

                default:
                    return false;
            }
        }

        // ------------------------------------------------------- проверка среды

        private static bool StartEnvCheck(MainActivity owner, string action)
        {
            if (Interlocked.CompareExchange(ref _checking, 1, 0) != 0)
            {
                // Второй запрос при живом прогоне. Молчать нельзя: кнопка
                // осталась бы в «…». Отвечаем честно и сразу.
                owner.EmitLog("ENV: проверка уже идёт — повторный запрос отклонён");

                JSONObject busy = new JSONObject();
                busy.Put("ok", false);
                busy.Put("error", "проверка уже идёт");
                busy.Put("items", new JSONArray());

                owner.EmitResult(action, busy);
                return true;
            }

            // Один пункт читает ELF с диска — это I/O, в UI-потоке ему не место.
            // Приведение к ThreadStart обязательно, иначе делегат неоднозначен
            // между ThreadStart и ParameterizedThreadStart (CS0121).
            Thread thread = new Thread((ThreadStart)delegate { RunEnvCheck(owner, action); })
            {
                IsBackground = true,
                Name = "env-check"
            };

            try
            {
                thread.Start();
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref _checking, 0);
                owner.EmitLog("ENV: поток не запустился — " + ex.GetType().Name);
                Fail(owner, action, "не удалось запустить проверку: " + ex.Message);
            }

            return true;
        }

        private static void RunEnvCheck(MainActivity owner, string action)
        {
            string error = null;
            JSONArray items = new JSONArray();

            try
            {
                items.Put(BatteryItem(owner));
                items.Put(NotificationsItem(owner));
                items.Put(VpnConsentItem(owner));
                items.Put(EngineItem(owner));
                items.Put(ForeignVpnItem(owner));
                items.Put(AbiItem(owner));
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
            }
            finally
            {
                Interlocked.Exchange(ref _checking, 0);
            }

            // Итог печатаем в журнал: по нему видно результат и в архиве
            // поддержки, и в logcat — без экрана.
            int bad = 0;

            try
            {
                for (int i = 0; i < items.Length(); i++)
                    if (!items.GetJSONObject(i).OptBoolean("ok", false)) bad++;

                owner.EmitLog("ENV: проверок " + items.Length() + ", проблем " + bad +
                              (error != null ? " · ошибка: " + error : ""));
            }
            catch { }

            try
            {
                JSONObject payload = new JSONObject();
                payload.Put("ok", error == null);
                if (error != null) payload.Put("error", error);
                payload.Put("items", items);

                owner.EmitResult(action, payload);
            }
            catch
            {
                // Экран мог быть уничтожен — падать здесь незачем.
            }
        }

        /// <summary>
        /// Пункт «оптимизация батареи». Факт: `IsIgnoringBatteryOptimizations`.
        /// Если приложение НЕ в белом списке, система вправе выгрузить
        /// foreground-сервис, и «утром обход выключен» — ровно этот случай.
        /// </summary>
        private static JSONObject BatteryItem(MainActivity owner)
        {
            bool ignoring = false;
            string extra = "";

            try
            {
                PowerManager power = (PowerManager)owner.GetSystemService(Context.PowerService);

                if (power != null)
                    ignoring = power.IsIgnoringBatteryOptimizations(owner.PackageName);
                else
                    extra = " (нет доступа к PowerManager)";
            }
            catch (Exception ex)
            {
                extra = " (" + ex.GetType().Name + ")";
            }

            JSONObject item = NewItem("battery", ignoring, "Оптимизация батареи",
                ignoring ? "приложению разрешено работать в фоне"
                         : "приложение может быть выгружено системой" + extra);

            if (!ignoring) item.Put("fix", "Открыть настройки");

            return item;
        }

        /// <summary>
        /// Пункт «уведомления». Без разрешения POST_NOTIFICATIONS (Android 13+)
        /// система ставит importance=NONE, и уведомление сервиса не показывается
        /// вместе с кнопкой «Выключить».
        /// </summary>
        private static JSONObject NotificationsItem(MainActivity owner)
        {
            bool ok;
            string detail;

            if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu)
            {
                ok = owner.CheckSelfPermission("android.permission.POST_NOTIFICATIONS") ==
                     global::Android.Content.PM.Permission.Granted;

                detail = ok ? "разрешены" : "запрещены — в шторке не будет кнопки «Выключить»";
            }
            else
            {
                // До Android 13 разрешение выдаётся при установке; фактическое
                // состояние спрашиваем у NotificationManager.
                NotificationManager manager =
                    (NotificationManager)owner.GetSystemService(Context.NotificationService);

                ok = manager == null || manager.AreNotificationsEnabled();
                detail = ok ? "разрешены" : "запрещены";
            }

            JSONObject item = NewItem("notifications", ok, "Уведомления", detail);

            if (!ok) item.Put("fix", "Открыть настройки");

            return item;
        }

        /// <summary>
        /// Пункт «согласие на VPN». Факт: `VpnService.Prepare == null` значит
        /// согласие уже выдано. `Prepare` не показывает диалог, он только
        /// возвращает intent (или null) — поэтому звать его безопасно и из
        /// фонового потока.
        /// </summary>
        private static JSONObject VpnConsentItem(MainActivity owner)
        {
            bool ok = false;
            string detail = "не выдано — VPN не включится";

            try
            {
                ok = VpnService.Prepare(owner) == null;
                if (ok) detail = "выдано";
            }
            catch (Exception ex)
            {
                detail = "не удалось проверить (" + ex.GetType().Name + ")";
            }

            JSONObject item = NewItem("vpn-consent", ok, "Согласие на VPN", detail);

            if (!ok) item.Put("fix", "Выдать разрешение");

            return item;
        }

        /// <summary>
        /// Пункт «движок». Факт: файл `libciadpi.so` в каталоге нативных
        /// библиотек, его размер и архитектура из ELF-заголовка (e_machine).
        /// «Движок есть» и «движок не той архитектуры» — разные поломки, и
        /// по имени файла их не различить.
        /// </summary>
        private static JSONObject EngineItem(MainActivity owner)
        {
            string dir = "";
            string path = "";
            bool exists = false;
            long size = 0;
            string arch = "?";

            try
            {
                dir = owner.ApplicationInfo.NativeLibraryDir;
                path = Path.Combine(dir ?? "", "libciadpi.so");
                exists = File.Exists(path);

                if (exists)
                {
                    size = new FileInfo(path).Length;
                    arch = ElfMachine(path);
                }
            }
            catch (Exception ex)
            {
                return NewItem("engine", false, "Движок ciadpi", "не удалось прочитать: " + ex.GetType().Name);
            }

            string detail = exists
                ? "libciadpi.so " + size + " Б, " + arch
                : "не найден в " + (dir ?? "?");

            return NewItem("engine", exists, "Движок ciadpi", detail);
        }

        /// <summary>
        /// Пункт «чужие VPN». Факт: перечисляем сети и считаем те, что с
        /// транспортом VPN. Если VPN-сеть есть, а наш сервис НЕ запущен —
        /// значит активен чужой VPN (Android держит активным только один, он и
        /// не даёт подняться нашему). Если надёжно посчитать нельзя — честно
        /// говорим «проверить нельзя», а не выдаём догадку за факт.
        /// </summary>
        private static JSONObject ForeignVpnItem(MainActivity owner)
        {
            bool foreign = false;
            string detail = "не найдены";

            try
            {
                ConnectivityManager manager =
                    (ConnectivityManager)owner.GetSystemService(Context.ConnectivityService);

                if (manager == null)
                {
                    detail = "проверить нельзя";
                }
                else
                {
                    int vpnCount = 0;

                    // GetAllNetworks помечен obsolete в новых API, но продолжает
                    // работать и остаётся единственным способом увидеть сети,
                    // которые не являются активными для нас. Глушим именно это
                    // предупреждение, а не все.
#pragma warning disable 0618, CA1422
                    Network[] networks = manager.GetAllNetworks();
#pragma warning restore 0618, CA1422

                    if (networks != null)
                    {
                        foreach (Network network in networks)
                        {
                            NetworkCapabilities caps = manager.GetNetworkCapabilities(network);

                            if (caps != null && caps.HasTransport(TransportType.Vpn)) vpnCount++;
                        }
                    }

                    bool ours = ZapretVpnService.IsRunning;

                    if (vpnCount > 1)
                    {
                        foreign = true;
                        detail = "активно несколько VPN";
                    }
                    else if (vpnCount == 1)
                    {
                        if (ours) detail = "наш VPN";
                        else
                        {
                            foreign = true;
                            detail = "активен другой VPN — он мешает нашему";
                        }
                    }
                    else
                    {
                        detail = "не найдены";
                    }
                }
            }
            catch (Exception ex)
            {
                detail = "проверить нельзя (" + ex.GetType().Name + ")";
            }

            JSONObject item = NewItem("foreign-vpn", !foreign, "Другие VPN", detail);

            if (foreign) item.Put("fix", "Открыть настройки VPN");

            return item;
        }

        /// <summary>Пункт «архитектура»: какую ABI собрал .NET и видит система.</summary>
        private static JSONObject AbiItem(MainActivity owner)
        {
            string abi = "?";

            try
            {
                IList<string> abis = Build.SupportedAbis;

                if (abis != null && abis.Count > 0) abi = abis[0];
            }
            catch { }

            return NewItem("abi", abi != "?", "Архитектура", abi);
        }

        /// <summary>
        /// Определить архитектуру ELF по заголовку.
        ///
        /// `e_machine` лежит по смещению 18, но порядок байт зависит от
        /// `EI_DATA` (смещение 5): 1 — little-endian, 2 — big-endian. Читаем
        /// оба, иначе на редком big-endian устройстве получим не то число.
        /// </summary>
        private static string ElfMachine(string path)
        {
            using (FileStream stream = File.OpenRead(path))
            {
                byte[] header = new byte[20];
                int read = 0;

                while (read < header.Length)
                {
                    int n = stream.Read(header, read, header.Length - read);

                    if (n <= 0) return "файл короче ELF-заголовка";

                    read += n;
                }

                if (header[0] != 0x7F || header[1] != (byte)'E' ||
                    header[2] != (byte)'L' || header[3] != (byte)'F')
                {
                    return "не ELF";
                }

                int machine = header[5] == 2
                    ? (header[18] << 8) | header[19]   // big-endian
                    : header[18] | (header[19] << 8);  // little-endian

                switch (machine)
                {
                    case 183: return "arm64-v8a";     // EM_AARCH64
                    case 40: return "armeabi-v7a";    // EM_ARM
                    case 62: return "x86_64";         // EM_X86_64
                    case 3: return "x86";             // EM_386
                    default: return "ELF e_machine=" + machine;
                }
            }
        }

        private static JSONObject NewItem(string id, bool ok, string title, string detail)
        {
            JSONObject item = new JSONObject();
            item.Put("id", id);
            item.Put("ok", ok);
            item.Put("title", title);
            item.Put("detail", detail ?? "");

            return item;
        }

        // ------------------------------------------------------------- исправить

        /// <summary>
        /// Открыть системный экран, где человек сам исправит пункт. Программа
        /// настройки НЕ меняет: телефон живого человека настраивает он сам.
        /// </summary>
        private static bool Fix(MainActivity owner, JSONObject msg)
        {
            string id = msg != null ? msg.OptString("id", "") : "";
            string error = null;

            try
            {
                switch (id)
                {
                    case "battery":
                        OpenSettings(owner,
                            global::Android.Provider.Settings.ActionIgnoreBatteryOptimizationSettings);
                        break;

                    case "notifications":
                        {
                            Intent intent = new Intent(
                                global::Android.Provider.Settings.ActionAppNotificationSettings);

                            intent.PutExtra(
                                global::Android.Provider.Settings.ExtraAppPackage, owner.PackageName);

                            intent.AddFlags(ActivityFlags.NewTask);
                            owner.StartActivity(intent);
                            break;
                        }

                    case "vpn-consent":
                        // Согласие выдаётся только системным диалогом из
                        // активности; EnvBridge просит саму активность.
                        owner.RequestVpnConsent();
                        break;

                    case "foreign-vpn":
                        OpenSettings(owner, global::Android.Provider.Settings.ActionVpnSettings);
                        break;

                    default:
                        error = "для этой проверки нет действия";
                        break;
                }
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
            }

            owner.EmitLog("ENV: исправить " + (id.Length > 0 ? id : "?") +
                          (error == null ? " — открыл настройки" : " — не удалось: " + error));

            JSONObject payload = new JSONObject();
            payload.Put("ok", error == null);
            payload.Put("id", id);
            if (error != null) payload.Put("error", error);

            owner.EmitResult("env.fix", payload);
            return true;
        }

        private static void OpenSettings(MainActivity owner, string action)
        {
            Intent intent = new Intent(action);
            intent.AddFlags(ActivityFlags.NewTask);
            owner.StartActivity(intent);
        }

        // --------------------------------------------------------------- журнал

        /// <summary>
        /// Отдать содержимое кольцевого буфера.
        ///
        /// Найдено аудитом: `AppLog.Snapshot()` есть, но используется только
        /// в архиве поддержки, а в интерфейс попадают лишь строки, пришедшие
        /// ПОСЛЕ открытия экрана. После поворота экрана журнал в UI пуст, хотя
        /// записи в памяти есть — эта кнопка их и достаёт.
        /// </summary>
        private static bool LogsGet(MainActivity owner, string action)
        {
            const int Max = 500;

            List<string> lines = AppLog.Snapshot(Max);
            JSONArray array = new JSONArray();

            foreach (string line in lines) array.Put(line);

            JSONObject payload = new JSONObject();
            payload.Put("ok", true);
            payload.Put("lines", array);
            payload.Put("count", lines.Count);

            owner.EmitLog("LOG: отдал из памяти " + lines.Count + " строк");
            owner.EmitResult(action, payload);

            return true;
        }

        private static bool LogsClear(MainActivity owner, string action)
        {
            AppLog.Clear();

            // Строку в logcat пишем напрямую, а не через EmitLog: EmitLog
            // (`PushLog`) снова добавил бы запись в только что очищенный
            // кольцевой буфер. Экран чистит JS по сообщению logs.clear.result.
            global::Android.Util.Log.Info("AutoZapret", "LOG: журнал очищен");

            JSONObject payload = new JSONObject();
            payload.Put("ok", true);
            payload.Put("count", 0);

            owner.EmitResult(action, payload);
            return true;
        }

        // ------------------------------------------------------- секрет прокси

        /// <summary>
        /// Новый секрет Telegram-прокси.
        ///
        /// `TgProxyHost.EnsureSecret` создаёт секрет один раз и больше никогда:
        /// если ссылка утекла, сменить её было нельзя. Здесь генерируем 16
        /// случайных байт, пишем в настройки и ПЕРЕДАЁМ работающему прокси
        /// сразу — без перезапуска. Сам `TgProxyServer` читает секрет на КАЖДОМ
        /// соединении (`lock(_gate) secret = _secret`) и умеет `UpdateSecret`
        /// на ходу, как на десктопе; поэтому старые сессии не рвутся, а новые
        /// идут уже с новым секретом.
        ///
        /// Секрет НЕ печатаем: ни в журнал, ни в ответ.
        /// </summary>
        private static bool RegenerateSecret(MainActivity owner, string action)
        {
            string error = null;
            int port = 0;
            string note = "";
            bool live = false;

            try
            {
                byte[] raw = new byte[16];

                using (System.Security.Cryptography.RandomNumberGenerator rng =
                       System.Security.Cryptography.RandomNumberGenerator.Create())
                {
                    rng.GetBytes(raw);
                }

                StringBuilder hex = new StringBuilder(32);
                foreach (byte b in raw) hex.Append(b.ToString("x2"));

                string fresh = hex.ToString();

                // 1) В настройки — секрет переживает перезапуск процесса.
                ISharedPreferences prefs =
                    owner.GetSharedPreferences("autozapret", FileCreationMode.Private);

                using (ISharedPreferencesEditor editor = prefs.Edit())
                {
                    editor.PutString("tg_proxy_secret", fresh);
                    editor.Apply();
                }

                // 2) Работающий прокси подхватывает новый секрет на ходу.
                object server = ServerField != null ? ServerField.GetValue(null) : null;

                if (server is TgProxyServer)
                {
                    TgProxyServer liveServer = (TgProxyServer)server;

                    if (liveServer.IsRunning)
                    {
                        string updateError = liveServer.UpdateSecret(fresh);

                        if (updateError != null) throw new Exception(updateError);

                        live = true;
                    }
                }

                // 3) Кэш в самом TgProxyHost (его отдают BuildLink/EnsureSecret).
                if (SecretField != null) SecretField.SetValue(null, fresh);

                port = TgProxyHost.Port;
                if (port <= 0) port = TgProxyHost.DefaultPort;

                note = live
                    ? "секрет сменён на ходу — старые ссылки в Telegram больше не работают"
                    : "секрет сменён; включите прокси, чтобы получить новую ссылку";
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
            }

            owner.EmitLog("SECRET: " + (error == null
                ? "новый секрет выдан, порт " + port
                : "не удалось — " + error));

            JSONObject payload = new JSONObject();
            payload.Put("ok", error == null);
            if (error != null) payload.Put("error", error);
            payload.Put("port", port);
            payload.Put("note", note);

            owner.EmitResult(action, payload);

            // Ссылка в интерфейсе должна смениться сразу, иначе человек
            // скопирует старую — и получит «неизвестный proto tag».
            if (error == null)
            {
                try { owner.RefreshTgProxyUi(); } catch { }
            }

            return true;
        }

        // ---------------------------------------------------------------- отказ

        private static void Fail(MainActivity owner, string action, string reason)
        {
            try
            {
                JSONObject payload = new JSONObject();
                payload.Put("ok", false);
                payload.Put("error", reason);
                payload.Put("items", new JSONArray());

                owner.EmitResult(action, payload);
            }
            catch
            {
            }
        }
    }
}
