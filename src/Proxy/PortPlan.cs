using System;

namespace AutoZapret.Proxy
{
    /// <summary>
    /// Порты транспорта до прослойки (CfProxy) и своего релея: 443 (TLS) и 80 (без TLS).
    ///
    /// ЗАЧЕМ ВТОРОЙ ПОРТ
    ///   Замер 30.11.2026, один и тот же домен и тот же адрес:
    ///
    ///     kws2.pclead.co.uk       :443 таймаут 8015 мс | :80  101 Switching Protocols, 103 мс
    ///     kws2.stopblocking.co.uk :443 таймаут 8016 мс | :80  101,  97 мс
    ///     kws2.notelega.co.uk     :443 таймаут 8016 мс | :80  101,  98 мс
    ///
    ///   Несколько часов раньше тот же 443 отвечал (`--tg-roundtrip` получал
    ///   resPQ), то есть режут его волнами, а не навсегда. Поэтому нужен не
    ///   «переезд на 80», а перебор ОБОИХ портов и память о том, какой сработал.
    ///
    /// ПОЧЕМУ 443 ВСЁ РАВНО ПЕРВЫЙ
    ///   На 443 соединение защищено TLS: снаружи видно только «к kwsN.идёт TLS»,
    ///   и подменить содержимое по дороге нельзя. На 80 TLS нет вовсе — MTProto
    ///   остаётся зашифрованным (obfuscated2), но имя DC, объём и время передачи
    ///   видны любому в канале. Значит 80 — запасной путь, а не основной.
    ///
    /// ПАМЯТЬ О РАБОЧЕМ ПОРТЕ
    ///   Помним порт, который сработал последним, но не дольше RememberTtlSec.
    ///   Без срока годности «80 сработал один раз» навсегда оставило бы нас на
    ///   незащищённом пути даже после того, как 443 отпустило. Со сроком мы сами
    ///   возвращаемся к нормальному пути, а платим за это одним таймаутом раз в
    ///   три минуты — и только пока 443 действительно режут.
    /// </summary>
    public static class PortPlan
    {
        /// <summary>Нормальный путь: TLS.</summary>
        public const int Tls = 443;

        /// <summary>Запасной путь: без TLS (TLS там просто нет).</summary>
        public const int Plain = 80;

        /// <summary>Сколько живёт память о рабочем порте.</summary>
        public const int RememberTtlSec = 180;

        private static readonly object Gate = new object();
        private static int _preferred;
        private static DateTime _preferredAt = DateTime.MinValue;

        /// <summary>
        /// Какой порт пробовать следующим. Чистая функция: ничего не читает и
        /// не пишет, поэтому проверяется в selftest без сети.
        /// </summary>
        public static int NextPort(bool httpsFailed)
        {
            return httpsFailed ? Plain : Tls;
        }

        /// <summary>
        /// Порядок попыток для одного домена: ровно два порта, без повторов.
        /// 443 → 80 (памяти нет или помним 443) либо 80 → 443 (помним 80).
        /// </summary>
        public static int[] Attempts(int remembered)
        {
            return remembered == Plain
                ? new int[] { Plain, Tls }
                : new int[] { Tls, Plain };
        }

        /// <summary>
        /// Порт после отказа. 0 — пробовать больше нечего, оба уже были.
        /// Именно это гарантирует, что перебор не зациклится.
        /// </summary>
        public static int After(int failedPort)
        {
            return failedPort == Tls ? Plain : 0;
        }

        /// <summary>
        /// Нужен ли TLS на этом порту. На 80 — нет, и попытка рукопожатия там
        /// превратила бы рабочий путь в «апгрейд не удался».
        /// </summary>
        public static bool UsesTls(int port)
        {
            return port != Plain;
        }

        /// <summary>Порт для журнала и подсказок: «443 (TLS)» или «80 (без TLS)».</summary>
        public static string Describe(int port)
        {
            return port == Plain ? "80 (без TLS)" : "443 (TLS)";
        }

        // ---------------------------------------------------------------- память

        /// <summary>
        /// Порт, с которого начинать. 0 — памяти нет, начинаем с 443.
        /// </summary>
        public static int Remembered()
        {
            lock (Gate)
            {
                if (_preferred == 0) return 0;

                if ((DateTime.UtcNow - _preferredAt).TotalSeconds > RememberTtlSec)
                {
                    _preferred = 0;
                    return 0;
                }

                return _preferred;
            }
        }

        /// <summary>Запомнить рабочий порт. Вызывать только при успехе.</summary>
        public static void Remember(int port)
        {
            if (port != Tls && port != Plain) return;

            lock (Gate)
            {
                _preferred = port;
                _preferredAt = DateTime.UtcNow;
            }
        }

        /// <summary>Забыть память: смена сети или явный сброс в настройках.</summary>
        public static void Reset()
        {
            lock (Gate)
            {
                _preferred = 0;
                _preferredAt = DateTime.MinValue;
            }
        }
    }
}
