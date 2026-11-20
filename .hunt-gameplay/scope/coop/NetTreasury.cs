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

        /// <summary>The resources a colony can hold. Raiding walks this list.</summary>
        public static IReadOnlyList<string> Resources { get { return Ids; } }

        /// <summary>Crates available to B. One crate holds one resource stack.</summary>
        public static int CapacityCrates = 16;

        private static readonly Dictionary<string, float> Ledger = new Dictionary<string, float>();
        /// <summary>
        /// One seat's purse: its own StockroomsController shell, its own two native
        /// containers, its own offline ledger. The shipped build had exactly one because
        /// there was exactly one other player; a room needs one of these per seat.
        /// </summary>
        private sealed class Seat
        {
            public bool Native;
            public object Controller;
            public object Container;
            public object Virtual;
            public string Why = "not bound";
            public readonly Dictionary<string, float> Ledger = new Dictionary<string, float>();
        }

        private static readonly Dictionary<string, Seat> Purses =
            new Dictionary<string, Seat>();
        private static string _current = NetCoop.DefaultOwner;

        /// <summary>Seat whose purse the next call touches. Host sets this per command.</summary>
        public static void Enter(string owner)
        {
            _current = string.IsNullOrEmpty(owner) ? NetCoop.DefaultOwner : owner;
        }

        public static void Exit()
        {
            _current = NetCoop.DefaultOwner;
        }

        public static string CurrentOwner { get { return _current; } }

        /// <summary>Every seat that owns a purse, for the self-check page.</summary>
        public static List<string> Owners
        {
            get
            {
                List<string> list = new List<string>();
                foreach (KeyValuePair<string, Seat> kv in Purses) list.Add(kv.Key);
                return list;
            }
        }

        private static Seat P
        {
            get
            {
                Seat p;
                if (!Purses.TryGetValue(_current, out p))
                {
                    p = new Seat();
                    // A fresh seat starts as a fresh colony, not as an empty ledger:
                    // without this every new player would open with zero supplies.
                    for (int i = 0; i < Ids.Length && i < Start.Length; i++)
                        p.Ledger[Ids[i]] = Start[i];
                    Purses[_current] = p;
                    // Types may already be resolved by the first seat: give this one its
                    // own native containers too, otherwise a second player would pay from
                    // the in-memory ledger while the world showed an empty stockroom.
                    if (_typesResolved) BindSeat(p);
                }
                return p;
            }
        }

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
        public static bool Native { get { return P.Native; } }

        /// <summary>The StockroomsController shell to inject into B's structures.</summary>
        public static object Purse { get { return P.Controller; } }

        /// <summary>Why the native purse is unavailable (for the ready log).</summary>
        public static string Unavailable { get { return P.Why; } }

        // ------------------------------------------------------------- binding

        private static bool _typesResolved;
        private static Type _stockroomsType;
        private static Type _containerType;
        private static Type _charsCfgType;
        private static Type _foodCfgType;

        public static bool Bind()
        {
            P.Why = "";
            try
            {
                if (!ResolveTypes()) return false;
                return BindSeat(P);
            }
            catch (Exception e)
            {
                P.Why = e.Message;
                P.Native = false;
                return false;
            }
        }

        /// <summary>Resolve the reflection surface once; it is identical for every seat.</summary>
        private static bool ResolveTypes()
        {
            if (_typesResolved) return _stockroomsType != null;
            _typesResolved = true;
            try
            {
                _stockroomsType = ReflectionUtil.FindType("Controllers.StockroomsController");
                _containerType = ReflectionUtil.FindType(
                    "Gameplay.GameResources.MainResourcesContainer");
                _resourceIdType = ReflectionUtil.FindType("Gameplay.GameResources.ResourceID");
                _charsCfgType = FindType(new[]
                {
                    "CharactersConfig", "Gameplay.Units.CharactersConfig",
                    "JutsuGamesConfig.Runtime.CharactersConfig"
                });
                _foodCfgType = FindType(new[]
                {
                    "FoodConsumingConfig", "Gameplay.GameResources.FoodConsumingConfig",
                    "JutsuGamesConfig.Runtime.FoodConsumingConfig"
                });
                if (_stockroomsType == null || _containerType == null
                    || _resourceIdType == null)
                    return false;

                _getQuantity = _containerType.GetMethod("GetResourceQuantity",
                    BindingFlags.Public | BindingFlags.Instance);
                _forceAdd = FindAdd(_containerType, "ForceAddResource");
                _add = FindAdd(_containerType, "AddResource") ?? _forceAdd;
                _tryRemove = _containerType.GetMethod("TryRemoveResource",
                    BindingFlags.Public | BindingFlags.Instance, null,
                    new[] { _resourceIdType, typeof(float), typeof(bool) }, null);
                _spaceLeft = _containerType.GetProperty("SpaceLeftInCrates",
                    BindingFlags.Public | BindingFlags.Instance);
                _tryAddStockroom = _stockroomsType.GetMethod("TryAddStockroom",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                return _getQuantity != null && _tryRemove != null && _add != null;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Give one seat its own native purse: a shell StockroomsController plus two
        /// MainResourcesContainer instances. Each seat pays for its own buildings, so each
        /// seat needs its own containers - sharing one would make every player draw from
        /// the same stock.
        /// </summary>
        private static bool BindSeat(Seat s)
        {
            if (s == null) return false;
            if (s.Native) return true;
            if (!ResolveTypes())
            {
                s.Why = "reflection surface unavailable";
                return false;
            }
            try
            {
                object cc = _charsCfgType == null ? null : Config(_charsCfgType);
                object fc = _foodCfgType == null ? null : Config(_foodCfgType);
                if (cc == null || fc == null)
                {
                    s.Why = "configs unavailable";
                    return false;
                }
                s.Container = NewContainer(_containerType, cc, fc);
                s.Virtual = NewContainer(_containerType, cc, fc);
                if (s.Container == null || s.Virtual == null)
                {
                    s.Why = "container construction failed";
                    return false;
                }
                s.Controller = FormatterServices.GetUninitializedObject(_stockroomsType);
                SetBacking(s.Controller, "Container", s.Container);
                SetBacking(s.Controller, "VirtualResourcesContainer", s.Virtual);
                PrepareCollections(_stockroomsType, s.Controller);
                s.Native = _getQuantity != null && _tryRemove != null && _add != null;
                if (!s.Native)
                {
                    s.Why = "container API incomplete";
                    return false;
                }
                s.Why = "";
                ModPackLog.Info("treasury: native purse ready for " + _current
                                + " (" + CapacityCrates + " crates)");
                return true;
            }
            catch (Exception e)
            {
                s.Why = e.Message;
                s.Native = false;
                return false;
            }
        }

        /// <summary>
        /// GetUninitializedObject skips field initialisers, so the controller's own
        /// bookkeeping (HashSet&lt;Structure&gt; _stockrooms, Dictionary&lt;ResourceID, float&gt;
        /// _resourcesBuffer) has to exist before any of its methods run.
        /// </summary>
        private static void PrepareCollections(Type stockrooms, object controller)
        {
            try
            {
                Type structure = ReflectionUtil.FindType("Gameplay.Rebuilding.Structure");
                FieldInfo stockroomsField = stockrooms.GetField("_stockrooms",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                if (stockroomsField != null && structure != null)
                {
                    Type setType = typeof(HashSet<>).MakeGenericType(structure);
                    stockroomsField.SetValue(controller, Activator.CreateInstance(setType));
                }
                FieldInfo buffer = stockrooms.GetField("_resourcesBuffer",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                if (buffer != null && _resourceIdType != null)
                {
                    Type dictType = typeof(Dictionary<,>).MakeGenericType(_resourceIdType, typeof(float));
                    buffer.SetValue(controller, Activator.CreateInstance(dictType));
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
            if (!P.Native || _tryAddStockroom == null || structure == null) return false;
            try
            {
                _tryAddStockroom.Invoke(P.Controller, new[] { structure });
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
            P.Native = false;
            P.Controller = P.Container = P.Virtual = null;
            _getQuantity = _tryRemove = _add = _forceAdd = null;
            _spaceLeft = null;
            _tryAddStockroom = null;
            P.Why = "unbound";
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
            if (P.Native && _getQuantity != null)
            {
                try
                {
                    return Convert.ToSingle(
                        _getQuantity.Invoke(P.Container, new[] { Res(resource) }),
                        CultureInfo.InvariantCulture);
                }
                catch (Exception) { }
            }
            float v;
            return P.Ledger.TryGetValue(resource, out v) ? v : 0f;
        }

        public static bool TrySpend(string resource, float amount)
        {
            if (string.IsNullOrEmpty(resource) || amount <= 0f) return false;
            if (P.Native && _tryRemove != null)
            {
                try
                {
                    object ok = _tryRemove.Invoke(P.Container,
                        new object[] { Res(resource), amount, false });
                    return ok is bool && (bool)ok;
                }
                catch (Exception) { }
            }
            float v;
            if (!P.Ledger.TryGetValue(resource, out v) || v < amount) return false;
            P.Ledger[resource] = v - amount;
            return true;
        }

        /// <summary>Deposit into B's purse. False = storage full (native semantics).</summary>
        public static bool Gain(string resource, float amount)
        {
            if (string.IsNullOrEmpty(resource) || amount <= 0f) return false;
            if (P.Native && _add != null)
            {
                try
                {
                    ParameterInfo[] ps = _add.GetParameters();
                    object reason = Enum.ToObject(ps[2].ParameterType, 0);
                    object ok = _add.Invoke(P.Container,
                        new[] { Res(resource), (object)amount, reason });
                    return ok is bool && (bool)ok;
                }
                catch (Exception) { }
            }
            float v;
            P.Ledger.TryGetValue(resource, out v);
            P.Ledger[resource] = v + amount;
            return true;
        }

        /// <summary>Crates still free, or -1 when the purse is the plain ledger.</summary>
        public static int FreeCrates()
        {
            if (P.Native && _spaceLeft != null)
            {
                try { return Convert.ToInt32(_spaceLeft.GetValue(P.Container, null)); }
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
            // Every seat's purse, not just the current one: a stale purse would hand a
            // reconnecting player someone else's remaining supplies.
            foreach (KeyValuePair<string, Seat> kv in Purses)
            {
                if (kv.Value.Native && _tryRemove != null)
                {
                    for (int i = 0; i < Ids.Length; i++)
                    {
                        try
                        {
                            _tryRemove.Invoke(kv.Value.Container,
                                new[] { Res(Ids[i]), (object)float.MaxValue, (object)true });
                        }
                        catch (Exception) { }
                    }
                }
                kv.Value.Ledger.Clear();
            }
            Purses.Clear();
            _current = NetCoop.DefaultOwner;
            // Seed the default seat so a fresh colony opens stocked, as before.
            for (int i = 0; i < Ids.Length && i < Start.Length; i++)
            {
                Set(Ids[i], Start[i]);
            }
        }

        private static void Clear()
        {
            if (!P.Native) return;
            for (int i = 0; i < Ids.Length; i++)
            {
                try
                {
                    _tryRemove.Invoke(P.Container,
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
                // One file per seat. The old single purse.txt only ever described the
                // *current* seat, so every other player's stock reverted to the starting
                // values after a restart - a saved game quietly losing money.
                foreach (KeyValuePair<string, Seat> kv in Purses)
                {
                    if (string.IsNullOrEmpty(kv.Key)) continue;
                    WritePurse(Path.Combine(directory, SeatPurseFile(kv.Key)), kv.Key);
                }
                // Legacy file: an older build reads only this one, and it is the seat that
                // was active when the save happened. Keeps downgrades from seeing nothing.
                WritePurse(Path.Combine(directory, PurseFile), _current);
            }
            catch (Exception e) { ModPackLog.Warn("purse save failed: " + e.Message); }
        }

        private static string SeatPurseFile(string owner)
        {
            return "purse." + owner + ".txt";
        }

        private static void WritePurse(string path, string owner)
        {
            string keep = _current;
            try
            {
                Enter(owner);
                var sb = new System.Text.StringBuilder();
                sb.AppendLine("native=" + (P.Native ? "1" : "0"));
                var seen = new HashSet<string>();
                for (int i = 0; i < Ids.Length; i++)
                {
                    sb.AppendLine(Ids[i] + "=" + Get(Ids[i]).ToString("0.##", CultureInfo.InvariantCulture));
                    seen.Add(Ids[i]);
                }
                foreach (KeyValuePair<string, float> kv in P.Ledger)
                {
                    if (seen.Contains(kv.Key)) continue;
                    sb.AppendLine(kv.Key + "=" + kv.Value.ToString("0.##", CultureInfo.InvariantCulture));
                }
                File.WriteAllText(path, sb.ToString(), System.Text.Encoding.UTF8);
            }
            finally { Enter(keep); }
        }

        public static void Load(string directory)
        {
            if (string.IsNullOrEmpty(directory)) return;
            try
            {
                // Legacy single file first: it describes the seat that was active at save.
                string legacy = Path.Combine(directory, PurseFile);
                if (File.Exists(legacy)) ReadPurse(legacy, _current);

                // Then every per-seat file, so all purses come back, not just one.
                foreach (string path in Directory.GetFiles(directory, "purse.*.txt"))
                {
                    string name = Path.GetFileName(path);
                    const string head = "purse.";
                    const string tail = ".txt";
                    if (name.Length <= head.Length + tail.Length) continue;
                    string owner = name.Substring(head.Length, name.Length - head.Length - tail.Length);
                    if (string.IsNullOrEmpty(owner)) continue;
                    ReadPurse(path, owner);
                }
            }
            catch (Exception e) { ModPackLog.Warn("purse load failed: " + e.Message); }
        }

        private static void ReadPurse(string path, string owner)
        {
            string keep = _current;
            try
            {
                Enter(owner);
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
            finally { Enter(keep); }
        }

        private static object Res(string resource)
        {
            return Enum.Parse(_resourceIdType, resource);
        }
    }
}
