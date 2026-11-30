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
    /// </summary>
    internal static class DiagBridge
    {
        public static bool TryHandle(MainActivity owner, string action, JSONObject msg)
        {
            switch (action)
            {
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

                default:
                    return false;
            }
        }
    }
}
