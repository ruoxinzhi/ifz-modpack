using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;

namespace IFZ.ModPack
{
    /// <summary>
    /// Player B's purse.
    ///
    /// Verified model (corpus): the payer of a construction site is not a global
    /// singleton - it is injected per structure:
    ///   ConstructingState(.., StockroomsController ..)  ->  Enter()
    ///     -> Structure.InitializeBuildWork(_stockroomsController)
    ///        -> new BuildStructureWork(structure, GetBuildCost(), GetTimeToBuild(),
    ///                                  stockroomsController, ..)
    /// and the same controller is the sink for production
    /// (ProductionWork(.., StockroomsController ..) -> VirtualResourcesContainer).
    ///
    /// So a second colony needs nothing more than its own StockroomsController.
    /// We build one as a shell (uninitialized instance + two native
    /// MainResourcesContainers) so it owns real capacity, real crates and real
    /// TryRemoveResource/AddResource semantics, and no side effects on the host's
    /// controllers.
    ///
    /// When the game is not running (offline harness) the same surface is backed
    /// by a plain ledger. <see cref="Native"/> tells the two apart, so nothing
    /// silently pretends to be native.
    /// </summary>
    public static class NetTreasury
    {
        /// <summary>Starting stock of a fresh colony, in native units.</summary>
        private static readonly string[] Ids =
        {
            "res_food_rations", "res_ammo", "res_wood", "res_fuel", "res_medicines"
        };
        private static readonly float[] Start = { 200f, 120f, 150f, 60f, 10f };

        /// <summary>Crates available to B. One crate holds one resource stack.</summary>
        public static int CapacityCrates = 16;

        private static readonly Dictionary<string, float> Ledger = new Dictionary<string, float>();
        private static bool _native;
        private static object _purse;          // StockroomsController shell
        private static object _container;      // MainResourcesContainer
        private static object _virtual;        // MainResourcesContainer (production buffer)
        private static Type _resourceIdType;
        private static MethodInfo _getQuantity;
        private static MethodInfo _tryRemove;
        private static MethodInfo _add;
        private static MethodInfo _forceAdd;
        private static PropertyInfo _spaceLeft;
        private static MethodInfo _tryAddStockroom;
        private static string _why = "not bound";

        /// <summary>True when the purse is backed by native containers.</summary>
        public static bool Native { get { return _native; } }

        /// <summary>The StockroomsController shell to inject into B's structures.</summary>
        public static object Purse { get { return _purse; } }

        /// <summary>Why the native purse is unavailable (for the ready log).</summary>
        public static string Unavailable { get { return _why; } }

        // ------------------------------------------------------------- binding

        public static bool Bind()
        {
            _why = "";
            try
            {
                Type stockrooms = ReflectionUtil.FindType("Controllers.StockroomsController");
                Type containerType = ReflectionUtil.FindType(
                    "Gameplay.GameResources.MainResourcesContainer");
                _resourceIdType = ReflectionUtil.FindType("Gameplay.GameResources.ResourceID");
                Type charactersConfig = FindType(new[]
                {
                    "CharactersConfig", "Gameplay.Units.CharactersConfig",
                    "JutsuGamesConfig.Runtime.CharactersConfig"
                });
                Type foodConfig = FindType(new[]
                {
                    "FoodConsumingConfig", "Gameplay.GameResources.FoodConsumingConfig",
                    "JutsuGamesConfig.Runtime.FoodConsumingConfig"
                });
                if (stockrooms == null) { _why = "no StockroomsController"; return false; }
                if (containerType == null) { _why = "no MainResourcesContainer"; return false; }
                if (_resourceIdType == null) { _why = "no ResourceID"; return false; }

                object cc = charactersConfig == null ? null : Config(charactersConfig);
                object fc = foodConfig == null ? null : Config(foodConfig);
                if (cc == null || fc == null)
                {
                    _why = "configs unavailable";
                    return false;
                }

                _container = NewContainer(containerType, cc, fc);
                _virtual = NewContainer(containerType, cc, fc);
                if (_container == null || _virtual == null)
                {
                    _why = "container construction failed";
                    return false;
                }
                _purse = FormatterServices.GetUninitializedObject(stockrooms);
                SetBacking(_purse, "Container", _container);
                SetBacking(_purse, "VirtualResourcesContainer", _virtual);

                _getQuantity = containerType.GetMethod("GetResourceQuantity",
                    BindingFlags.Public | BindingFlags.Instance);
                _forceAdd = FindAdd(containerType, "ForceAddResource");
                _add = FindAdd(containerType, "AddResource") ?? _forceAdd;
                _tryRemove = containerType.GetMethod("TryRemoveResource",
                    BindingFlags.Public | BindingFlags.Instance, null,
                    new[] { _resourceIdType, typeof(float), typeof(bool) }, null);
                _spaceLeft = containerType.GetProperty("SpaceLeftInCrates",
                    BindingFlags.Public | BindingFlags.Instance);

                _tryAddStockroom = stockrooms.GetMethod("TryAddStockroom",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                PrepareCollections(stockrooms);

                _native = _getQuantity != null && _tryRemove != null && _add != null;
                if (!_native)
                {
                    _why = "container API incomplete";
                    return false;
                }
                ModPackLog.Info("treasury: native purse ready (" + CapacityCrates + " crates)");
                return true;
            }
            catch (Exception e)
            {
                _why = e.Message;
                _native = false;
                return false;
            }
        }

        /// <summary>
        /// GetUninitializedObject skips field initialisers, so the controller's own
        /// bookkeeping (HashSet&lt;Structure&gt; _stockrooms, Dictionary&lt;ResourceID, float&gt;
        /// _resourcesBuffer) has to exist before any of its methods run.
        /// </summary>
        private static void PrepareCollections(Type stockrooms)
        {
            try
            {
                Type structure = ReflectionUtil.FindType("Gameplay.Rebuilding.Structure");
                FieldInfo stockroomsField = stockrooms.GetField("_stockrooms",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                if (stockroomsField != null && structure != null)
                {
                    Type setType = typeof(HashSet<>).MakeGenericType(structure);
                    stockroomsField.SetValue(_purse, Activator.CreateInstance(setType));
                }
                FieldInfo buffer = stockrooms.GetField("_resourcesBuffer",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                if (buffer != null && _resourceIdType != null)
                {
                    Type dictType = typeof(Dictionary<,>).MakeGenericType(_resourceIdType, typeof(float));
                    buffer.SetValue(_purse, Activator.CreateInstance(dictType));
                }
            }
            catch (Exception) { }
        }

        /// <summary>
        /// B's warehouse joins B's capacity through the same private call the host
        /// controller makes for player A: it registers the structure, re-sums the
        /// capacity from StructureResourceContainer.Capacity and moves the contents
        /// into the colony store (StockroomsController.TryAddStockroom:96).
        /// </summary>
        public static bool AdoptStockroom(object structure)
        {
            if (!_native || _tryAddStockroom == null || structure == null) return false;
            try
            {
                _tryAddStockroom.Invoke(_purse, new[] { structure });
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("stockroom adopt: " + e.Message);
                return false;
            }
        }

        public static void Unbind()
        {
            _native = false;
            _purse = _container = _virtual = null;
            _getQuantity = _tryRemove = _add = _forceAdd = null;
            _spaceLeft = null;
            _tryAddStockroom = null;
            _why = "unbound";
        }

        private static object NewContainer(Type containerType, object cc, object fc)
        {
            try
            {
                return Activator.CreateInstance(containerType,
                    new[] { cc, fc, (object)CapacityCrates, (object)false });
            }
            catch (Exception)
            {
                try { return Activator.CreateInstance(containerType, new[] { cc, fc }); }
                catch (Exception) { return null; }
            }
        }

        /// <summary>Configs.GetConfig&lt;T&gt;() when present; otherwise a scan of GetConfigs().</summary>
        private static object Config(Type wanted)
        {
            try
            {
                Type configs = FindType(new[]
                {
                    "JutsuGamesConfig.Runtime.Configs", "Ifz.Configs", "Configs"
                });
                if (configs == null) return null;
                foreach (MethodInfo m in configs.GetMethods(
                             BindingFlags.Public | BindingFlags.Static))
                {
                    if (m.Name != "GetConfig" || !m.IsGenericMethodDefinition) continue;
                    if (m.GetGenericArguments().Length != 1 || m.GetParameters().Length != 0) continue;
                    object value = m.MakeGenericMethod(wanted).Invoke(null, null);
                    if (value != null) return value;
                }
                MethodInfo all = configs.GetMethod("GetConfigs",
                    BindingFlags.Public | BindingFlags.Static);
                object bag = all == null ? null : all.Invoke(null, null);
                if (bag == null) return null;
                foreach (FieldInfo f in bag.GetType().GetFields(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    if (wanted.IsAssignableFrom(f.FieldType))
                        return f.GetValue(bag);
                foreach (PropertyInfo p in bag.GetType().GetProperties(
                             BindingFlags.Public | BindingFlags.Instance))
                    if (wanted.IsAssignableFrom(p.PropertyType))
                        return p.GetValue(bag, null);
                return null;
            }
            catch (Exception) { return null; }
        }

        private static MethodInfo FindAdd(Type containerType, string name)
        {
            foreach (MethodInfo m in containerType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (m.Name != name) continue;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length == 3 && ps[0].ParameterType == _resourceIdType
                    && ps[1].ParameterType == typeof(float) && ps[2].ParameterType.IsEnum)
                    return m;
            }
            return null;
        }

        private static Type FindType(string[] names)
        {
            foreach (string n in names)
            {
                Type t = ReflectionUtil.FindType(n);
                if (t != null) return t;
            }
            return null;
        }

        private static void SetBacking(object target, string name, object value)
        {
            if (target == null || value == null) return;
            Type t = target.GetType();
            FieldInfo f = t.GetField("<" + name + ">k__BackingField",
                BindingFlags.NonPublic | BindingFlags.Instance);
            if (f == null) f = t.GetField(name, BindingFlags.NonPublic | BindingFlags.Instance);
            if (f != null) { f.SetValue(target, value); return; }
            PropertyInfo p = t.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            if (p != null && p.CanWrite) p.SetValue(target, value, null);
        }

        // --------------------------------------------------------------- money

        public static float Get(string resource)
        {
            if (string.IsNullOrEmpty(resource)) return 0f;
            if (_native && _getQuantity != null)
            {
                try
                {
                    return Convert.ToSingle(
                        _getQuantity.Invoke(_container, new[] { Res(resource) }),
                        CultureInfo.InvariantCulture);
                }
                catch (Exception) { }
            }
            float v;
            return Ledger.TryGetValue(resource, out v) ? v : 0f;
        }

        public static bool TrySpend(string resource, float amount)
        {
            if (string.IsNullOrEmpty(resource) || amount <= 0f) return false;
            if (_native && _tryRemove != null)
            {
                try
                {
                    object ok = _tryRemove.Invoke(_container,
                        new object[] { Res(resource), amount, false });
                    return ok is bool && (bool)ok;
                }
                catch (Exception) { }
            }
            float v;
            if (!Ledger.TryGetValue(resource, out v) || v < amount) return false;
            Ledger[resource] = v - amount;
            return true;
        }

        /// <summary>Deposit into B's purse. False = storage full (native semantics).</summary>
        public static bool Gain(string resource, float amount)
        {
            if (string.IsNullOrEmpty(resource) || amount <= 0f) return false;
            if (_native && _add != null)
            {
                try
                {
                    ParameterInfo[] ps = _add.GetParameters();
                    object reason = Enum.ToObject(ps[2].ParameterType, 0);
                    object ok = _add.Invoke(_container,
                        new[] { Res(resource), (object)amount, reason });
                    return ok is bool && (bool)ok;
                }
                catch (Exception) { }
            }
            float v;
            Ledger.TryGetValue(resource, out v);
            Ledger[resource] = v + amount;
            return true;
        }

        /// <summary>Crates still free, or -1 when the purse is the plain ledger.</summary>
        public static int FreeCrates()
        {
            if (_native && _spaceLeft != null)
            {
                try { return Convert.ToInt32(_spaceLeft.GetValue(_container, null)); }
                catch (Exception) { }
            }
            return -1;
        }

        // ------------------------------------------------------- presentation

        private static readonly Dictionary<string, string> Words = new Dictionary<string, string>
        {
            { "res_food_rations", "口粮" }, { "res_ammo", "弹药" },
            { "res_wood", "木料" }, { "res_fuel", "燃料" },
            { "res_medicines", "药品" }, { "res_drugs", "药品" },
            { "res_metal", "金属" }, { "res_parts", "零件" },
            { "res_gear", "齿轮" }, { "res_concrete", "水泥" },
            { "res_scrap", "废料" }, { "res_cloth", "布料" },
            { "res_canned_food", "罐头" }, { "res_water", "水" },
            { "res_coal", "煤" }, { "res_wood_planks", "木板" }
        };

        /// <summary>Player-facing resource name; never leaks res_* ids.</summary>
        public static string Word(string id)
        {
            string w;
            if (Words.TryGetValue(id ?? "", out w)) return w;
            string raw = (id ?? "").StartsWith("res_") ? id.Substring(4) : (id ?? "");
            return raw.Replace('_', ' ');
        }

        /// <summary>One-line purse for the HUD.</summary>
        public static string Line()
        {
            return "B 库房 " + Word("res_food_rations") + " " + Math.Round(Get("res_food_rations"))
                   + " · " + Word("res_ammo") + " " + Math.Round(Get("res_ammo"))
                   + " · " + Word("res_wood") + " " + Math.Round(Get("res_wood"))
                   + (FreeCrates() >= 0 ? " · 空格 " + FreeCrates() : "");
        }

        // -------------------------------------------------------- persistence

        private const string PurseFile = "purse.txt";

        public static void Reset()
        {
            if (_native) Clear();
            Ledger.Clear();
            for (int i = 0; i < Ids.Length && i < Start.Length; i++)
            {
                Set(Ids[i], Start[i]);
            }
        }

        private static void Clear()
        {
            if (!_native) return;
            for (int i = 0; i < Ids.Length; i++)
            {
                try
                {
                    _tryRemove.Invoke(_container,
                        new[] { Res(Ids[i]), (object)float.MaxValue, (object)true });
                }
                catch (Exception) { }
            }
        }

        public static void Set(string resource, float value)
        {
            if (string.IsNullOrEmpty(resource)) return;
            if (value < 0f) value = 0f;
            float current = Get(resource);
            if (value > current) Gain(resource, value - current);
            else if (value < current) TrySpend(resource, current - value);
        }

        public static void Save(string directory)
        {
            if (string.IsNullOrEmpty(directory)) return;
            try
            {
                Directory.CreateDirectory(directory);
                var sb = new System.Text.StringBuilder();
                sb.AppendLine("native=" + (_native ? "1" : "0"));
                var seen = new HashSet<string>();
                for (int i = 0; i < Ids.Length; i++)
                {
                    sb.AppendLine(Ids[i] + "=" + Get(Ids[i]).ToString("0.##", CultureInfo.InvariantCulture));
                    seen.Add(Ids[i]);
                }
                foreach (KeyValuePair<string, float> kv in Ledger)
                {
                    if (seen.Contains(kv.Key)) continue;
                    sb.AppendLine(kv.Key + "=" + kv.Value.ToString("0.##", CultureInfo.InvariantCulture));
                }
                File.WriteAllText(Path.Combine(directory, PurseFile), sb.ToString(),
                    System.Text.Encoding.UTF8);
            }
            catch (Exception e) { ModPackLog.Warn("purse save failed: " + e.Message); }
        }

        public static void Load(string directory)
        {
            if (string.IsNullOrEmpty(directory)) return;
            try
            {
                string path = Path.Combine(directory, PurseFile);
                if (!File.Exists(path)) return;
                foreach (string line in File.ReadAllLines(path, System.Text.Encoding.UTF8))
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim();
                    if (key == "native") continue;
                    float value;
                    if (!float.TryParse(line.Substring(eq + 1).Trim(),
                            NumberStyles.Float, CultureInfo.InvariantCulture, out value))
                        continue;
                    Set(key, value);
                }
            }
            catch (Exception e) { ModPackLog.Warn("purse load failed: " + e.Message); }
        }

        private static object Res(string resource)
        {
            return Enum.Parse(_resourceIdType, resource);
        }
    }
}
