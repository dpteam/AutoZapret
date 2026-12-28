using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using AutoZapret.Core;

namespace AutoZapret.Orchestrator
{
    /// <summary>
    /// История проб ИИ-оркестратора: JSON-строки в data/state/ai-history.jsonl.
    ///
    /// Почему отдельный журнал, а не только ScoreStore: бандит и эволюция
    /// смотрят не на «средний счёт», а на последовательность исходов по сети
    /// (Wilson lower bound, подписи отказов, давность). ScoreStore остаётся
    /// для интерфейса и перебора стратегий и не ломается.
    /// </summary>
    public sealed class AiHistoryStore
    {
        private readonly string _path;
        private readonly object _gate = new object();

        public AiHistoryStore(string path)
        {
            _path = path;
        }

        public string Path_ { get { return _path; } }

        public void Append(ProbeOutcome outcome)
        {
            if (outcome == null) return;

            string line = Json.Stringify(ProbeOutcomeToMap(outcome));

            lock (_gate)
            {
                try
                {
                    string dir = System.IO.Path.GetDirectoryName(_path);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    File.AppendAllText(_path, line + Environment.NewLine, new UTF8Encoding(false));
                }
                catch (Exception ex)
                {
                    Log.Warn("AIO", "история проб не записана: " + ex.Message);
                }
            }
        }

        public List<ProbeOutcome> LoadRecent(TimeSpan window)
        {
            DateTimeOffset cutoff = DateTimeOffset.UtcNow - window;
            List<ProbeOutcome> result = new List<ProbeOutcome>();

            foreach (ProbeOutcome o in LoadAll())
                if (o.Timestamp >= cutoff) result.Add(o);

            return result;
        }

        public List<ProbeOutcome> LoadFor(Guid genomeId, string networkHash)
        {
            List<ProbeOutcome> result = new List<ProbeOutcome>();

            foreach (ProbeOutcome o in LoadAll())
                if (o.GenomeId == genomeId &&
                    string.Equals(o.NetworkHash ?? "", networkHash ?? "", StringComparison.OrdinalIgnoreCase))
                    result.Add(o);

            return result;
        }

        public List<ProbeOutcome> LoadForNetwork(string networkHash)
        {
            List<ProbeOutcome> result = new List<ProbeOutcome>();

            foreach (ProbeOutcome o in LoadAll())
                if (string.Equals(o.NetworkHash ?? "", networkHash ?? "", StringComparison.OrdinalIgnoreCase))
                    result.Add(o);

            return result;
        }

        public List<ProbeOutcome> LoadAll()
        {
            lock (_gate)
            {
                List<ProbeOutcome> result = new List<ProbeOutcome>();
                if (!File.Exists(_path)) return result;

                try
                {
                    foreach (string line in File.ReadLines(_path))
                    {
                        string text = line.Trim();
                        if (text.Length == 0) continue;

                        try
                        {
                            Dictionary<string, object> map = Json.ParseObjectSafe(text);
                            if (map == null) continue;
                            ProbeOutcome outcome = ProbeOutcomeFromMap(map);
                            if (outcome != null) result.Add(outcome);
                        }
                        catch { }
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn("AIO", "история проб не прочитана: " + ex.Message);
                }

                return result;
            }
        }

        public void RotateOldEntries(int keepDays)
        {
            if (keepDays <= 0) return;

            DateTimeOffset cutoff = DateTimeOffset.UtcNow.AddDays(-keepDays);
            List<ProbeOutcome> kept = new List<ProbeOutcome>();

            lock (_gate)
            {
                foreach (ProbeOutcome o in LoadAll())
                    if (o.Timestamp >= cutoff) kept.Add(o);

                try
                {
                    string dir = System.IO.Path.GetDirectoryName(_path);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                    StringBuilder sb = new StringBuilder();
                    foreach (ProbeOutcome o in kept)
                        sb.Append(Json.Stringify(ProbeOutcomeToMap(o))).Append(Environment.NewLine);

                    AtomicFile.WriteAllText(_path, sb.ToString(), new UTF8Encoding(false));
                }
                catch (Exception ex)
                {
                    Log.Warn("AIO", "ротация истории не удалась: " + ex.Message);
                }
            }
        }

        internal static Dictionary<string, object> ProbeOutcomeToMap(ProbeOutcome o)
        {
            Dictionary<string, object> map = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "genomeId", o.GenomeId.ToString("D") },
                { "networkHash", o.NetworkHash ?? "" },
                { "timestamp", o.Timestamp.ToString("o") },
                { "score", (long)o.Score },
                { "successRate", o.SuccessRate },
                { "avgLatencyMs", o.AvgLatencyMs },
                { "processStable", o.ProcessStable },
                { "failureSignature", o.FailureSignature ?? "" }
            };

            List<object> failed = new List<object>();
            foreach (string key in o.FailedTargetKeys ?? new List<string>())
                failed.Add(key ?? "");
            map["failedTargetKeys"] = failed;

            return map;
        }

        internal static ProbeOutcome ProbeOutcomeFromMap(Dictionary<string, object> map)
        {
            if (map == null) return null;

            Guid id;
            if (!Guid.TryParse(Json.GetString(map, "genomeId", ""), out id)) return null;

            ProbeOutcome o = new ProbeOutcome
            {
                GenomeId = id,
                NetworkHash = Json.GetString(map, "networkHash", ""),
                Score = Json.GetInt(map, "score", 0),
                SuccessRate = Json.GetDouble(map, "successRate", 0),
                AvgLatencyMs = Json.GetDouble(map, "avgLatencyMs", 0),
                ProcessStable = Json.GetBool(map, "processStable", true),
                FailureSignature = Json.GetString(map, "failureSignature", "")
            };

            DateTimeOffset ts;
            if (DateTimeOffset.TryParse(Json.GetString(map, "timestamp", ""),
                    CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out ts))
                o.Timestamp = ts;

            List<object> failed = Json.GetArray(map, "failedTargetKeys");
            if (failed != null)
                foreach (object item in failed)
                {
                    string key = item as string;
                    if (key != null) o.FailedTargetKeys.Add(key);
                }

            return o;
        }
    }

    /// <summary>
    /// Реестр ИИ: геномы стратегий, Beta-состояние бандита по сетям, счётчик
    /// поколений и увиденные сети. Файл data/state/ai-orchestrator.json.
    ///
    /// Пишется атомарно через AtomicFile: битый файл не должен ронять
    /// автопилот, а сохранение не должно превращать его в полфайла.
    /// </summary>
    public sealed class AiStrategyRegistry
    {
        private readonly string _path;
        private readonly object _gate = new object();
        private AiStrategyPersistedModel _model = new AiStrategyPersistedModel();

        public AiStrategyRegistry(string path)
        {
            _path = path;
        }

        public string FilePath { get { return _path; } }

        public int GenerationCounter
        {
            get { lock (_gate) return _model.GenerationCounter; }
            set { lock (_gate) _model.GenerationCounter = value; }
        }

        public void Load()
        {
            lock (_gate)
            {
                _model = new AiStrategyPersistedModel();
                if (!File.Exists(_path)) return;

                try
                {
                    string text = File.ReadAllText(_path, Encoding.UTF8);
                    Dictionary<string, object> root = Json.ParseObjectSafe(text);
                    if (root == null)
                    {
                        Log.Warn("AIO", "реестр ИИ не разобрался — начинаю с чистого");
                        return;
                    }

                    _model = ModelFromMap(root);

                    // дубли по подписи: оставляем более свежий геном
                    Dictionary<string, StrategyGenome> bySignature =
                        new Dictionary<string, StrategyGenome>(StringComparer.Ordinal);
                    List<StrategyGenome> unique = new List<StrategyGenome>();

                    foreach (StrategyGenome g in _model.Genomes)
                    {
                        string sig = g.Signature;
                        StrategyGenome known;
                        if (bySignature.TryGetValue(sig, out known))
                        {
                            if (g.CreatedAt > known.CreatedAt)
                            {
                                unique.Remove(known);
                                unique.Add(g);
                                bySignature[sig] = g;
                            }
                        }
                        else
                        {
                            bySignature[sig] = g;
                            unique.Add(g);
                        }
                    }

                    _model.Genomes = unique;
                }
                catch (Exception ex)
                {
                    Log.Warn("AIO", "реестр ИИ не загрузился: " + ex.Message);
                    _model = new AiStrategyPersistedModel();
                }
            }
        }

        public void Save()
        {
            string json;

            lock (_gate)
            {
                json = Json.Stringify(ModelToMap(_model));
            }

            try
            {
                AtomicFile.WriteAllText(_path, json, new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Log.Warn("AIO", "реестр ИИ не сохранён: " + ex.Message);
            }
        }

        public IReadOnlyList<StrategyGenome> GetGenomes()
        {
            lock (_gate) return _model.Genomes.ToArray();
        }

        public IReadOnlyList<StrategyGenome> GetActiveGenomes()
        {
            lock (_gate)
            {
                List<StrategyGenome> result = new List<StrategyGenome>();
                foreach (StrategyGenome g in _model.Genomes)
                    if (g.OrchestratorEnabled) result.Add(g);
                return result;
            }
        }

        public void SetOrchestratorEnabled(Guid id, bool enabled)
        {
            lock (_gate)
            {
                StrategyGenome g = _model.Genomes.Find(x => x.Id == id);
                if (g != null) g.OrchestratorEnabled = enabled;
            }
            Save();
        }

        public StrategyGenome GetById(Guid id)
        {
            lock (_gate) return _model.Genomes.Find(x => x.Id == id);
        }

        public StrategyGenome GetByStrategyId(string strategyId)
        {
            if (string.IsNullOrEmpty(strategyId)) return null;

            lock (_gate)
            {
                foreach (StrategyGenome g in _model.Genomes)
                    if (string.Equals(g.StrategyId, strategyId, StringComparison.OrdinalIgnoreCase))
                        return g;
                return null;
            }
        }

        public void Upsert(StrategyGenome g)
        {
            if (g == null) return;

            lock (_gate)
            {
                int index = _model.Genomes.FindIndex(x => x.Id == g.Id);
                if (index >= 0) _model.Genomes[index] = g;
                else _model.Genomes.Add(g);
            }
        }

        public bool Remove(Guid id)
        {
            lock (_gate)
            {
                int removed = _model.Genomes.RemoveAll(g => g.Id == id);
                _model.Bandit.RemoveAll(b => b.GenomeId == id);
                return removed > 0;
            }
        }

        public void MarkNetworkSeen(string hash)
        {
            if (string.IsNullOrEmpty(hash)) return;

            lock (_gate)
            {
                if (!_model.SeenNetworkHashes.Contains(hash))
                    _model.SeenNetworkHashes.Add(hash);
            }
        }

        public bool HasSeenNetwork(string hash)
        {
            lock (_gate) return _model.SeenNetworkHashes.Contains(hash);
        }

        public BanditStateEntry GetOrCreateBandit(Guid genomeId, string networkHash)
        {
            networkHash = networkHash ?? "";

            lock (_gate)
            {
                foreach (BanditStateEntry b in _model.Bandit)
                    if (b.GenomeId == genomeId &&
                        string.Equals(b.NetworkHash, networkHash, StringComparison.OrdinalIgnoreCase))
                        return b;

                BanditStateEntry created = new BanditStateEntry
                {
                    GenomeId = genomeId,
                    NetworkHash = networkHash,
                    Alpha = 1.0,
                    Beta = 1.0
                };
                _model.Bandit.Add(created);
                return created;
            }
        }

        /// <summary>Перенести статистику ScoreStore в бандита ИИ, если там пусто.</summary>
        public void SeedBandit(Guid genomeId, string networkHash, double alpha, double beta)
        {
            if (double.IsNaN(alpha) || double.IsInfinity(alpha) || alpha <= 0) alpha = 1.0;
            if (double.IsNaN(beta) || double.IsInfinity(beta) || beta <= 0) beta = 1.0;

            BanditStateEntry entry = GetOrCreateBandit(genomeId, networkHash);

            lock (_gate)
            {
                if (entry.Alpha + entry.Beta - 2.0 < 1e-9)
                {
                    entry.Alpha = alpha;
                    entry.Beta = beta;
                }
            }
        }

        public void RecordBanditSuccess(Guid genomeId, string networkHash)
        {
            RecordBanditOutcome(genomeId, networkHash, 1.0);
        }

        public void RecordBanditOutcome(Guid genomeId, string networkHash, double successWeight)
        {
            if (double.IsNaN(successWeight) || double.IsInfinity(successWeight))
                successWeight = 0;
            double weight = Math.Clamp(successWeight, 0.0, 1.0);

            lock (_gate)
            {
                BanditStateEntry entry = FindOrCreateLocked(genomeId, networkHash);
                entry.Alpha += weight;
                entry.Beta += 1.0 - weight;
            }
        }

        public void RecordBanditFailure(Guid genomeId, string networkHash)
        {
            lock (_gate)
            {
                BanditStateEntry entry = FindOrCreateLocked(genomeId, networkHash);
                entry.Beta += 1.0;
            }
        }

        private BanditStateEntry FindOrCreateLocked(Guid genomeId, string networkHash)
        {
            networkHash = networkHash ?? "";

            foreach (BanditStateEntry b in _model.Bandit)
                if (b.GenomeId == genomeId &&
                    string.Equals(b.NetworkHash, networkHash, StringComparison.OrdinalIgnoreCase))
                    return b;

            BanditStateEntry created = new BanditStateEntry
            {
                GenomeId = genomeId,
                NetworkHash = networkHash,
                Alpha = 1.0,
                Beta = 1.0
            };
            _model.Bandit.Add(created);
            return created;
        }

        public double SumPullsForGenomeOnNetwork(Guid genomeId, string networkHash)
        {
            lock (_gate)
            {
                foreach (BanditStateEntry b in _model.Bandit)
                    if (b.GenomeId == genomeId &&
                        string.Equals(b.NetworkHash, networkHash ?? "", StringComparison.OrdinalIgnoreCase))
                        return Math.Max(0.0, b.Alpha + b.Beta - 2.0);
                return 0.0;
            }
        }

        public (double Alpha, double Beta) GetAggregatedBeta(Guid genomeId)
        {
            lock (_gate)
            {
                double alpha = 0.0, beta = 0.0;

                foreach (BanditStateEntry b in _model.Bandit)
                {
                    if (b.GenomeId != genomeId) continue;
                    alpha += b.Alpha - 1.0;
                    beta += b.Beta - 1.0;
                }

                return (alpha + 1.0, beta + 1.0);
            }
        }

        public double TotalPullsOnNetwork(string networkHash)
        {
            lock (_gate)
            {
                double sum = 0.0;

                foreach (BanditStateEntry b in _model.Bandit)
                    if (string.Equals(b.NetworkHash, networkHash ?? "", StringComparison.OrdinalIgnoreCase))
                        sum += b.Alpha + b.Beta - 2.0;

                return Math.Max(sum, 0.0);
            }
        }

        public void ResetAll()
        {
            lock (_gate) _model = new AiStrategyPersistedModel();
            Save();
        }

        // ------------------------------------------------------------- JSON

        private static Dictionary<string, object> ModelToMap(AiStrategyPersistedModel model)
        {
            Dictionary<string, object> root = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "schema", 1L },
                { "generationCounter", (long)model.GenerationCounter }
            };

            List<object> genomes = new List<object>();
            foreach (StrategyGenome g in model.Genomes) genomes.Add(GenomeToMap(g));
            root["genomes"] = genomes;

            List<object> bandit = new List<object>();
            foreach (BanditStateEntry b in model.Bandit)
            {
                bandit.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "genomeId", b.GenomeId.ToString("D") },
                    { "networkHash", b.NetworkHash ?? "" },
                    { "alpha", b.Alpha },
                    { "beta", b.Beta }
                });
            }
            root["bandit"] = bandit;

            List<object> seen = new List<object>();
            foreach (string hash in model.SeenNetworkHashes) seen.Add(hash ?? "");
            root["seenNetworkHashes"] = seen;

            return root;
        }

        private static AiStrategyPersistedModel ModelFromMap(Dictionary<string, object> root)
        {
            AiStrategyPersistedModel model = new AiStrategyPersistedModel
            {
                GenerationCounter = Json.GetInt(root, "generationCounter", 0)
            };

            List<object> genomes = Json.GetArray(root, "genomes");
            if (genomes != null)
                foreach (object item in genomes)
                {
                    Dictionary<string, object> map = item as Dictionary<string, object>;
                    StrategyGenome g = GenomeFromMap(map);
                    if (g != null && !string.IsNullOrEmpty(g.StrategyId)) model.Genomes.Add(g);
                }

            List<object> bandit = Json.GetArray(root, "bandit");
            if (bandit != null)
                foreach (object item in bandit)
                {
                    Dictionary<string, object> map = item as Dictionary<string, object>;
                    if (map == null) continue;

                    Guid id;
                    if (!Guid.TryParse(Json.GetString(map, "genomeId", ""), out id)) continue;

                    double alpha = Json.GetDouble(map, "alpha", 1.0);
                    double beta = Json.GetDouble(map, "beta", 1.0);
                    if (double.IsNaN(alpha) || double.IsInfinity(alpha) || alpha <= 0) alpha = 1.0;
                    if (double.IsNaN(beta) || double.IsInfinity(beta) || beta <= 0) beta = 1.0;

                    model.Bandit.Add(new BanditStateEntry
                    {
                        GenomeId = id,
                        NetworkHash = Json.GetString(map, "networkHash", ""),
                        Alpha = alpha,
                        Beta = beta
                    });
                }

            List<object> seen = Json.GetArray(root, "seenNetworkHashes");
            if (seen != null)
                foreach (object item in seen)
                {
                    string hash = item as string;
                    if (!string.IsNullOrEmpty(hash)) model.SeenNetworkHashes.Add(hash);
                }

            return model;
        }

        private static Dictionary<string, object> GenomeToMap(StrategyGenome g)
        {
            Dictionary<string, object> map = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "id", g.Id.ToString("D") },
                { "strategyId", g.StrategyId ?? "" },
                { "engine", g.Engine ?? "v1" },
                { "baseStrategyId", g.BaseStrategyId ?? "" },
                { "generation", (long)g.Generation },
                { "origin", g.Origin.ToString() },
                { "filterTcp", g.FilterTcp ?? "" },
                { "filterUdp", g.FilterUdp ?? "" },
                { "desyncMode", g.DesyncMode ?? "" },
                { "splitPos", g.SplitPos.HasValue ? (object)(long)g.SplitPos.Value : null },
                { "splitPosSemantic", g.SplitPosSemantic ?? "" },
                { "fakeTtl", g.FakeTtl.HasValue ? (object)(long)g.FakeTtl.Value : null },
                { "autoTtl", g.AutoTtl },
                { "autoTtlSpec", g.AutoTtlSpec ?? "" },
                { "fakeTlsMod", g.FakeTlsMod ?? "" },
                { "hostlist", g.Hostlist ?? "" },
                { "repeatCount", g.RepeatCount.HasValue ? (object)(long)g.RepeatCount.Value : null },
                { "displayName", g.DisplayName ?? "" },
                { "createdAt", g.CreatedAt.ToString("o") },
                { "orchestratorEnabled", g.OrchestratorEnabled },
                { "lastVerificationScore", g.LastVerificationScore.HasValue ? (object)(long)g.LastVerificationScore.Value : null },
                { "lastVerifiedAt", g.LastVerifiedAt.HasValue ? (object)g.LastVerifiedAt.Value.ToString("o") : null }
            };

            List<object> parents = new List<object>();
            foreach (Guid p in g.ParentIds ?? new List<Guid>()) parents.Add(p.ToString("D"));
            map["parentIds"] = parents;

            List<object> extra = new List<object>();
            foreach (string a in g.ExtraArgs ?? new List<string>()) extra.Add(a ?? "");
            map["extraArgs"] = extra;

            return map;
        }

        private static StrategyGenome GenomeFromMap(Dictionary<string, object> map)
        {
            if (map == null) return null;

            Guid id;
            if (!Guid.TryParse(Json.GetString(map, "id", ""), out id)) return null;

            StrategyGenome g = new StrategyGenome
            {
                Id = id,
                StrategyId = Json.GetString(map, "strategyId", ""),
                Engine = Json.GetString(map, "engine", "v1"),
                BaseStrategyId = Json.GetString(map, "baseStrategyId", ""),
                Generation = Json.GetInt(map, "generation", 0),
                FilterTcp = Json.GetString(map, "filterTcp", ""),
                FilterUdp = Json.GetString(map, "filterUdp", ""),
                DesyncMode = Json.GetString(map, "desyncMode", "split"),
                SplitPosSemantic = NullIfEmpty(Json.GetString(map, "splitPosSemantic", "")),
                AutoTtl = Json.GetBool(map, "autoTtl", false),
                AutoTtlSpec = NullIfEmpty(Json.GetString(map, "autoTtlSpec", "")),
                FakeTlsMod = NullIfEmpty(Json.GetString(map, "fakeTlsMod", "")),
                Hostlist = NullIfEmpty(Json.GetString(map, "hostlist", "")),
                DisplayName = Json.GetString(map, "displayName", ""),
                OrchestratorEnabled = Json.GetBool(map, "orchestratorEnabled", true)
            };

            StrategyOrigin origin;
            if (!Enum.TryParse<StrategyOrigin>(Json.GetString(map, "origin", "Builtin"), true, out origin))
                origin = StrategyOrigin.Builtin;
            g.Origin = origin;

            if (map.ContainsKey("splitPos") && map["splitPos"] != null)
                g.SplitPos = Json.GetInt(map, "splitPos", 0);
            if (map.ContainsKey("fakeTtl") && map["fakeTtl"] != null)
                g.FakeTtl = Json.GetInt(map, "fakeTtl", 0);
            if (map.ContainsKey("repeatCount") && map["repeatCount"] != null)
                g.RepeatCount = Json.GetInt(map, "repeatCount", 0);
            if (map.ContainsKey("lastVerificationScore") && map["lastVerificationScore"] != null)
                g.LastVerificationScore = Json.GetInt(map, "lastVerificationScore", 0);

            DateTimeOffset dt;
            if (DateTimeOffset.TryParse(Json.GetString(map, "createdAt", ""),
                    CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out dt))
                g.CreatedAt = dt;

            if (DateTimeOffset.TryParse(Json.GetString(map, "lastVerifiedAt", ""),
                    CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out dt))
                g.LastVerifiedAt = dt;

            List<object> parents = Json.GetArray(map, "parentIds");
            if (parents != null)
                foreach (object item in parents)
                {
                    Guid parentId;
                    if (Guid.TryParse(item as string, out parentId)) g.ParentIds.Add(parentId);
                }

            List<object> extra = Json.GetArray(map, "extraArgs");
            if (extra != null)
                foreach (object item in extra)
                {
                    string arg = item as string;
                    if (arg != null) g.ExtraArgs.Add(arg);
                }

            StrategyGenomeValidator.Normalize(g);
            return g;
        }

        private static string NullIfEmpty(string value)
        {
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }
    }

    /// <summary>
    /// Бандит ИИ: Thompson Sampling поверх Beta(a,b) с раздельной статистикой
    /// по сетям, исследованием наименее изученных и паузами после отказов.
    ///
    /// В отличие от старого Bandit (только сэмпл и минимальные пробы) здесь:
    ///   * агрегированная Beta по всем сетям для «холодного старта»;
    ///   * RegisterFailure ставит геном на паузу (300 мс → 700 → 1500 → 3000)
    ///     и отдельно остужает семейство/подпись отказа;
    ///   * RegisterSuccess снимает паузу;
    ///   * BestKnownForNetwork выбирает только проверенное (без исследования).
    /// </summary>
    public sealed class BanditSelector
    {
        private readonly AiStrategyRegistry _registry;
        private readonly Random _rng;
        private readonly Dictionary<Guid, DateTimeOffset> _blockedUntil =
            new Dictionary<Guid, DateTimeOffset>();
        private readonly Dictionary<string, DateTimeOffset> _sigCooldown =
            new Dictionary<string, DateTimeOffset>();
        private readonly Dictionary<string, DateTimeOffset> _familyCooldown =
            new Dictionary<string, DateTimeOffset>();
        private readonly Dictionary<Guid, int> _failureStreak = new Dictionary<Guid, int>();

        public BanditSelector(AiStrategyRegistry registry, Random rng = null)
        {
            _registry = registry;
            _rng = rng ?? new Random();
        }

        public StrategyGenome Pick(IReadOnlyList<StrategyGenome> candidates,
                                   string networkHash, int explorationPermil)
        {
            if (candidates == null || candidates.Count == 0) return null;

            DateTimeOffset now = DateTimeOffset.UtcNow;
            List<StrategyGenome> available = new List<StrategyGenome>();

            foreach (StrategyGenome g in candidates)
            {
                if (g == null) continue;
                DateTimeOffset until;
                if (_blockedUntil.TryGetValue(g.Id, out until) && until > now) continue;
                available.Add(g);
            }

            if (available.Count == 0) return null;

            // исследование: сначала наименее изученные на этой сети
            if (_rng.NextDouble() * 1000.0 < explorationPermil)
            {
                available.Sort((a, b) =>
                {
                    int cmp = _registry.SumPullsForGenomeOnNetwork(a.Id, networkHash)
                        .CompareTo(_registry.SumPullsForGenomeOnNetwork(b.Id, networkHash));
                    if (cmp != 0) return cmp;
                    return _rng.Next(2) == 0 ? 1 : -1;
                });
                return available[0];
            }

            StrategyGenome best = null;
            double bestSample = double.MinValue;

            foreach (StrategyGenome g in available)
            {
                BanditStateEntry entry = _registry.GetOrCreateBandit(g.Id, networkHash);
                double pulls = entry.Alpha + entry.Beta - 2.0;
                double sample;

                if (pulls < 1.0)
                {
                    var aggregated = _registry.GetAggregatedBeta(g.Id);
                    if (aggregated.Alpha + aggregated.Beta - 2.0 >= 0.5)
                        sample = SampleBeta(aggregated.Alpha, aggregated.Beta);
                    else
                        sample = _rng.NextDouble();
                }
                else
                {
                    sample = SampleBeta(entry.Alpha, entry.Beta);
                }

                if (double.IsNaN(sample) || double.IsInfinity(sample)) sample = 0.5;

                if (sample > bestSample)
                {
                    bestSample = sample;
                    best = g;
                }
            }

            return best ?? available[0];
        }

        public StrategyGenome BestKnownForNetwork(IReadOnlyList<StrategyGenome> candidates,
                                                  string networkHash)
        {
            if (candidates == null) return null;

            StrategyGenome best = null;
            double bestMean = -1.0;

            foreach (StrategyGenome candidate in candidates)
            {
                if (candidate == null) continue;

                BanditStateEntry entry = _registry.GetOrCreateBandit(candidate.Id, networkHash);
                if (entry.Alpha + entry.Beta - 2.0 < 1.0) continue;

                double mean = entry.Alpha / (entry.Alpha + entry.Beta);
                if (double.IsNaN(mean) || double.IsInfinity(mean)) continue;

                if (mean > bestMean)
                {
                    bestMean = mean;
                    best = candidate;
                }
            }

            return best;
        }

        public void RegisterSuccess(Guid genomeId)
        {
            _failureStreak.Remove(genomeId);
            _blockedUntil.Remove(genomeId);
        }

        public void RegisterFailure(StrategyGenome g, string failureSignature)
        {
            if (g == null) return;

            Guid id = g.Id;
            int streak;
            _failureStreak.TryGetValue(id, out streak);
            streak++;
            _failureStreak[id] = streak;

            int baseMs = streak <= 1 ? 300 : streak == 2 ? 700 : streak == 3 ? 1500 : 3000;
            double jitter = 1.0 + (_rng.NextDouble() * 0.7 - 0.35);
            TimeSpan delay = TimeSpan.FromMilliseconds(baseMs * jitter);
            DateTimeOffset until = DateTimeOffset.UtcNow + delay;

            DateTimeOffset previous;
            if (_blockedUntil.TryGetValue(id, out previous) && previous > until)
                until = previous;

            _blockedUntil[id] = until;

            string familyKey = id.ToString("N") + "|" + (g.DesyncMode ?? "");
            _familyCooldown[familyKey] = DateTimeOffset.UtcNow.AddSeconds(15.0);

            if (!string.IsNullOrEmpty(failureSignature))
            {
                string sigKey = id.ToString("N") + "|" + failureSignature;
                _sigCooldown[sigKey] = DateTimeOffset.UtcNow.AddSeconds(15.0);
            }
        }

        public bool IsFamilyCooling(StrategyGenome g)
        {
            if (g == null) return false;

            string key = g.Id.ToString("N") + "|" + (g.DesyncMode ?? "");
            DateTimeOffset until;
            return _familyCooldown.TryGetValue(key, out until) && until > DateTimeOffset.UtcNow;
        }

        public bool IsBlocked(Guid genomeId)
        {
            DateTimeOffset until;
            return _blockedUntil.TryGetValue(genomeId, out until) && until > DateTimeOffset.UtcNow;
        }

        public string FailureSignatureCooling(Guid genomeId, string signature)
        {
            if (string.IsNullOrEmpty(signature)) return "";

            string key = genomeId.ToString("N") + "|" + signature;
            DateTimeOffset until;
            if (_sigCooldown.TryGetValue(key, out until) && until > DateTimeOffset.UtcNow)
                return key;
            return "";
        }

        private double SampleBeta(double alpha, double beta)
        {
            if (double.IsNaN(alpha) || double.IsInfinity(alpha) || alpha <= 0) alpha = 1.0;
            if (double.IsNaN(beta) || double.IsInfinity(beta) || beta <= 0) beta = 1.0;

            double x = GammaSample(alpha);
            double y = GammaSample(beta);
            double sum = x + y;
            if (sum <= 0 || double.IsNaN(sum)) return 0.5;
            return x / sum;
        }

        private double GammaSample(double shape)
        {
            if (double.IsNaN(shape) || double.IsInfinity(shape) || shape < 1e-9)
                return 1e-9;

            if (shape < 1.0)
            {
                double u = _rng.NextDouble();
                if (u <= 0) u = 1e-12;
                return GammaSample(shape + 1.0) * Math.Pow(u, 1.0 / shape);
            }

            double d = shape - 1.0 / 3.0;
            double c = 1.0 / Math.Sqrt(9.0 * d);

            while (true)
            {
                double x = NormalSample();
                if (x <= -1.0 / c) continue;

                double v = 1.0 + c * x;
                v = v * v * v;
                double u = _rng.NextDouble();

                if (u < 1.0 - 0.0331 * x * x * x * x) return d * v;
                if (Math.Log(u) < 0.5 * x * x + d * (1.0 - v + Math.Log(v))) return d * v;
            }
        }

        private double NormalSample()
        {
            double u1 = 1.0 - _rng.NextDouble();
            double u2 = 1.0 - _rng.NextDouble();
            if (u1 <= 0) u1 = 1e-12;
            return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(Math.PI * 2.0 * u2);
        }
    }
}
