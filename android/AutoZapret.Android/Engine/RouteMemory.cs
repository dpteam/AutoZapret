using System;
using System.Collections.Generic;

namespace AutoZapret.Android.Engine
{
    /// <summary>
    /// Память маршрутов: «этот адрес для этого имени мёртв — вот рабочий».
    ///
    /// Зачем отдельное хранилище. Замер (Infinix X6831, Android 13, МТС) показал,
    /// что блокировка идёт по АДРЕСУ, а не по имени:
    ///
    ///   www.youtube.com -> 142.251.150.4, .152.4, .155.4 (8 адресов) — таймаут
    ///   youtube.com     -> 173.194.220.136, .91, .190, .93           — 200
    ///   google.com      -> 64.233.161.101, .138, .100                — 200
    ///
    /// У одного имени часть адресов открывается, часть нет. Переразбор по SNI
    /// находит рабочий адрес, но стоит DoH-запроса и одной-двух попыток
    /// соединения. Страница открывает 6-8 соединений к одному и тому же адресу,
    /// и платить эту цену на каждом нельзя. Поэтому найденная пара запоминается:
    /// следующее соединение идёт сразу на рабочий адрес, без ожидания таймаута.
    ///
    /// Ключ — ПАРА (адрес, имя), а не один адрес. Один адрес обслуживает десятки
    /// сайтов (CDN, anycast), и подменить адрес чужому имени — значит отправить
    /// запрос на сервер, который этот SNI не обслуживает: клиент получит чужой
    /// сертификат вместо сайта.
    /// </summary>
    public static class RouteMemory
    {
        private sealed class Entry
        {
            public string Working;
            public long ExpiresAt;
        }

        /// <summary>
        /// Сколько живёт запись.
        ///
        /// 5 минут: блокировка в замере менялась быстрее, чем истекал бы час
        /// (04.12.2026 рабочими были 173.194.22x, а 142.251.x — нет; через
        /// сутки наоборот). Держать вечно — значит ходить в мёртвый адрес после
        /// того, как он ожил, и не замечать этого до перезапуска приложения.
        /// </summary>
        public const int TtlMs = 5 * 60 * 1000;

        /// <summary>
        /// Потолок записей. 64: на телефоне за сессию видны десятки имён, а
        /// звонок в Discord открывает ~30 сессий к одному имени. Больше — уже
        /// не «память маршрутов», а утечка: словарь живёт столько же, сколько
        /// процесс.
        /// </summary>
        public const int MaxEntries = 64;

        private static readonly Dictionary<string, Entry> Map =
            new Dictionary<string, Entry>(StringComparer.Ordinal);

        /// <summary>Порядок добавления: по нему вытесняем самые старые.</summary>
        private static readonly List<string> Order = new List<string>();

        private static readonly object Gate = new object();

        private static long _hits;
        private static long _learned;

        /// <summary>Сколько раз пара уже была в памяти (соединение пошло сразу на рабочий адрес).</summary>
        public static long Hits { get { lock (Gate) { return _hits; } } }

        /// <summary>Сколько пар запомнили после успешного переразбора.</summary>
        public static long Learned { get { lock (Gate) { return _learned; } } }

        public static int Count { get { lock (Gate) { return Map.Count; } } }

        private static string Key(string deadAddress, string sni)
        {
            return (sni ?? "").ToLowerInvariant() + "|" + (deadAddress ?? "");
        }

        /// <summary>Рабочий адрес для пары. null — не знаем или запись устарела.</summary>
        public static string Lookup(string deadAddress, string sni)
        {
            if (string.IsNullOrEmpty(deadAddress) || string.IsNullOrEmpty(sni)) return null;

            string key = Key(deadAddress, sni);

            lock (Gate)
            {
                Entry entry;

                if (!Map.TryGetValue(key, out entry)) return null;

                if (Environment.TickCount64 >= entry.ExpiresAt)
                {
                    // Устаревшую запись выбрасываем сразу: иначе она займёт
                    // место в потолке и вытеснит живую.
                    Map.Remove(key);
                    Order.Remove(key);

                    return null;
                }

                _hits++;

                return entry.Working;
            }
        }

        /// <summary>Запомнить рабочий адрес для пары.</summary>
        public static void Remember(string deadAddress, string sni, string workingAddress)
        {
            if (string.IsNullOrEmpty(deadAddress) || string.IsNullOrEmpty(sni)) return;
            if (string.IsNullOrEmpty(workingAddress)) return;

            // Заменять адрес на тот же самый незачем: запись ничего не изменит,
            // а TTL продлит — то есть мёртвая пара проживёт дольше, чем должна.
            if (string.Equals(deadAddress, workingAddress, StringComparison.Ordinal)) return;

            string key = Key(deadAddress, sni);

            lock (Gate)
            {
                Entry entry;

                if (Map.TryGetValue(key, out entry))
                {
                    entry.Working = workingAddress;
                    entry.ExpiresAt = Environment.TickCount64 + TtlMs;

                    Order.Remove(key);
                    Order.Add(key);

                    return;
                }

                // Потолок. Сначала выбрасываем устаревшее (его могло накопиться
                // много, если имена меняются), и только потом самое старое.
                if (Map.Count >= MaxEntries) Evict();

                Map[key] = new Entry
                {
                    Working = workingAddress,
                    ExpiresAt = Environment.TickCount64 + TtlMs
                };

                Order.Add(key);
                _learned++;
            }
        }

        /// <summary>Забыть пару: запомненный адрес сам перестал отвечать.</summary>
        public static void Forget(string deadAddress, string sni)
        {
            if (string.IsNullOrEmpty(deadAddress) || string.IsNullOrEmpty(sni)) return;

            string key = Key(deadAddress, sni);

            lock (Gate)
            {
                Map.Remove(key);
                Order.Remove(key);
            }
        }

        /// <summary>Вытеснить одну запись. Вызывать под Gate.</summary>
        private static void Evict()
        {
            long now = Environment.TickCount64;

            for (int i = Order.Count - 1; i >= 0; i--)
            {
                Entry entry;

                if (!Map.TryGetValue(Order[i], out entry)) { Order.RemoveAt(i); continue; }

                if (now >= entry.ExpiresAt)
                {
                    Map.Remove(Order[i]);
                    Order.RemoveAt(i);
                }
            }

            if (Map.Count < MaxEntries) return;

            // Всё живое — убираем самое старое (первое в порядке добавления).
            for (int i = 0; i < Order.Count; i++)
            {
                if (Map.Remove(Order[i]))
                {
                    Order.RemoveAt(i);
                    return;
                }
            }
        }

        public static void Clear()
        {
            lock (Gate)
            {
                Map.Clear();
                Order.Clear();
            }
        }
    }
}
