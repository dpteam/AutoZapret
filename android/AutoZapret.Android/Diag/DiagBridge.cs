using System;
using System.Collections.Generic;
using System.Threading;
using Org.Json;

namespace AutoZapret.Android.Diag
{
    /// <summary>
    /// Диспетчер диагностики Android-версии.
    ///
    /// Зачем отдельно от `MainActivity.OnMessage`. Switch в активности — один
    /// файл на 68 КБ, и каждый новый экран правил бы его. Здесь же список
    /// действий фиксирован, а реализация каждого живёт в своём файле: правки
    /// не пересекаются, и «на десктопе починили, на телефоне нет» не возникает
    /// из-за того, что кто-то не смог смержить.
    ///
    /// ПРАВИЛО: обработчик обязан вернуть `true`, если он взял действие, и
    /// `false`, если нет. Вернул `true` — значит он же обязан отправить
    /// терминальное сообщение (`owner.EmitResult`). Иначе кнопка в интерфейсе
    /// останется в «…» навсегда, и это выглядит как зависание.
    ///
    /// ОТМЕНА (`diag.cancel`). Долгая проверка без возможности прекратить её —
    /// это «закрывай приложение, и найденное пропадёт вместе с ним». Поэтому
    /// здесь лежит общий реестр токенов: каждая длинная операция кладёт сюда
    /// свой `CancellationTokenSource` на время работы и снимает его в `finally`.
    /// Реестр именно один на всё приложение, а не свой у каждого моста: кнопка
    /// «Остановить всё» не должна знать, какие проверки сейчас идут.
    /// </summary>
    internal static class DiagBridge
    {
        /// <summary>
        /// Что сейчас можно остановить: имя действия -> его источник отмены.
        ///
        /// Ключ — то же имя, что в `action` сообщения (`diag.deep`, `diag.route`,
        /// `tune.run`), чтобы `{"what":"diag.deep"}` читался человеком
        /// буквально.
        /// </summary>
        private static readonly Dictionary<string, CancellationTokenSource> Active =
            new Dictionary<string, CancellationTokenSource>(StringComparer.Ordinal);

        /// <summary>Блокировка короткая, без I/O внутри — только словарь.</summary>
        private static readonly object Gate = new object();

        public static bool TryHandle(MainActivity owner, string action, JSONObject msg)
        {
            switch (action)
            {
                // Остановить длинную операцию. `what` необязателен: без него
                // гасим всё, что сейчас идёт.
                case "diag.cancel":
                    HandleCancel(owner, msg);
                    return true;

                // Глубокая проверка: стадийные вердикты (SYN DROP / TLS DROP /
                // TLS MITM / NO TLS1.3), проверка сертификата, цели.
                case "diag.deep":
                case "diag.probe":
                case "diag.targets":
                    return DeepBridge.Handle(owner, action, msg);

                // Обрыв по объёму: 12 КиБ и что из этого следует.
                case "diag.tcp16":
                    return Tcp16Bridge.Handle(owner, action, msg);

                // Тип маршрута к имени: NoTcp / SniFilter / TlsBlocked /
                // DeadEndpoint / Works. Отвечает «что делать», а не «не вышло».
                case "diag.route":
                    return RouteBridge.Handle(owner, action, msg);

                // DNS: сравнение системного ответа с DoH + признак перехвата
                // по адресу выхода резолверов.
                case "diag.dns":
                case "diag.egress":
                    return DnsBridge.Handle(owner, action, msg);

                // Архив поддержки: то, что человек отправляет, когда «не работает».
                case "diag.bundle":
                    return BundleBridge.Handle(owner, action, msg);

                // Проверка Telegram-прокси сквозным запросом.
                case "proxy.test":
                    return ProxyTestBridge.Handle(owner, action, msg);

                // Скорость: замер без обхода и с обходом.
                case "net.speed":
                    return SpeedBridge.Handle(owner, action, msg);

                // Аварийный режим: одна кнопка — техника fake, включение VPN,
                // честная проверка и совет, если не помогло. Возврат прежних
                // настроек — отдельным действием.
                case "emergency.run":
                case "emergency.restore":
                case "emergency.state":
                    return EmergencyBridge.Handle(owner, action, msg);

                default:
                    return false;
            }
        }

        // ------------------------------------------------------------- реестр

        /// <summary>
        /// Зарегистрировать длинную операцию. Вызывать в начале работы, а в
        /// `finally` — `Unregister` с ЕМ ЖЕ объектом.
        ///
        /// Если под тем же именем уже что-то идёт, старый токен отменяем: две
        /// копии одной проверки одновременно — это двойной перебор, лишний
        /// трафик и два ответа на одну кнопку.
        /// </summary>
        public static void Register(string what, CancellationTokenSource source)
        {
            if (string.IsNullOrEmpty(what) || source == null) return;

            CancellationTokenSource previous = null;

            lock (Gate)
            {
                if (Active.TryGetValue(what, out previous) && ReferenceEquals(previous, source)) return;

                Active[what] = source;
            }

            // Отменяем вне блокировки: `Cancel` выполняет чужие обработчики,
            // и держать на них словарь — значит ждать их внутри `lock`.
            if (previous != null)
            {
                try { previous.Cancel(); } catch { }
            }
        }

        /// <summary>
        /// Снять регистрацию. Снимаем только СВОЙ источник: за время работы
        /// под тем же именем мог зарегистрироваться новый прогон, и стирать
        /// его запись нельзя — иначе «Остановить» перестанет его видеть.
        /// </summary>
        public static void Unregister(string what, CancellationTokenSource source)
        {
            if (string.IsNullOrEmpty(what)) return;

            lock (Gate)
            {
                CancellationTokenSource current;

                if (!Active.TryGetValue(what, out current)) return;
                if (source != null && !ReferenceEquals(current, source)) return;

                Active.Remove(what);
            }
        }

        /// <summary>
        /// Отменить одно действие или все. Возвращает имена тех, кому послали
        /// сигнал, — по ним интерфейс понимает, что именно остановлено.
        ///
        /// Записи из реестра НЕ удаляем: убирает их сам владелец в `finally`.
        /// Иначе повторное нажатие «Остановить» говорило бы «нечего отменять»
        /// про операцию, которая ещё завершается.
        /// </summary>
        public static List<string> Cancel(string what)
        {
            List<KeyValuePair<string, CancellationTokenSource>> victims =
                new List<KeyValuePair<string, CancellationTokenSource>>();

            lock (Gate)
            {
                if (string.IsNullOrEmpty(what))
                {
                    foreach (KeyValuePair<string, CancellationTokenSource> pair in Active) victims.Add(pair);
                }
                else
                {
                    CancellationTokenSource source;

                    if (Active.TryGetValue(what, out source))
                        victims.Add(new KeyValuePair<string, CancellationTokenSource>(what, source));
                }
            }

            List<string> names = new List<string>();

            foreach (KeyValuePair<string, CancellationTokenSource> victim in victims)
            {
                try
                {
                    // Повторная отмена — не ошибка, а нормальный ход. Источник
                    // мог освободиться между выборкой и этим вызовом, поэтому
                    // исключение глушим: причину увидит владелец операции.
                    victim.Value.Cancel();
                    names.Add(victim.Key);
                }
                catch (ObjectDisposedException)
                {
                    names.Add(victim.Key);
                }
                catch
                {
                    // Обработчик отмены упал — это его проблема, а не повод не
                    // ответить интерфейсу.
                    names.Add(victim.Key);
                }
            }

            return names;
        }

        // -------------------------------------------------------------- ответ

        private static void HandleCancel(MainActivity owner, JSONObject msg)
        {
            string what = "";

            try { what = msg != null ? msg.OptString("what", "") : ""; }
            catch { what = ""; }

            List<string> cancelled = Cancel(what);

            JSONArray list = new JSONArray();

            foreach (string name in cancelled) list.Put(name);

            JSONObject payload = new JSONObject();
            payload.Put("cancelled", list);

            if (cancelled.Count == 0)
            {
                // Честное «нечего отменять»: молчание здесь неотличимо от
                // поломки кнопки. Причина обычно одна из двух — проверка уже
                // закончилась или её ещё не научили останавливаться.
                payload.Put("note", "нечего отменять");

                owner.EmitLog("DIAG: остановка — нечего отменять" +
                              (what.Length > 0 ? " (" + what + ")" : ""));
            }
            else
            {
                payload.Put("note", "останавливаю: " + string.Join(", ", cancelled));

                owner.EmitLog("DIAG: остановка — " + string.Join(", ", cancelled));
            }

            // Терминальное сообщение обязательно: без него кнопка останется
            // выключенной. Тип получится `diag.cancel.result`.
            owner.EmitResult("diag.cancel", payload);
        }
    }
}
