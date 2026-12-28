using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace AutoZapret.Orchestrator
{
    public enum StrategyOrigin
    {
        Builtin,
        Evolved,
        Manual
    }

    /// <summary>
    /// Геном стратегии — то, что знает ИИ-оркестратор об одном варианте обхода.
    ///
    /// В прототипе это был самостоятельный набор параметров winws. В нашем
    /// приложении стратегии уже лежат данными в каталоге (Flowseal, StressOzz,
    /// свои). Поэтому для встроенной стратегии геном — это обёртка над её id
    /// с разобранными параметрами (для рейтинга и эволюции), а эволюционировавший
    /// геном хранит ссылку на родительский шаблон <see cref="BaseStrategyId"/>
    /// и мутировавшие параметры. Материализует его <see cref="AiGenomeMaterializer"/>
    /// в обычную <see cref="Zapret.Strategy"/> — движок не отличает её от прочих.
    /// </summary>
    public sealed class StrategyGenome
    {
        public Guid Id = Guid.NewGuid();

        /// <summary>Id стратегии в каталоге (для эволюции — ai.evolved.*).</summary>
        public string StrategyId = "";

        /// <summary>Движок стратегии: v1 (winws). v2/Lua эволюцией не трогаем.</summary>
        public string Engine = "v1";

        /// <summary>Для эволюции: id базовой стратегии, с которой снят шаблон.</summary>
        public string BaseStrategyId = "";

        public List<Guid> ParentIds = new List<Guid>();
        public int Generation;
        public StrategyOrigin Origin = StrategyOrigin.Builtin;

        public string FilterTcp = "";
        public string FilterUdp = "";
        public string DesyncMode = "split";
        public int? SplitPos;
        public string SplitPosSemantic;
        public int? FakeTtl;
        public bool AutoTtl;

        /// <summary>Значение autottl после '=' (например "2:2-12"). Пусто — голый флаг.</summary>
        public string AutoTtlSpec;
        public string FakeTlsMod;
        public string Hostlist;
        public int? RepeatCount;
        public List<string> ExtraArgs = new List<string>();

        public string DisplayName = "";
        public DateTimeOffset CreatedAt = DateTimeOffset.UtcNow;
        public bool OrchestratorEnabled = true;
        public int? LastVerificationScore;
        public DateTimeOffset? LastVerifiedAt;

        public string Signature { get { return GenomeSignature.Compute(this); } }
    }

    public sealed class BanditStateEntry
    {
        public Guid GenomeId;
        public string NetworkHash = "";
        public double Alpha = 1.0;
        public double Beta = 1.0;
    }

    public sealed class AiStrategyPersistedModel
    {
        public List<StrategyGenome> Genomes = new List<StrategyGenome>();
        public List<BanditStateEntry> Bandit = new List<BanditStateEntry>();
        public int GenerationCounter;
        public List<string> SeenNetworkHashes = new List<string>();
    }

    /// <summary>Результат одной пробы стратегии для истории ИИ.</summary>
    public sealed class ProbeOutcome
    {
        public Guid GenomeId;
        public string NetworkHash = "";
        public DateTimeOffset Timestamp = DateTimeOffset.UtcNow;
        public int Score;
        public double SuccessRate;
        public double AvgLatencyMs;
        public bool ProcessStable;
        public List<string> FailedTargetKeys = new List<string>();
        public string FailureSignature;
    }

    /// <summary>Ограничения настройки эволюции и бандита (аналог AiSettings прототипа).</summary>
    public sealed class AiSettings
    {
        public int ExplorationRatePermil = 100;
        public int MaxEvolvedStrategies = 8;
        public int MinProbesBeforeEvolve = 5;
        public int EvolutionIntervalMinutes = 60;
        public int KeepHistoryDays = 30;
        public int AutoDeleteBelowScore = 25;
    }

    public static class StrategyGenomeValidator
    {
        // Отдельные режимы, из которых winws собирает составные через запятую:
        // "fake,disorder", "syndata,multisplit" и т.д. Список — по каталогу,
        // а не по памяти: иначе валидатор выбросит рабочую стратегию.
        private static readonly HashSet<string> KnownModeTokens = new HashSet<string>(
            StringComparer.OrdinalIgnoreCase)
        {
            "split", "split2", "fake", "fakesplit", "fakedsplit", "disorder",
            "fakedisorder", "fakeddisorder", "hostfakesplit", "multidisorder",
            "multisplit", "syndata", "tamper", "oob", "wsize", "udplen",
            "uppersni", "ipfrag1", "ipfrag2"
        };

        public static bool IsValidDesyncMode(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return false;
            if (raw.Length > 80) return false;

            string mode = raw.Trim().ToLowerInvariant();
            if (mode.IndexOfAny(new[] { '\r', '\n', ' ', '\t', '"' }) >= 0) return false;

            string[] tokens = mode.Split(',');
            if (tokens.Length == 0) return false;

            foreach (string token in tokens)
                if (token.Length == 0 || !KnownModeTokens.Contains(token)) return false;

            return true;
        }

        public static bool IsFakeDesyncMode(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return false;

            foreach (string token in raw.Trim().ToLowerInvariant().Split(','))
                if (token.IndexOf("fake", StringComparison.Ordinal) >= 0) return true;

            return false;
        }

        /// <summary>
        /// Допустимая запись позиции разреза: число, метка (midsld), смещение
        /// (host+5) и их список через запятую — ровно то, что понимает winws.
        /// </summary>
        public static bool IsValidSplitPosSemantic(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return false;
            if (raw.Length > 160) return false;

            string value = raw.Trim().ToLowerInvariant();
            if (HasControlChars(value)) return false;

            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                bool ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') ||
                          c == ',' || c == '+' || c == '-' || c == '.';
                if (!ok) return false;
            }

            return true;
        }

        public static bool IsValid(StrategyGenome g)
        {
            if (g == null) return false;
            if (!IsValidDesyncMode(g.DesyncMode)) return false;

            if (!string.IsNullOrEmpty(g.FakeTlsMod) && !IsFakeDesyncMode(g.DesyncMode))
                return false;

            if (!string.IsNullOrEmpty(g.FakeTlsMod) && HasControlChars(g.FakeTlsMod))
                return false;

            if (!string.IsNullOrWhiteSpace(g.StrategyId) && HasControlChars(g.StrategyId))
                return false;

            if (g.FakeTtl.HasValue && (g.FakeTtl.Value < 1 || g.FakeTtl.Value > 128))
                return false;

            if (g.RepeatCount.HasValue && (g.RepeatCount.Value < 1 || g.RepeatCount.Value > 16))
                return false;

            if (g.SplitPos.HasValue && (g.SplitPos.Value < 1 || g.SplitPos.Value > 4096))
                return false;

            if (!string.IsNullOrEmpty(g.SplitPosSemantic) &&
                !IsValidSplitPosSemantic(g.SplitPosSemantic))
                return false;

            if (!string.IsNullOrEmpty(g.AutoTtlSpec))
            {
                for (int i = 0; i < g.AutoTtlSpec.Length; i++)
                {
                    char c = g.AutoTtlSpec[i];
                    bool ok = (c >= '0' && c <= '9') || c == ':' || c == '-' || c == ',';
                    if (!ok) return false;
                }
            }

            if (!string.IsNullOrWhiteSpace(g.FilterTcp) && HasControlChars(g.FilterTcp)) return false;
            if (!string.IsNullOrWhiteSpace(g.FilterUdp) && HasControlChars(g.FilterUdp)) return false;
            if (!string.IsNullOrWhiteSpace(g.Hostlist) && HasControlChars(g.Hostlist)) return false;

            return true;
        }

        public static void Normalize(StrategyGenome g)
        {
            if (g == null) return;

            g.DesyncMode = (g.DesyncMode ?? "").Trim().ToLowerInvariant();
            g.FilterTcp = (g.FilterTcp ?? "").Trim();
            g.FilterUdp = (g.FilterUdp ?? "").Trim();
            g.Engine = (g.Engine ?? "v1").Trim().ToLowerInvariant();
            g.StrategyId = (g.StrategyId ?? "").Trim();
            g.BaseStrategyId = (g.BaseStrategyId ?? "").Trim();
            g.DisplayName = (g.DisplayName ?? "").Trim();
            g.FakeTlsMod = string.IsNullOrWhiteSpace(g.FakeTlsMod) ? null : g.FakeTlsMod.Trim();
            g.Hostlist = string.IsNullOrWhiteSpace(g.Hostlist) ? null : g.Hostlist.Trim();
            g.SplitPosSemantic = string.IsNullOrWhiteSpace(g.SplitPosSemantic)
                ? null
                : g.SplitPosSemantic.Trim().ToLowerInvariant();
            g.AutoTtlSpec = string.IsNullOrWhiteSpace(g.AutoTtlSpec)
                ? null
                : g.AutoTtlSpec.Trim();

            if (g.ExtraArgs == null) g.ExtraArgs = new List<string>();

            if (!string.IsNullOrEmpty(g.FakeTlsMod) && !IsFakeDesyncMode(g.DesyncMode ?? ""))
                g.FakeTlsMod = null;

            if (!string.IsNullOrEmpty(g.FakeTlsMod) && HasControlChars(g.FakeTlsMod))
                g.FakeTlsMod = null;

            if (g.FakeTtl.HasValue && (g.FakeTtl.Value < 1 || g.FakeTtl.Value > 128))
                g.FakeTtl = null;

            if (g.RepeatCount.HasValue && (g.RepeatCount.Value < 1 || g.RepeatCount.Value > 16))
                g.RepeatCount = null;

            if (g.SplitPos.HasValue && (g.SplitPos.Value < 1 || g.SplitPos.Value > 4096))
                g.SplitPos = null;

            if (g.SplitPosSemantic != null && !IsValidSplitPosSemantic(g.SplitPosSemantic))
                g.SplitPosSemantic = null;

            if (!g.AutoTtl)
            {
                g.AutoTtlSpec = null;
            }
            else if (string.IsNullOrEmpty(g.AutoTtlSpec))
            {
                g.AutoTtlSpec = null;
            }
            else
            {
                bool specOk = g.AutoTtlSpec.Length <= 40;
                for (int i = 0; specOk && i < g.AutoTtlSpec.Length; i++)
                {
                    char c = g.AutoTtlSpec[i];
                    specOk = (c >= '0' && c <= '9') || c == ':' || c == '-' || c == ',';
                }
                if (!specOk) g.AutoTtlSpec = null;
            }
        }

        public static StrategyGenome Clone(StrategyGenome g)
        {
            if (g == null) return null;

            StrategyGenome copy = new StrategyGenome
            {
                Id = Guid.NewGuid(),
                StrategyId = g.StrategyId ?? "",
                Engine = g.Engine ?? "v1",
                BaseStrategyId = g.BaseStrategyId ?? "",
                ParentIds = new List<Guid>(g.ParentIds ?? new List<Guid>()),
                Generation = g.Generation,
                Origin = g.Origin,
                FilterTcp = g.FilterTcp ?? "",
                FilterUdp = g.FilterUdp ?? "",
                DesyncMode = g.DesyncMode ?? "split",
                SplitPos = g.SplitPos,
                SplitPosSemantic = g.SplitPosSemantic,
                FakeTtl = g.FakeTtl,
                AutoTtl = g.AutoTtl,
                AutoTtlSpec = g.AutoTtlSpec,
                FakeTlsMod = g.FakeTlsMod,
                Hostlist = g.Hostlist,
                RepeatCount = g.RepeatCount,
                ExtraArgs = new List<string>(g.ExtraArgs ?? new List<string>()),
                DisplayName = g.DisplayName ?? "",
                CreatedAt = DateTimeOffset.UtcNow,
                OrchestratorEnabled = g.OrchestratorEnabled,
                LastVerificationScore = g.LastVerificationScore,
                LastVerifiedAt = g.LastVerifiedAt
            };
            return copy;
        }

        private static bool HasControlChars(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\r' || c == '\n' || c == '\0' || c == '"') return true;
            }
            return false;
        }
    }

    /// <summary>
    /// Разбор существующей стратегии каталога в геном и обратные правила
    /// для имён. Нужен, чтобы 150 готовых стратегий сразу стали участниками
    /// ИИ-оркестратора без ручного описания.
    /// </summary>
    public static class StrategyGenomeFactory
    {
        public static StrategyGenome FromStrategy(Zapret.Strategy s)
        {
            StrategyGenome g = new StrategyGenome
            {
                Id = StableGuid.FromString("strategy:" + (s.Engine ?? "v1") + ":" + (s.Id ?? "")),
                StrategyId = s.Id ?? "",
                Engine = s.Engine ?? "v1",
                Origin = s.Custom ? StrategyOrigin.Manual : StrategyOrigin.Builtin,
                DisplayName = string.IsNullOrWhiteSpace(s.Name) ? (s.Id ?? "") : s.Name,
                OrchestratorEnabled = true,
                CreatedAt = DateTimeOffset.UtcNow
            };

            if (s.Profiles != null && s.Profiles.Count > 0 && s.Profiles[0] != null)
            {
                List<string> args = s.Profiles[0].Args ?? new List<string>();
                g.ExtraArgs = new List<string>();

                for (int i = 0; i < args.Count; i++)
                {
                    string arg = args[i] ?? "";
                    string name, value;
                    SplitArg(arg, out name, out value);

                    if (name.Length == 0)
                    {
                        g.ExtraArgs.Add(arg);
                        continue;
                    }

                    if (name == "--filter-tcp")
                    {
                        if (value.Length == 0 && i + 1 < args.Count) value = args[++i];
                        g.FilterTcp = value;
                    }
                    else if (name == "--filter-udp")
                    {
                        if (value.Length == 0 && i + 1 < args.Count) value = args[++i];
                        g.FilterUdp = value;
                    }
                    else if (name == "--dpi-desync")
                    {
                        if (value.Length == 0 && i + 1 < args.Count) value = args[++i];
                        if (value.Length > 0) g.DesyncMode = value;
                    }
                    else if (name == "--dpi-desync-split-pos")
                    {
                        if (value.Length == 0 && i + 1 < args.Count) value = args[++i];
                        ApplySplitPos(g, value);
                    }
                    else if (name == "--dpi-desync-fake-tls-mod")
                    {
                        if (value.Length == 0 && i + 1 < args.Count) value = args[++i];
                        g.FakeTlsMod = value.Length > 0 ? value : null;
                    }
                    else if (name == "--dpi-desync-ttl")
                    {
                        if (value.Length == 0 && i + 1 < args.Count) value = args[++i];
                        int ttl;
                        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out ttl))
                            g.FakeTtl = ttl;
                    }
                    else if (name == "--dpi-desync-autottl")
                    {
                        if (value.Length == 0 && i + 1 < args.Count && !args[i + 1].StartsWith("-", StringComparison.Ordinal))
                            value = args[++i];
                        g.AutoTtl = true;
                        if (value == "0" || value.Equals("false", StringComparison.OrdinalIgnoreCase))
                        {
                            g.AutoTtl = false;
                            g.AutoTtlSpec = null;
                        }
                        else
                        {
                            g.AutoTtlSpec = value.Length > 0 ? value : null;
                        }
                    }
                    else if (name == "--hostlist" || name == "--hostlist-domains")
                    {
                        if (value.Length == 0 && i + 1 < args.Count) value = args[++i];
                        g.Hostlist = value.Length > 0 ? value : null;
                    }
                    else if (name == "--dpi-desync-repeats")
                    {
                        if (value.Length == 0 && i + 1 < args.Count) value = args[++i];
                        int repeats;
                        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out repeats))
                            g.RepeatCount = repeats;
                    }
                    else
                    {
                        g.ExtraArgs.Add(arg);
                    }
                }
            }

            StrategyGenomeValidator.Normalize(g);
            return g;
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

        private static void ApplySplitPos(StrategyGenome g, string value)
        {
            if (string.IsNullOrEmpty(value)) return;

            int pos;
            if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out pos))
            {
                g.SplitPos = pos;
                g.SplitPosSemantic = null;
                return;
            }

            g.SplitPos = null;
            g.SplitPosSemantic = value.Trim().ToLowerInvariant();
        }
    }

    /// <summary>Отпечаток сети с человекочитаемой меткой (адаптация прототипа).</summary>
    public sealed class NetworkFingerprintInfo
    {
        public string Hash = "";
        public string Label = "";
        public string Transport = "";
        public string GatewayIp = "";
        public List<string> DnsServers = new List<string>();
        public string LocalSubnet = "";
        public DateTimeOffset CapturedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Собирает отпечаток сети: интерфейс, шлюз, DNS, подсеть — для метки
    /// и для пояснения, к какой сети относится статистика. Хэш берётся из
    /// существующего <see cref="Diag.NetworkFingerprint.Hash"/>, поэтому старые
    /// scores.json и baseline.json остаются совместимыми.
    /// </summary>
    public sealed class NetworkFingerprintProvider
    {
        public NetworkFingerprintInfo Capture()
        {
            NetworkFingerprintInfo fp = new NetworkFingerprintInfo();
            fp.Hash = Diag.NetworkFingerprint.Hash();

            List<string> labels = new List<string>();
            SortedSet<string> dns = new SortedSet<string>(StringComparer.Ordinal);
            SortedSet<string> subnets = new SortedSet<string>(StringComparer.Ordinal);

            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                    IPInterfaceProperties props = ni.GetIPProperties();
                    bool hasIpv4 = false;

                    foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        hasIpv4 = true;

                        int prefix = ua.PrefixLength;
                        if (prefix <= 0 || prefix > 32) prefix = 24;
                        subnets.Add(ua.Address + "/" + prefix.ToString(CultureInfo.InvariantCulture));
                    }

                    if (!hasIpv4) continue;

                    fp.Transport = ni.NetworkInterfaceType.ToString();
                    labels.Add(fp.Transport);

                    foreach (GatewayIPAddressInformation gw in props.GatewayAddresses)
                    {
                        if (gw.Address == null || gw.Address.AddressFamily != AddressFamily.InterNetwork)
                            continue;

                        string gateway = gw.Address.ToString();
                        if (gateway == "0.0.0.0") continue;

                        fp.GatewayIp = gateway;
                        labels.Add(gateway);
                        break;
                    }

                    foreach (IPAddress dnsAddress in props.DnsAddresses)
                    {
                        if (dnsAddress.AddressFamily == AddressFamily.InterNetwork)
                            dns.Add(dnsAddress.ToString());
                    }
                }
            }
            catch { }

            fp.DnsServers = new List<string>(dns);
            fp.LocalSubnet = string.Join(",", subnets);

            if (fp.GatewayIp.Length > 0)
                fp.Label = string.Join(" · ", Distinct(labels));
            else if (!string.IsNullOrEmpty(fp.Transport))
                fp.Label = fp.Transport;
            else
                fp.Label = "Сеть";

            return fp;
        }

        private static List<string> Distinct(List<string> items)
        {
            List<string> result = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string item in items)
                if (!string.IsNullOrEmpty(item) && seen.Add(item)) result.Add(item);

            return result;
        }
    }
}
