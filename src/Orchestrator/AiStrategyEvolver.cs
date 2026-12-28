using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using AutoZapret.Core;
using AutoZapret.Zapret;

namespace AutoZapret.Orchestrator
{
    /// <summary>
    /// Материализует геном эволюции в обычную стратегию каталога.
    ///
    /// В прототипе BatMaterializer писал .bat для winws. У нас стратегии —
    /// данные (StrategyStore), поэтому геном-потомок клонирует базовую
    /// стратегию и подменяет только свои параметры (desync, split-pos, ttl,
    /// repeats, fake-tls-mod). Движок и UI видят обычную стратегию с id
    /// ai.evolved.*; она не сохраняется в strategies.custom.json — её
    /// восстанавливает из ai-orchestrator.json при следующем запуске.
    /// </summary>
    public sealed class AiGenomeMaterializer
    {
        public const string StrategyPrefix = "ai.evolved.";

        private static readonly HashSet<string> ReplacedOptions = new HashSet<string>(
            StringComparer.OrdinalIgnoreCase)
        {
            "--filter-tcp", "--filter-udp", "--dpi-desync",
            "--dpi-desync-split-pos", "--dpi-desync-fake-tls-mod",
            "--dpi-desync-ttl", "--dpi-desync-autottl",
            "--dpi-desync-repeats"
            // --hostlist / --hostlist-domains намеренно НЕ заменяются:
            // у стратегии их может быть несколько, и разный вид (файл/домены)
            // означает разное; геном лишь записывает первый для подписи.
        };

        public bool EnsureStrategy(StrategyGenome g, StrategyStore store,
                                   out Strategy strategy, out string error)
        {
            strategy = null;
            error = "";

            if (g == null || store == null)
            {
                error = "нет генома или каталога стратегий";
                return false;
            }

            if (string.IsNullOrWhiteSpace(g.StrategyId))
            {
                error = "у генома нет id стратегии";
                return false;
            }

            if (g.Origin != StrategyOrigin.Evolved)
            {
                strategy = store.Find(g.StrategyId);
                if (strategy == null) error = "стратегия не найдена в каталоге: " + g.StrategyId;
                return strategy != null;
            }

            if (!string.Equals(g.Engine ?? "v1", "v1", StringComparison.OrdinalIgnoreCase))
            {
                error = "эволюция поддерживает только zapret 1 (v1)";
                return false;
            }

            if (!StrategyGenomeValidator.IsValid(g))
            {
                error = "геном не прошёл проверку";
                return false;
            }

            string baseId = string.IsNullOrEmpty(g.BaseStrategyId) ? g.StrategyId : g.BaseStrategyId;
            Strategy baseStrategy = store.Find(baseId);

            if (baseStrategy == null)
            {
                error = "базовая стратегия не найдена: " + baseId;
                return false;
            }

            Strategy clone = new Strategy
            {
                Id = g.StrategyId,
                Name = string.IsNullOrWhiteSpace(g.DisplayName) ? g.StrategyId : g.DisplayName,
                Engine = "v1",
                Note = "эволюция ИИ, поколение " + g.Generation.ToString(CultureInfo.InvariantCulture),
                Recommended = false,
                Source = "ai-evolved",
                Custom = false,
                Targets = new List<string>(baseStrategy.Targets ?? new List<string>()),
                GlobalArgs = new List<string>(baseStrategy.GlobalArgs ?? new List<string>())
            };

            for (int i = 0; i < baseStrategy.Profiles.Count; i++)
            {
                StrategyProfile src = baseStrategy.Profiles[i];
                if (src == null) continue;

                StrategyProfile copy = new StrategyProfile
                {
                    Name = src.Name ?? "",
                    Label = src.Label ?? ""
                };

                if (i == 0)
                {
                    copy.Args = ApplyGenomeToArgs(src.Args, g, out error);
                    if (error.Length > 0) return false;
                }
                else
                {
                    copy.Args = new List<string>(src.Args ?? new List<string>());
                }

                clone.Profiles.Add(copy);
            }

            if (clone.Profiles.Count == 0)
            {
                error = "у базовой стратегии нет профилей";
                return false;
            }

            store.AddOrReplace(clone);
            strategy = clone;
            return true;
        }

        public void RemoveStrategy(StrategyGenome g, StrategyStore store)
        {
            if (g == null || store == null) return;
            if (g.Origin != StrategyOrigin.Evolved) return;
            if (string.IsNullOrEmpty(g.StrategyId)) return;
            if (!g.StrategyId.StartsWith(StrategyPrefix, StringComparison.OrdinalIgnoreCase)) return;

            try { store.RemoveByIds(new[] { g.StrategyId }); } catch { }
        }

        /// <summary>
        /// Собирает аргументы первого профиля: убирает старые значения
        /// заменяемых опций и дописывает значения из генома. Остальные
        /// аргументы (фейковые файлы, seqovl, any-protocol и т.д.) сохраняются
        /// как у родителя — эволюция меняет только то, что понимает.
        /// </summary>
        public static List<string> ApplyGenomeToArgs(IReadOnlyList<string> baseArgs,
                                                     StrategyGenome g, out string error)
        {
            error = "";
            List<string> result = new List<string>();

            if (!string.IsNullOrWhiteSpace(g.FilterTcp))
                result.Add("--filter-tcp=" + g.FilterTcp.Trim());
            if (!string.IsNullOrWhiteSpace(g.FilterUdp))
                result.Add("--filter-udp=" + g.FilterUdp.Trim());

            if (baseArgs != null)
            {
                for (int i = 0; i < baseArgs.Count; i++)
                {
                    string arg = baseArgs[i] ?? "";
                    if (arg.Length == 0) continue;

                    string name, value;
                    SplitArg(arg, out name, out value);

                    // Пустой фильтр в геноме значит «не менять фильтр родителя»,
                    // а не «снять его вовсе»: иначе потомок начинает обходить
                    // весь TCP вместо 443 и ведёт себя не так, как задумано.
                    if (name == "--filter-tcp" && string.IsNullOrWhiteSpace(g.FilterTcp))
                    {
                        result.Add(arg);
                        continue;
                    }
                    if (name == "--filter-udp" && string.IsNullOrWhiteSpace(g.FilterUdp))
                    {
                        result.Add(arg);
                        continue;
                    }

                    if (name.Length > 0 && ReplacedOptions.Contains(name))
                    {
                        // опция без '=' и значение отдельным токеном
                        if (value.Length == 0 && i + 1 < baseArgs.Count &&
                            !(baseArgs[i + 1] ?? "").StartsWith("-", StringComparison.Ordinal))
                            i++;
                        continue;
                    }

                    if (arg.IndexOf('\r') >= 0 || arg.IndexOf('\n') >= 0 || arg.IndexOf('\0') >= 0)
                    {
                        error = "в аргументах стратегии недопустимый символ";
                        return new List<string>();
                    }

                    if (arg.IndexOf("--lua-desync", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        error = "v2-стратегия с Lua не эволюционируется как v1";
                        return new List<string>();
                    }

                    result.Add(arg);
                }
            }

            result.Add("--dpi-desync=" + (g.DesyncMode ?? "split").Trim());

            if (!string.IsNullOrEmpty(g.SplitPosSemantic))
                result.Add("--dpi-desync-split-pos=" + g.SplitPosSemantic.Trim().ToLowerInvariant());
            else if (g.SplitPos.HasValue)
                result.Add("--dpi-desync-split-pos=" + g.SplitPos.Value.ToString(CultureInfo.InvariantCulture));

            if (!string.IsNullOrEmpty(g.FakeTlsMod))
                result.Add("--dpi-desync-fake-tls-mod=" + g.FakeTlsMod.Trim());

            if (g.FakeTtl.HasValue)
                result.Add("--dpi-desync-ttl=" + g.FakeTtl.Value.ToString(CultureInfo.InvariantCulture));

            if (g.AutoTtl)
                result.Add(string.IsNullOrEmpty(g.AutoTtlSpec)
                    ? "--dpi-desync-autottl"
                    : "--dpi-desync-autottl=" + g.AutoTtlSpec);

            if (g.RepeatCount.HasValue)
                result.Add("--dpi-desync-repeats=" + g.RepeatCount.Value.ToString(CultureInfo.InvariantCulture));

            return result;
        }

        private static void SplitArg(string arg, out string name, out string value)
        {
            name = "";
            value = "";
            if (string.IsNullOrEmpty(arg) || !arg.StartsWith("--", StringComparison.Ordinal)) return;

            int eq = arg.IndexOf('=');
            if (eq < 0)
            {
                name = arg;
                return;
            }

            name = arg.Substring(0, eq);
            value = arg.Substring(eq + 1);
        }
    }

    /// <summary>
    /// Эволюция геномов под текущий каталог стратегий.
    ///
    /// Родители выбираются по Wilson lower bound на текущей сети (история проб),
    /// потомок получает смесь полей двух родителей + одну мутацию, проверяется
    /// валидатором и материализуется в стратегию. Дубликаты по GenomeSignature
    /// не создаются. Слабые эволюции удаляются сборщиком мусора (лимит из
    /// AiSettings) и отдельной чисткой по последней пробе.
    /// </summary>
    public sealed class StrategyEvolver
    {
        private static readonly string[] SemanticMarkers =
        {
            "host", "endhost", "midsld", "sniext", "endsld"
        };

        // Режимы и модификаторы, реально встречающиеся в каталоге winws.
        private static readonly string[] DesyncModes =
        {
            "split", "split2", "fake", "fakesplit", "fakedsplit", "disorder",
            "fakedisorder", "fakeddisorder", "hostfakesplit", "multidisorder",
            "multisplit", "fake,disorder", "fake,multisplit", "fake,fakeddisorder",
            "syndata,multisplit"
        };

        private static readonly string[] FakeTlsMods =
        {
            "none", "orig", "rand", "rnd", "rndsni", "dupsid", "padencap",
            "rnd,dupsid"
        };

        private readonly AiStrategyRegistry _registry;
        private readonly AiHistoryStore _history;
        private readonly AiGenomeMaterializer _materializer;
        private readonly Func<AiSettings> _settings;
        private readonly Random _rng;

        public StrategyEvolver(AiStrategyRegistry registry, AiHistoryStore history,
                              AiGenomeMaterializer materializer, Func<AiSettings> settings,
                              Random rng = null)
        {
            _registry = registry;
            _history = history;
            _materializer = materializer;
            _settings = settings ?? (() => new AiSettings());
            _rng = rng ?? new Random();
        }

        public StrategyGenome Evolve(NetworkFingerprintInfo net, StrategyStore store)
        {
            if (net == null || store == null) return null;

            List<StrategyGenome> all = new List<StrategyGenome>(_registry.GetActiveGenomes());
            if (all.Count < 2) return null;

            List<ProbeOutcome> outcomes = _history.LoadForNetwork(net.Hash);
            Dictionary<Guid, List<ProbeOutcome>> byGenome =
                new Dictionary<Guid, List<ProbeOutcome>>();

            foreach (ProbeOutcome o in outcomes)
            {
                List<ProbeOutcome> list;
                if (!byGenome.TryGetValue(o.GenomeId, out list))
                {
                    list = new List<ProbeOutcome>();
                    byGenome[o.GenomeId] = list;
                }
                list.Add(o);
            }

            List<ParentScore> scored = new List<ParentScore>();

            foreach (StrategyGenome g in all)
            {
                if (!string.Equals(g.Engine ?? "v1", "v1", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!HasBase(g, store)) continue;

                List<ProbeOutcome> list;
                if (!byGenome.TryGetValue(g.Id, out list)) list = new List<ProbeOutcome>();

                int successes = 0;
                foreach (ProbeOutcome o in list) if (o.Score >= 50) successes++;

                scored.Add(new ParentScore
                {
                    Genome = g,
                    Wilson = WilsonScore.LowerBound(successes, list.Count),
                    Trials = list.Count
                });
            }

            scored.Sort((a, b) =>
            {
                int cmp = b.Wilson.CompareTo(a.Wilson);
                if (cmp != 0) return cmp;
                return b.Trials.CompareTo(a.Trials);
            });

            List<StrategyGenome> parents = new List<StrategyGenome>();
            for (int i = 0; i < Math.Min(6, scored.Count); i++)
                parents.Add(scored[i].Genome);

            if (parents.Count < 2)
            {
                parents.Clear();
                List<StrategyGenome> shuffled = new List<StrategyGenome>();
                foreach (ParentScore p in scored) shuffled.Add(p.Genome);

                while (shuffled.Count > 0 && parents.Count < Math.Min(4, shuffled.Count))
                {
                    int index = _rng.Next(shuffled.Count);
                    parents.Add(shuffled[index]);
                    shuffled.RemoveAt(index);
                }
            }

            if (parents.Count < 2) return null;

            HashSet<string> knownSignatures = new HashSet<string>(StringComparer.Ordinal);
            foreach (StrategyGenome g in _registry.GetGenomes())
                knownSignatures.Add(g.Signature);

            for (int attempt = 0; attempt < 25; attempt++)
            {
                StrategyGenome a = parents[_rng.Next(parents.Count)];
                StrategyGenome b = parents[_rng.Next(parents.Count)];

                if (a.Id == b.Id && parents.Count > 1)
                {
                    int next = (parents.IndexOf(a) + 1) % parents.Count;
                    b = parents[next];
                }

                StrategyGenome child = Crossover(a, b);
                Mutate(child);
                StrategyGenomeValidator.Normalize(child);

                child.Engine = "v1";
                child.BaseStrategyId = ResolveBase(a, b, store);
                if (child.BaseStrategyId.Length == 0) continue;

                if (!StrategyGenomeValidator.IsValid(child)) continue;

                string sig = GenomeSignature.Compute(child);
                if (knownSignatures.Contains(sig)) continue;

                child.Id = Guid.NewGuid();
                child.Origin = StrategyOrigin.Evolved;
                child.Generation = _registry.GenerationCounter + 1;
                child.CreatedAt = DateTimeOffset.UtcNow;
                child.DisplayName = "AI-ev-" + child.Generation.ToString(CultureInfo.InvariantCulture) +
                                    "-" + _rng.Next(1000, 9999).ToString(CultureInfo.InvariantCulture);
                child.StrategyId = AiGenomeMaterializer.StrategyPrefix +
                                   child.Id.ToString("N").Substring(0, 10);
                child.OrchestratorEnabled = true;

                Strategy strategy;
                string error;
                if (!_materializer.EnsureStrategy(child, store, out strategy, out error))
                {
                    Log.Warn("AIO", "эволюция: стратегия не собралась (" + error + ") — попытка пропущена");
                    continue;
                }

                _registry.GenerationCounter = child.Generation;
                _registry.Upsert(child);
                Log.Info("AIO", "эволюция: " + child.DisplayName + " от " +
                                (a.StrategyId ?? "") + " + " + (b.StrategyId ?? "") +
                                " → " + child.Describe());
                GarbageCollectEvolved(store);
                _registry.Save();
                return child;
            }

            return null;
        }

        /// <summary>Удалить эволюции, последняя проба которых ниже порога,
        /// если хотя бы одна обычная стратегия этот порог на сети проходит.</summary>
        public int PurgeWeakEvolved(StrategyStore store, string networkHash, int threshold)
        {
            if (store == null) return 0;

            List<StrategyGenome> evolved = new List<StrategyGenome>();
            foreach (StrategyGenome g in _registry.GetGenomes())
                if (g.Origin == StrategyOrigin.Evolved) evolved.Add(g);

            if (evolved.Count == 0) return 0;

            List<ProbeOutcome> outcomes = _history.LoadForNetwork(networkHash);
            bool builtinPasses = false;

            foreach (ProbeOutcome o in outcomes)
            {
                StrategyGenome g = _registry.GetById(o.GenomeId);
                if (g != null && g.Origin != StrategyOrigin.Evolved && o.Score >= threshold)
                {
                    builtinPasses = true;
                    break;
                }
            }

            if (!builtinPasses) return 0;

            int removed = 0;

            foreach (StrategyGenome g in evolved)
            {
                ProbeOutcome last = null;
                foreach (ProbeOutcome o in outcomes)
                {
                    if (o.GenomeId != g.Id) continue;
                    if (last == null || o.Timestamp > last.Timestamp) last = o;
                }

                if (last == null || last.Score >= threshold) continue;

                _materializer.RemoveStrategy(g, store);
                _registry.Remove(g.Id);
                removed++;
                Log.Info("AIO", "эволюция " + g.DisplayName + " (" + last.Score +
                                "%) ниже порога " + threshold + "% — удалена");
            }

            if (removed > 0) _registry.Save();
            return removed;
        }

        public void GarbageCollectEvolved(StrategyStore store)
        {
            if (store == null) return;

            int max = Math.Max(4, _settings().MaxEvolvedStrategies);
            List<StrategyGenome> evolved = new List<StrategyGenome>();

            foreach (StrategyGenome g in _registry.GetGenomes())
                if (g.Origin == StrategyOrigin.Evolved) evolved.Add(g);

            if (evolved.Count <= max) return;

            List<ProbeOutcome> all = _history.LoadAll();
            List<ParentScore> scored = new List<ParentScore>();

            foreach (StrategyGenome g in evolved)
            {
                int successes = 0, trials = 0;
                foreach (ProbeOutcome o in all)
                {
                    if (o.GenomeId != g.Id) continue;
                    trials++;
                    if (o.Score >= 50) successes++;
                }

                scored.Add(new ParentScore
                {
                    Genome = g,
                    Wilson = WilsonScore.LowerBound(successes, trials),
                    Trials = trials
                });
            }

            scored.Sort((a, b) => a.Wilson.CompareTo(b.Wilson));

            int removeCount = evolved.Count - max;
            for (int i = 0; i < removeCount && i < scored.Count; i++)
            {
                StrategyGenome g = scored[i].Genome;
                _materializer.RemoveStrategy(g, store);
                _registry.Remove(g.Id);
            }
        }

        private bool HasBase(StrategyGenome g, StrategyStore store)
        {
            if (g.Origin != StrategyOrigin.Evolved) return store.Find(g.StrategyId) != null;

            string baseId = string.IsNullOrEmpty(g.BaseStrategyId) ? g.StrategyId : g.BaseStrategyId;
            return store.Find(baseId) != null;
        }

        private static string ResolveBase(StrategyGenome a, StrategyGenome b, StrategyStore store)
        {
            string baseA = a.Origin == StrategyOrigin.Evolved
                ? (string.IsNullOrEmpty(a.BaseStrategyId) ? a.StrategyId : a.BaseStrategyId)
                : a.StrategyId;

            if (!string.IsNullOrEmpty(baseA) && store.Find(baseA) != null) return baseA;

            string baseB = b.Origin == StrategyOrigin.Evolved
                ? (string.IsNullOrEmpty(b.BaseStrategyId) ? b.StrategyId : b.BaseStrategyId)
                : b.StrategyId;

            if (!string.IsNullOrEmpty(baseB) && store.Find(baseB) != null) return baseB;

            return "";
        }

        private StrategyGenome Crossover(StrategyGenome a, StrategyGenome b)
        {
            StrategyGenome child = new StrategyGenome
            {
                FilterTcp = Pick(a.FilterTcp, b.FilterTcp),
                FilterUdp = Pick(a.FilterUdp, b.FilterUdp),
                DesyncMode = Pick(a.DesyncMode, b.DesyncMode),
                SplitPos = PickNullable(a.SplitPos, b.SplitPos),
                SplitPosSemantic = PickNullableRef(a.SplitPosSemantic, b.SplitPosSemantic),
                FakeTtl = PickNullable(a.FakeTtl, b.FakeTtl),
                AutoTtl = _rng.Next(2) != 0 ? a.AutoTtl : b.AutoTtl,
                AutoTtlSpec = a.AutoTtl == b.AutoTtl
                    ? PickNullableRef(a.AutoTtlSpec, b.AutoTtlSpec)
                    : (a.AutoTtl ? a.AutoTtlSpec : b.AutoTtlSpec),
                FakeTlsMod = PickNullableRef(a.FakeTlsMod, b.FakeTlsMod),
                // hostlist остаётся от базовой стратегии (см. ApplyGenomeToArgs)
                Hostlist = null,
                RepeatCount = PickNullable(a.RepeatCount, b.RepeatCount),
                ExtraArgs = new List<string>(_rng.Next(2) != 0
                    ? (a.ExtraArgs ?? new List<string>())
                    : (b.ExtraArgs ?? new List<string>()))
            };

            child.ParentIds = new List<Guid> { a.Id, b.Id };
            return child;
        }

        private void Mutate(StrategyGenome g)
        {
            switch (_rng.Next(6))
            {
                case 0:
                    g.SplitPosSemantic = SemanticMarkers[_rng.Next(SemanticMarkers.Length)];
                    g.SplitPos = null;
                    break;
                case 1:
                    g.DesyncMode = DesyncModes[_rng.Next(DesyncModes.Length)];
                    break;
                case 2:
                    if (!g.FakeTtl.HasValue)
                        g.FakeTtl = 6 + _rng.Next(10);
                    else
                        g.FakeTtl = Math.Clamp(g.FakeTtl.Value + PickDelta(), 3, 48);
                    break;
                case 3:
                    g.FakeTlsMod = FakeTlsMods[_rng.Next(FakeTlsMods.Length)];
                    // fake-tls-mod имеет смысл только у fake-режимов; иначе
                    // валидатор его сотрёт и мутация пропадёт впустую
                    if (!IsFakeMode(g.DesyncMode))
                        g.DesyncMode = _rng.Next(2) == 0 ? "fakesplit" : "fakedisorder";
                    break;
                case 4:
                    g.AutoTtl = !g.AutoTtl;
                    g.AutoTtlSpec = null;
                    break;
                default:
                    if (g.SplitPosSemantic != null)
                    {
                        g.SplitPos = _rng.Next(16, 180);
                        g.SplitPosSemantic = null;
                    }
                    break;
            }
        }

        private static bool IsFakeMode(string mode)
        {
            return StrategyGenomeValidator.IsFakeDesyncMode(mode);
        }

        private int PickDelta()
        {
            int[] deltas = { 1, 2, 4, 8 };
            int value = deltas[_rng.Next(deltas.Length)];
            return _rng.Next(2) != 0 ? -value : value;
        }

        private string Pick(string a, string b)
        {
            return _rng.Next(2) != 0 ? b : a;
        }

        private T? PickNullable<T>(T? a, T? b) where T : struct
        {
            return _rng.Next(2) != 0 ? b : a;
        }

        private string PickNullableRef(string a, string b)
        {
            return _rng.Next(2) != 0 ? b : a;
        }

        private sealed class ParentScore
        {
            public StrategyGenome Genome;
            public double Wilson;
            public int Trials;
        }
    }

    internal static class StrategyGenomeDescription
    {
        public static string Describe(this StrategyGenome g)
        {
            if (g == null) return "";

            StringBuilder sb = new StringBuilder();
            sb.Append(g.DesyncMode ?? "split");

            if (!string.IsNullOrEmpty(g.SplitPosSemantic))
                sb.Append(" split-pos=").Append(g.SplitPosSemantic);
            else if (g.SplitPos.HasValue)
                sb.Append(" split-pos=").Append(g.SplitPos.Value.ToString(CultureInfo.InvariantCulture));

            if (g.FakeTtl.HasValue)
                sb.Append(" ttl=").Append(g.FakeTtl.Value.ToString(CultureInfo.InvariantCulture));
            if (g.AutoTtl) sb.Append(" autottl");
            if (!string.IsNullOrEmpty(g.FakeTlsMod)) sb.Append(" fake-tls-mod=").Append(g.FakeTlsMod);
            if (g.RepeatCount.HasValue)
                sb.Append(" repeats=").Append(g.RepeatCount.Value.ToString(CultureInfo.InvariantCulture));

            return sb.ToString();
        }
    }
}
