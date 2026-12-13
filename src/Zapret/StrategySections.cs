using System;
using System.Collections.Generic;
using System.IO;
using AutoZapret.Core;

namespace AutoZapret.Zapret
{
    /// <summary>
    /// Секция каталога: «только YouTube», «только Discord».
    ///
    /// ЗАЧЕМ ОТДЕЛЬНАЯ СЕКЦИЯ, А НЕ ПРОСТО ФИЛЬТР ПО targets.
    /// Общий обход (`flowseal.general*`) — компромисс по определению: у него
    /// цели `youtube,discord,games` сразу. То, что пробивает googlevideo с его
    /// сотнями CDN-хостов и QUIC, обычно ломает или замедляет остальное,
    /// поэтому смешивать их в одном списке значит терять оба.
    ///
    /// ПОЧЕМУ АРГУМЕНТОВ ЗДЕСЬ НЕТ. Секция — это ОПИСАНИЕ, какие уже
    /// существующие стратегии показать и чем их мерить. Стратегии живут в
    /// `strategies.v1.json`, где их видят `check-options.js`,
    /// `audit-strategies.js` и `check-artifact.js`. Второй файл с аргументами
    /// выпал бы из всех трёх проверок — и стратегия «есть», а `--dry-run` её
    /// не видел.
    /// </summary>
    public sealed class StrategySection
    {
        public string Id = "";
        public string Title = "";
        public string Note = "";
        public string Engine = "v1";

        /// <summary>Цели, которые эта секция закрывает (`youtube`, `discord`).</summary>
        public List<string> Targets = new List<string>();

        /// <summary>Стратегия попадает в секцию, если её targets пересекаются с этим.</summary>
        public List<string> IncludeTargets = new List<string>();

        /// <summary>
        /// И наоборот: если у стратегии есть хоть одна из этих целей — она общая
        /// и в узкую секцию не идёт. Без этого правила в «YouTube» попадали бы
        /// все 113 записей с целью youtube, включая 67 компромиссных general.
        /// </summary>
        public List<string> ExcludeTargets = new List<string>();

        /// <summary>Что показывать первым. Это не «единственные», а «лучшие из».</summary>
        public List<string> Curated = new List<string>();

        /// <summary>Список доменов секции (`${LISTS}/...`), если он у неё свой.</summary>
        public string Hostlist = "";

        /// <summary>Чем мерить: узкие цели секции, а не общий набор.</summary>
        public List<string> ProbeTargets = new List<string>();

        public bool Matches(Strategy s)
        {
            if (s == null) return false;

            bool included = false;

            List<string> want = IncludeTargets.Count > 0 ? IncludeTargets : Targets;

            for (int i = 0; i < want.Count && !included; i++)
                included = Has(s, want[i]);

            if (!included) return false;

            for (int i = 0; i < ExcludeTargets.Count; i++)
                if (Has(s, ExcludeTargets[i])) return false;

            return true;
        }

        private static bool Has(Strategy s, string target)
        {
            if (string.IsNullOrEmpty(target)) return false;

            for (int i = 0; i < s.Targets.Count; i++)
                if (string.Equals(s.Targets[i], target, StringComparison.OrdinalIgnoreCase)) return true;

            return false;
        }
    }

    /// <summary>Чтение и разбор `assets/strategies/youtube.json`.</summary>
    public static class StrategySections
    {
        /// <summary>Версия формата id. Та же дисциплина, что у кэша стратегий.</summary>
        public const int IdFormat = 2;

        /// <summary>Путь по умолчанию.</summary>
        public static string DefaultPath
        {
            get { return Path.Combine(Paths.StrategiesDir, "youtube.json"); }
        }

        /// <summary>
        /// Прочитать файл. Отсутствие файла — не ошибка: секции просто выключены,
        /// и UI не должен показывать пустую карточку.
        /// </summary>
        public static List<StrategySection> Load(string path)
        {
            List<StrategySection> result = new List<StrategySection>();

            string text = AtomicFile.ReadAllTextOrNull(path);

            if (text == null) return result;

            Dictionary<string, object> root = Json.ParseObjectSafe(text);

            if (root == null)
            {
                Log.Warn("WINWS", "секции стратегий: файл не разобрался: " + Path.GetFileName(path));
                return result;
            }

            int idFormat = Json.GetInt(root, "idFormat", 0);

            if (idFormat != IdFormat)
            {
                // Молча взять «как получится» нельзя: формат id у секций и у
                // стратегий связан — иначе curated указывал бы в пустоту, а
                // секция выглядела бы пустой при живом каталоге.
                Log.Warn("WINWS", "секции стратегий: idFormat " + idFormat +
                                  " != " + IdFormat + ", секции отключены");
                return result;
            }

            List<object> list = Json.GetArray(root, "sections");

            if (list == null) return result;

            foreach (object item in list)
            {
                Dictionary<string, object> map = item as Dictionary<string, object>;
                if (map == null) continue;

                StrategySection sec = new StrategySection();

                sec.Id = Json.GetString(map, "id", "");
                if (string.IsNullOrEmpty(sec.Id)) continue;

                sec.Title = Json.GetString(map, "title", sec.Id);
                sec.Note = Json.GetString(map, "note", "");
                sec.Engine = Json.GetString(map, "engine", "v1");
                sec.Hostlist = Json.GetString(map, "hostlist", "");

                sec.Targets = ReadStrings(map, "targets");
                sec.Curated = ReadStrings(map, "curated");
                sec.ProbeTargets = ReadStrings(map, "probeTargets");

                Dictionary<string, object> include = Json.GetObject(map, "include");

                if (include != null)
                {
                    sec.IncludeTargets = ReadStrings(include, "targets");
                    sec.ExcludeTargets = ReadStrings(include, "excludeTargets");
                }

                result.Add(sec);
            }

            Log.Info("WINWS", "секции стратегий: " + result.Count + " из " + Path.GetFileName(path));

            return result;
        }

        /// <summary>Стратегии секции — по правилу include/exclude, в порядке каталога.</summary>
        public static List<Strategy> ForSection(StrategySection section, IEnumerable<Strategy> all)
        {
            List<Strategy> result = new List<Strategy>();

            if (section == null || all == null) return result;

            foreach (Strategy s in all)
            {
                if (!string.Equals(s.Engine, section.Engine, StringComparison.OrdinalIgnoreCase)) continue;

                if (section.Matches(s)) result.Add(s);
            }

            return result;
        }

        /// <summary>
        /// Порядок показа: сначала `curated` в том порядке, как записано, потом
        /// остальные по алфавиту. Выдуманный id молча пропускается — но его
        /// отсутствие ловит selftest, чтобы это не осталось незамеченным.
        /// </summary>
        public static List<Strategy> OrderForDisplay(StrategySection section, List<Strategy> items)
        {
            List<Strategy> result = new List<Strategy>();

            if (section == null || items == null) return result;

            Dictionary<string, Strategy> byId =
                new Dictionary<string, Strategy>(StringComparer.OrdinalIgnoreCase);

            foreach (Strategy s in items) byId[s.Id] = s;

            for (int i = 0; i < section.Curated.Count; i++)
            {
                Strategy s;
                if (byId.TryGetValue(section.Curated[i], out s) && !result.Contains(s)) result.Add(s);
            }

            List<Strategy> rest = new List<Strategy>();

            foreach (Strategy s in items)
                if (!result.Contains(s)) rest.Add(s);

            rest.Sort((a, b) => string.Compare(a.Id, b.Id, StringComparison.OrdinalIgnoreCase));

            result.AddRange(rest);

            return result;
        }

        private static List<string> ReadStrings(Dictionary<string, object> map, string key)
        {
            List<string> result = new List<string>();

            List<object> list = Json.GetArray(map, key);

            if (list == null) return result;

            foreach (object item in list)
            {
                string s = item as string;
                if (!string.IsNullOrEmpty(s)) result.Add(s.Trim());
            }

            return result;
        }
    }
}
