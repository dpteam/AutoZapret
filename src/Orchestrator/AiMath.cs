using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using AutoZapret.Core;

namespace AutoZapret.Orchestrator
{
    /// <summary>
    /// Нижняя граница Уилсона: «насколько можно верить успеху».
    ///
    /// Одна удачная проба (1/1) даёт меньше уверенности, чем десять из десяти:
    /// без поправки на число проб стратегия, случайно прошедшая один замер,
    /// навсегда обходила бы проверенную. Формула из прототипа ИИ-оркестратора;
    /// те же значения даёт <see cref="Bandit.WilsonLowerBound"/>.
    /// </summary>
    public static class WilsonScore
    {
        public static double LowerBound(int successes, int trials, double z = 1.96)
        {
            if (trials <= 0) return 0.0;

            if (successes < 0) successes = 0;
            if (successes > trials) successes = trials;

            double p = (double)successes / trials;
            double z2 = z * z;
            double denominator = 1.0 + z2 / trials;
            double centre = p + z2 / (2.0 * trials);
            double margin = z * Math.Sqrt(
                (p * (1.0 - p) + z2 / (4.0 * trials)) / trials);

            double lower = (centre - margin) / denominator;
            if (double.IsNaN(lower)) return 0.0;
            return Math.Clamp(lower, 0.0, 1.0);
        }

        public static double MeanScore(IReadOnlyList<int> scores)
        {
            if (scores == null || scores.Count == 0) return 0.0;

            double sum = 0.0;
            for (int i = 0; i < scores.Count; i++) sum += scores[i];
            return sum / scores.Count;
        }
    }

    /// <summary>
    /// Детерминированный Guid из строки: id встроенной стратегии должен
    /// переживать перезапуск и обновление каталога, иначе статистика бандита
    /// потеряет связь с геномом. SHA-256 от стабильного ключа, первые 16 байт.
    /// </summary>
    public static class StableGuid
    {
        public static Guid FromString(string input)
        {
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(input ?? ""));
            Span<byte> bytes = stackalloc byte[16];
            hash.AsSpan(0, 16).CopyTo(bytes);
            return new Guid(bytes);
        }
    }

    /// <summary>
    /// Подпись генома: два генома с одинаковыми параметрами — один и тот же
    /// вариант, даже если у них разные Guid. Используется для дедупликации
    /// при загрузке реестра и для запрета повторной эволюции в того же родича.
    /// </summary>
    public static class GenomeSignature
    {
        public static string Compute(StrategyGenome g)
        {
            if (g == null) return "";

            Dictionary<string, object> map = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "strategyId", g.StrategyId ?? "" },
                { "baseStrategyId", g.BaseStrategyId ?? "" },
                { "engine", g.Engine ?? "" },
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
                { "extra", string.Join("\u001f", g.ExtraArgs ?? new List<string>()) }
            };

            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(Json.Stringify(map)));
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
    }
}
