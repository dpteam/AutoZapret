using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using AutoZapret.Core;

namespace AutoZapret.Orchestrator
{
    /// <summary>Статистика одной стратегии на одной сети.</summary>
    public sealed class StrategyStats
    {
        public string StrategyId = "";
        public string Network = "";

        /// <summary>Успехи и неудачи (Beta-параметры бандита).</summary>
        public double Alpha = 1.0;
        public double Beta = 1.0;

        public int Probes;
        public int Successes;
        public int LastScore;
        public int BestScore;
        public int AvgMs;
        public string LastError = "";
        public DateTime LastProbe = DateTime.MinValue;
        public DateTime LastSuccess = DateTime.MinValue;

        /// <summary>Сколько неудач подряд. Для антифлаппинга.</summary>
        public int ConsecutiveFailures;

        public double Rate { get { return Probes == 0 ? 0 : (double)Successes / Probes; } }

        public void Register(bool ok, int score, int avgMs, string error)
        {
            Probes++;
            LastScore = score;
            AvgMs = avgMs;
            LastProbe = DateTime.Now;

            if (ok)
            {
                Successes++;
                Alpha += score / 100.0;      // дробный вес: 76% и 85% должны различаться
                ConsecutiveFailures = 0;
                LastSuccess = DateTime.Now;
                LastError = "";
                if (score > BestScore) BestScore = score;
            }
            else
            {
                Beta += 1.0;
                ConsecutiveFailures++;
                LastError = error ?? "";
            }
        }

        /// <summary>
        /// Запись результата скана: награда дробная и с обеих сторон.
        ///
        /// Отличие от Register: там «успех/провал» решается порогом, и стратегия
        /// с 5 из 6 целей уходит в тот же Beta, что и с 0 из 6. Для скана это
        /// неверно: перебор 141 стратегии как раз и нужен, чтобы отличить
        /// «работает почти везде» от «не работает нигде». Поэтому Alpha получает
        /// score/100, а Beta — остаток до единицы.
        ///
        /// ConsecutiveFailures растёт только на честном нуле (не пробила ни одной
        /// цели или вообще не запустилась): частичный результат — это не «провал
        /// подряд», и наказывать за него антифлаппингом нечего.
        /// </summary>
        public void RegisterWeighted(ScoreInput item)
        {
            Probes++;
            LastScore = item.Score;
            AvgMs = item.AvgMs;
            LastProbe = DateTime.Now;

            double reward = item.Reward;

            Alpha += reward;
            Beta += 1.0 - reward;

            if (item.PassedAll)
            {
                Successes++;
                ConsecutiveFailures = 0;
                LastSuccess = DateTime.Now;
                LastError = "";
                if (item.Score > BestScore) BestScore = item.Score;
            }
            else if (item.FailedHard)
            {
                ConsecutiveFailures++;
                LastError = FirstNonEmpty(item.Error, item.Reasons);
            }
            else if (item.Score > BestScore)
            {
                BestScore = item.Score;
            }
        }

        private static string FirstNonEmpty(string a, string b)
        {
            if (!string.IsNullOrEmpty(a)) return a;
            return b ?? "";
        }
    }

    /// <summary>
    /// Один результат скана, готовый к записи в статистику.
    ///
    /// Отдельный тип, а не Diag.StrategyScore: хранилище не должно зависеть от
    /// диагностики (обратная зависимость уже есть — перебор стратегий читает
    /// ScoreStore). Сюда кладём только то, что нужно для записи.
    /// </summary>
    public sealed class ScoreInput
    {
        public string StrategyId = "";
        public string Network = "";
        public int OkCount;
        public int Total;
        public int Score;
        public int AvgMs;

        /// <summary>Почему не запустилась (ошибка движка), пусто — если запускалась.</summary>
        public string Error = "";

        /// <summary>Почему не пробило цели: «таймаут ×4», «DNS ×2, TLS ×2».</summary>
        public string Reasons = "";

        /// <summary>Пробила ВСЕ цели — только это считается успехом.</summary>
        public bool PassedAll { get { return Total > 0 && OkCount >= Total; } }

        /// <summary>Ноль целей: не пробила ни одной или не запустилась вовсе.</summary>
        public bool FailedHard { get { return Total <= 0 || OkCount <= 0; } }

        /// <summary>
        /// Дробная награда 0..1 из счёта скана.
        ///
        /// Счёт 0-100 уже учитывает не только долю пробитых целей, но и живой
        /// процесс, стабильность и задержку, поэтому берём его как есть:
        /// стратегия, пробившая всё за 4 секунды, не равна пробившей всё за 200 мс.
        ///
        /// Total == 0 — награды нет вовсе: если движок не запустился, счёт может
        /// быть ненулевым за «процесс жив», но обходом это не является.
        /// </summary>
        public double Reward
        {
            get
            {
                if (Total <= 0 || Score <= 0) return 0;
                if (Score >= 100) return 1.0;
                return Score / 100.0;
            }
        }
    }

    /// <summary>
    /// Хранилище статистики: (стратегия, сеть) -> счётчики.
    ///
    /// Зачем разделять по сети: одна и та же стратегия работает у одного провайдера
    /// и не работает у другого. Без этого «средний рейтинг» бесполезен —
    /// стратегия с 50% успеха может быть идеальной дома и нулевой в мобильной сети.
    ///
    /// Данные переживают перезапуск: иначе каждое включение начинается с нуля
    /// и автоподбор никогда не накапливает опыт.
    /// </summary>
    public sealed class ScoreStore
    {
        private const int MaxEntries = 500;

        private readonly object _gate = new object();
        private readonly Dictionary<string, StrategyStats> _map =
            new Dictionary<string, StrategyStats>(StringComparer.OrdinalIgnoreCase);

        private static string FilePath
        {
            get { return Path.Combine(Paths.StateDir, "scores.json"); }
        }

        private static string Key(string strategyId, string network)
        {
            return (strategyId ?? "") + "|" + (network ?? "");
        }

        public StrategyStats Get(string strategyId, string network)
        {
            string key = Key(strategyId, network);
            lock (_gate)
            {
                StrategyStats stats;
                if (_map.TryGetValue(key, out stats)) return stats;

                stats = new StrategyStats { StrategyId = strategyId, Network = network };
                _map[key] = stats;
                return stats;
            }
        }

        /// <summary>Все записи для сети (копия).</summary>
        public List<StrategyStats> ForNetwork(string network)
        {
            List<StrategyStats> result = new List<StrategyStats>();
            lock (_gate)
            {
                foreach (StrategyStats s in _map.Values)
                    if (string.Equals(s.Network, network, StringComparison.OrdinalIgnoreCase))
                        result.Add(s);
            }
            return result;
        }

        public List<StrategyStats> All()
        {
            lock (_gate) return new List<StrategyStats>(_map.Values);
        }

        public void Register(string strategyId, string network, bool ok, int score, int avgMs, string error)
        {
            StrategyStats stats = Get(strategyId, network);
            lock (_gate)
            {
                stats.Register(ok, score, avgMs, error);
                Prune();
            }
        }

        /// <summary>
        /// Записать сразу много результатов и один раз сохранить файл.
        ///
        /// Зачем не цикл Register: Register внутри вызывает Prune(), а Save()
        /// пишет scores.json целиком. Скан даёт 141 результат — это 141 запись
        /// файла в 141 вызове, то есть сотни миллисекунд на диске и лишний
        /// износ. Здесь одна запись на весь скан.
        ///
        /// Save вызывается ВНЕ lock: внутри блокировки не должно быть I/O,
        /// иначе автопилот (он читает ту же статистику) ждёт диск.
        /// </summary>
        public void RegisterBatch(IEnumerable<ScoreInput> items)
        {
            if (items == null) return;

            int recorded = 0;

            lock (_gate)
            {
                foreach (ScoreInput item in items)
                {
                    if (item == null || string.IsNullOrEmpty(item.StrategyId)) continue;

                    string key = Key(item.StrategyId, item.Network);

                    StrategyStats stats;
                    if (!_map.TryGetValue(key, out stats))
                    {
                        stats = new StrategyStats
                        {
                            StrategyId = item.StrategyId,
                            Network = item.Network ?? ""
                        };
                        _map[key] = stats;
                    }

                    stats.RegisterWeighted(item);
                    recorded++;
                }

                if (recorded > 0) Prune();
            }

            if (recorded > 0) Save();
        }

        /// <summary>
        /// Писать ли результаты скана в статистику.
        ///
        /// Чистая функция, чтобы правило проверялось тестом, а не глазами:
        ///   * отменённый скан — это неполный набор. У непроверенных стратегий
        ///     OkCount = 0, и они выглядели бы приговорёнными, хотя их просто
        ///     не запускали;
        ///   * сеть сменилась посреди скана — половина результатов относится
        ///     к одной сети, половина к другой. Приписать их одной значит
        ///     испортить статистику обеим (правило проекта: «сеть сменилась
        ///     во время пробы — пробу выбросить»).
        /// </summary>
        public static bool ShouldRecord(string netBefore, string netAfter, bool cancelled)
        {
            if (cancelled) return false;

            if (!string.Equals(netBefore ?? "", netAfter ?? "", StringComparison.OrdinalIgnoreCase))
                return false;

            return true;
        }

        /// <summary>Сбросить статистику (например, при смене провайдера вручную).</summary>
        public void Clear(string network = null)
        {
            lock (_gate)
            {
                if (string.IsNullOrEmpty(network)) { _map.Clear(); return; }

                List<string> remove = new List<string>();
                foreach (KeyValuePair<string, StrategyStats> kv in _map)
                    if (string.Equals(kv.Value.Network, network, StringComparison.OrdinalIgnoreCase))
                        remove.Add(kv.Key);

                foreach (string key in remove) _map.Remove(key);
            }
        }

        /// <summary>Держим размер под контролем: старые сети не нужны вечно.</summary>
        private void Prune()
        {
            if (_map.Count <= MaxEntries) return;

            List<StrategyStats> all = new List<StrategyStats>(_map.Values);
            all.Sort((a, b) => a.LastProbe.CompareTo(b.LastProbe));

            int toRemove = _map.Count - MaxEntries;
            for (int i = 0; i < toRemove && i < all.Count; i++)
            {
                foreach (KeyValuePair<string, StrategyStats> kv in new List<KeyValuePair<string, StrategyStats>>(_map))
                {
                    if (ReferenceEquals(kv.Value, all[i])) { _map.Remove(kv.Key); break; }
                }
            }
        }

        // ------------------------------------------------------------- persist

        public void Load()
        {
            string text = AtomicFile.ReadAllTextOrNull(FilePath);
            if (text == null) return;

            Dictionary<string, object> root = Json.ParseObjectSafe(text);
            if (root == null)
            {
                Log.Warn("AUTO", "scores.json не разобрался — начинаю с чистого листа");
                return;
            }

            List<object> items = Json.GetArray(root, "entries");
            if (items == null) return;

            lock (_gate)
            {
                _map.Clear();

                foreach (object item in items)
                {
                    Dictionary<string, object> m = item as Dictionary<string, object>;
                    if (m == null) continue;

                    StrategyStats s = new StrategyStats
                    {
                        StrategyId = Json.GetString(m, "strategy", ""),
                        Network = Json.GetString(m, "network", ""),
                        Alpha = Json.GetDouble(m, "alpha", 1.0),
                        Beta = Json.GetDouble(m, "beta", 1.0),
                        Probes = Json.GetInt(m, "probes", 0),
                        Successes = Json.GetInt(m, "successes", 0),
                        LastScore = Json.GetInt(m, "lastScore", 0),
                        BestScore = Json.GetInt(m, "bestScore", 0),
                        AvgMs = Json.GetInt(m, "avgMs", 0),
                        LastError = Json.GetString(m, "lastError", ""),
                        ConsecutiveFailures = Json.GetInt(m, "fails", 0),
                        LastProbe = ParseDate(Json.GetString(m, "lastProbe", "")),
                        LastSuccess = ParseDate(Json.GetString(m, "lastSuccess", ""))
                    };

                    if (s.StrategyId.Length == 0) continue;
                    _map[Key(s.StrategyId, s.Network)] = s;
                }
            }

            Log.Info("AUTO", "статистика загружена: " + _map.Count + " записей");
        }

        public void Save()
        {
            List<object> items = new List<object>();

            lock (_gate)
            {
                foreach (StrategyStats s in _map.Values)
                {
                    items.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "strategy", s.StrategyId },
                        { "network", s.Network },
                        { "alpha", Math.Round(s.Alpha, 4) },
                        { "beta", Math.Round(s.Beta, 4) },
                        { "probes", (long)s.Probes },
                        { "successes", (long)s.Successes },
                        { "lastScore", (long)s.LastScore },
                        { "bestScore", (long)s.BestScore },
                        { "avgMs", (long)s.AvgMs },
                        { "lastError", s.LastError ?? "" },
                        { "fails", (long)s.ConsecutiveFailures },
                        { "lastProbe", s.LastProbe == DateTime.MinValue ? "" : s.LastProbe.ToString("o") },
                        { "lastSuccess", s.LastSuccess == DateTime.MinValue ? "" : s.LastSuccess.ToString("o") }
                    });
                }
            }

            Dictionary<string, object> root = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "schema", 1 },
                { "savedAt", DateTime.Now.ToString("o") },
                { "entries", items }
            };

            try
            {
                AtomicFile.WriteAllText(FilePath, Json.Stringify(root));
            }
            catch (Exception ex)
            {
                Log.Warn("AUTO", "не удалось сохранить статистику: " + ex.Message);
            }
        }

        private static DateTime ParseDate(string value)
        {
            if (string.IsNullOrEmpty(value)) return DateTime.MinValue;

            DateTime parsed;
            if (DateTime.TryParse(value, CultureInfo.InvariantCulture,
                                  DateTimeStyles.RoundtripKind, out parsed))
                return parsed;

            return DateTime.MinValue;
        }
    }
}