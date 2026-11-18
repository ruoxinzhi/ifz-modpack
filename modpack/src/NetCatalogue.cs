using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;

namespace IFZ.ModPack
{
    /// <summary>
    /// Player B's build catalogue - taken from the vanilla menu itself, not from a
    /// list of ids.
    ///
    /// Verified model (corpus): BuildingMenuCanvas.SpawnMainActions walks
    /// BuildingsDatas.BuildingMenuSectionCount / GetBuildingMenuSection(i) and
    /// builds one button per PlaceableObjectDraft in that section. The same walk
    /// here means B sees exactly the sections, entries, names, costs and build
    /// times the single-player player sees - and the same entries are *not*
    /// offered, because the vanilla menu has no placement for them either
    /// (`case PlaceableObjectType.Building: break;`).
    ///
    /// Nothing is charged here: the native site draws its own cost from B's purse.
    /// </summary>
    public static class NetCatalogue
    {
        public sealed class Entry
        {
            public int Index;
            public string Id;
            public string Name;
            public string Section;       // player-facing section title
            public string Kind;          // NetKinds.Farm / Tower / Wall / ...
            public string CostText;      // "木料 30 · 弹药 10"
            public string TimeText;      // "约 6 小时"
            public int MaxWorkers;
            public object Draft;
        }

        private static readonly List<Entry> Entries = new List<Entry>();
        private static bool _loaded;
        private static string _why = "not loaded";

        public static int Count { get { return Entries.Count; } }
        public static bool Loaded { get { return _loaded; } }
        public static string Unavailable { get { return _why; } }

        public static bool Load()
        {
            if (_loaded) return Entries.Count > 0;
            _why = "";
            try
            {
                Type datasType = ReflectionUtil.FindType("Data.Building.BuildingsDatas");
                if (datasType == null) { _why = "no BuildingsDatas"; return false; }
                PropertyInfo instance = datasType.GetProperty("Instance",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                object datas = instance == null ? null : instance.GetValue(null, null);
                if (datas == null) { _why = "no catalogue instance"; return false; }

                PropertyInfo sectionCount = datasType.GetProperty("BuildingMenuSectionCount",
                    BindingFlags.Public | BindingFlags.Instance);
                MethodInfo sectionAt = datasType.GetMethod("GetBuildingMenuSection",
                    BindingFlags.Public | BindingFlags.Instance);
                if (sectionCount == null || sectionAt == null)
                {
                    _why = "no menu sections";
                    return false;
                }

                int sections = Convert.ToInt32(sectionCount.GetValue(datas, null));
                var found = new List<Entry>();
                for (int s = 0; s < sections; s++)
                {
                    object section = sectionAt.Invoke(datas, new object[] { s });
                    if (section == null) continue;
                    Type sectionType = section.GetType();
                    object sectionId = sectionType.GetProperty("SectionId",
                        BindingFlags.Public | BindingFlags.Instance).GetValue(section, null);
                    string title = NetKinds.Section(sectionId == null ? "" : sectionId.ToString());
                    object list = sectionType.GetProperty("PlaceableObjects",
                        BindingFlags.Public | BindingFlags.Instance).GetValue(section, null);
                    IEnumerable drafts = list as IEnumerable;
                    if (drafts == null) continue;
                    foreach (object draft in drafts)
                    {
                        Entry entry = Describe(draft, title);
                        if (entry != null) found.Add(entry);
                    }
                }

                Entries.Clear();
                for (int i = 0; i < found.Count; i++)
                {
                    found[i].Index = i;
                    Entries.Add(found[i]);
                }
                _loaded = Entries.Count > 0;
                if (!_loaded) _why = "menu is empty";
                ModPackLog.Info("catalogue: " + Entries.Count + " buildable entries from the menu");
                return _loaded;
            }
            catch (Exception e)
            {
                _why = e.Message;
                return false;
            }
        }

        public static void Unload()
        {
            Entries.Clear();
            _loaded = false;
            _why = "not loaded";
        }

        private static Entry Describe(object draft, string section)
        {
            if (draft == null) return null;
            Type t = draft.GetType();
            PropertyInfo idProp = t.GetProperty("Id", BindingFlags.Public | BindingFlags.Instance);
            string id = idProp == null ? null : idProp.GetValue(draft, null) as string;
            if (string.IsNullOrEmpty(id)) return null;

            PropertyInfo typeProp = t.GetProperty("PlaceableObjectType",
                BindingFlags.Public | BindingFlags.Instance);
            object typeValue = typeProp == null ? null : typeProp.GetValue(draft, null);
            string kind = NetKinds.Of(typeValue == null ? "" : typeValue.ToString());
            if (kind == null) return null;                 // neither placeable nor adoptable

            return new Entry
            {
                Id = id,
                Name = NameOf(draft, t, id),
                Section = section,
                Kind = kind,
                CostText = CostText(draft, t),
                TimeText = TimeText(draft, t),
                MaxWorkers = IntOf(draft, t, "MaxBuildingWorkers"),
                Draft = draft
            };
        }

        /// <summary>The localized title the game itself shows for this blueprint.</summary>
        private static string NameOf(object draft, Type t, string id)
        {
            try
            {
                MethodInfo name = t.GetMethod("GetNameBuilding",
                    BindingFlags.Public | BindingFlags.Instance);
                if (name != null)
                {
                    string localized = name.Invoke(draft, null) as string;
                    if (!string.IsNullOrEmpty(localized)) return localized;
                }
            }
            catch (Exception) { }
            string raw = id.StartsWith("bld_") ? id.Substring(4) : id;
            return raw.Replace('_', ' ');
        }

        private static string CostText(object draft, Type t)
        {
            try
            {
                FieldInfo field = t.GetField("ConstructionCosts",
                    BindingFlags.Public | BindingFlags.Instance);
                object dict = field == null ? null : field.GetValue(draft);
                IEnumerable en = dict as IEnumerable;
                if (en == null) return "免费";
                var parts = new List<string>();
                foreach (object item in en)
                {
                    if (item == null) continue;
                    Type it = item.GetType();
                    object key = it.GetProperty("Key").GetValue(item, null);
                    object val = it.GetProperty("Value").GetValue(item, null);
                    float amount = val == null ? 0f : Convert.ToSingle(val, CultureInfo.InvariantCulture);
                    if (amount <= 0f) continue;
                    parts.Add(ResourceWord(key) + " " + Math.Round(amount));
                }
                return parts.Count == 0 ? "免费" : string.Join(" · ", parts.ToArray());
            }
            catch (Exception) { return "?"; }
        }

        private static string ResourceWord(object resourceData)
        {
            try
            {
                if (resourceData != null)
                {
                    PropertyInfo p = resourceData.GetType().GetProperty("ResourceType",
                        BindingFlags.Public | BindingFlags.Instance);
                    object id = p == null ? null : p.GetValue(resourceData, null);
                    if (id != null) return NetTreasury.Word(id.ToString());
                }
            }
            catch (Exception) { }
            return "材料";
        }

        private static string TimeText(object draft, Type t)
        {
            try
            {
                PropertyInfo p = t.GetProperty("BuildingTimeGts",
                    BindingFlags.Public | BindingFlags.Instance);
                if (p == null) return "";
                float gts = Convert.ToSingle(p.GetValue(draft, null), CultureInfo.InvariantCulture);
                if (gts <= 0f) return "";
                float hours = gts / HourLength();
                if (hours < 1f) return "约 1 小时内";
                return "约 " + Math.Round(hours) + " 小时";
            }
            catch (Exception) { return ""; }
        }

        private static float HourLength()
        {
            try
            {
                Type tc = ReflectionUtil.FindType("Controllers.Time.TimeController");
                if (tc != null)
                {
                    PropertyInfo p = tc.GetProperty("HourLengthInGts",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    if (p != null) return Math.Max(1f, Convert.ToSingle(p.GetValue(null, null)));
                    FieldInfo f = tc.GetField("HourLengthInGts",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    if (f != null) return Math.Max(1f, Convert.ToSingle(f.GetValue(null)));
                }
            }
            catch (Exception) { }
            return 3600f;
        }

        private static int IntOf(object draft, Type t, string name)
        {
            try
            {
                PropertyInfo p = t.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
                if (p == null) return 0;
                object v = p.GetValue(draft, null);
                return v == null ? 0 : Convert.ToInt32(v, CultureInfo.InvariantCulture);
            }
            catch (Exception) { return 0; }
        }

        // ------------------------------------------------------- presentation

        public static Entry At(int index)
        {
            if (index < 0 || index >= Entries.Count) return null;
            return Entries[index];
        }

        public static int Find(string query)
        {
            if (string.IsNullOrEmpty(query)) return -1;
            for (int i = 0; i < Entries.Count; i++)
                if (Entries[i].Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                    return i;
            for (int i = 0; i < Entries.Count; i++)
                if (Entries[i].Id.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                    return i;
            return -1;
        }

        /// <summary>One menu page as player-facing text, grouped by section.</summary>
        public static List<string> Page(int offset, int perPage)
        {
            var lines = new List<string>();
            if (Entries.Count == 0)
            {
                lines.Add("建筑目录未载入（" + _why + "）");
                return lines;
            }
            if (perPage <= 0) perPage = 10;
            if (offset < 0) offset = 0;
            if (offset >= Entries.Count) offset = 0;
            int end = Math.Min(Entries.Count, offset + perPage);
            string lastSection = null;
            for (int i = offset; i < end; i++)
            {
                Entry e = Entries[i];
                if (e.Section != lastSection)
                {
                    lines.Add("【" + e.Section + "】");
                    lastSection = e.Section;
                }
                var sb = new System.Text.StringBuilder();
                sb.Append(i + 1).Append(". ").Append(e.Name);
                if (e.CostText.Length > 0) sb.Append("　").Append(e.CostText);
                if (e.TimeText.Length > 0) sb.Append("　").Append(e.TimeText);
                if (e.MaxWorkers > 0) sb.Append("　可派 ").Append(e.MaxWorkers).Append(" 人");
                lines.Add(sb.ToString());
            }
            lines.Add("第 " + (offset + 1) + "-" + end + " / " + Entries.Count
                      + " 项　[ ] 翻页　回车选取");
            return lines;
        }
    }
}
