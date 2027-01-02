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
            "res_food_rations", "res_ammo", "res_wood", "res_fuel", "res_drugs"
        };

        /// <summary>
        /// Ids written by older builds that the game never had. "res_medicines" is not a
        /// ResourceID (the enum calls it res_drugs), so a native purse could not hold it and
        /// silently fell back to the ledger for that one line. Old saves are read through this.
        /// </summary>
        private static readonly Dictionary<string, string> LegacyIds = new Dictionary<string, string>
        {
            { "res_medicines", "res_drugs" }
        };

        /// <summary>Map a saved/legacy id onto the game's real ResourceID name.</summary>
        public static string CanonicalId(string id)
        {
            if (string.IsNullOrEmpty(id)) return id;
            string real;
            return LegacyIds.TryGetValue(id, out real) ? real : id;
        }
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
            public bool Borrowed;
            public object Controller;
            public object Container;
            public object Virtual;
            public string Why = "not bound";
            public readonly Dictionary<string, float> Ledger = new Dictionary<string, float>();
        }

        [Serializable]
        public sealed class PurseSnapshot
        {
            public bool Native;
            public Dictionary<string, float> Resources = new Dictionary<string, float>(StringComparer.Ordinal);
            public Dictionary<string, float> VirtualResources = new Dictionary<string, float>(StringComparer.Ordinal);
            public Dictionary<string, List<float>> PhysicalExpirations = new Dictionary<string, List<float>>(StringComparer.Ordinal);
            public Dictionary<string, List<float>> VirtualExpirations = new Dictionary<string, List<float>>(StringComparer.Ordinal);
            public Dictionary<string, Dictionary<string, float>> PhysicalStats = new Dictionary<string, Dictionary<string, float>>(StringComparer.Ordinal);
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

        internal static bool IsPrivatePurse(object controller)
        {
            if (controller == null) return false;
            foreach (Seat seat in Purses.Values)
                if (!seat.Borrowed && ReferenceEquals(seat.Controller, controller)) return true;
            return false;
        }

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

        internal static void CollectRecoveryAssetOwners(HashSet<string> owners)
        {
            foreach (KeyValuePair<string, Seat> entry in Purses)
            {
                // A native shell can also hold in-transit virtual resources. Keep it
                // conservatively; inspecting the list must never instantiate a purse.
                if (entry.Value.Native || entry.Value.Controller != null || entry.Value.Virtual != null)
                { owners.Add(entry.Key); continue; }
                foreach (float amount in entry.Value.Ledger.Values)
                    if (amount != 0f) { owners.Add(entry.Key); break; }
            }
        }

        private static Seat P
        {
            get
            {
                Seat p;
                if (_current == NetBases.HostSeat)
                {
                    object host = GameBridge.Stockrooms();
                    object container = GameBridge.Member(host, "Container");
                    if (host != null && container != null)
                    {
                        if (!Purses.TryGetValue(_current, out p)) { p = new Seat(); Purses[_current] = p; }
                        if (!p.Borrowed && p.Controller != null) DetachSeat(p);
                        p.Native = p.Borrowed = true;
                        p.Controller = host; p.Container = container;
                        p.Virtual = GameBridge.Member(host, "VirtualResourcesContainer");
                        p.Why = "";
                        return p;
                    }
                }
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

        private static Type _resourceIdType;
        private static readonly HashSet<string> InvalidNativeWarnings =
            new HashSet<string>(StringComparer.Ordinal);
        private static MethodInfo _getQuantity;
        private static MethodInfo _tryRemove;
        private static MethodInfo _add;
        private static MethodInfo _forceAdd;
        private static MethodInfo _hasEnoughSpace;
        private static PropertyInfo _spaceLeft;
        private static MethodInfo _tryAddStockroom;
        private static MethodInfo _removeStockroom;
        private static FieldInfo _stockrooms;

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
                // The configs the container needs are no longer looked up by guessed type
                // names (the old guesses - "CharactersConfig", "Gameplay.Units.CharactersConfig"
                // - never matched the game's Gameplay.Units.Characters.CharactersConfig, so the
                // native purse could not be built on any version). NewContainer reads them off
                // the constructor's own parameter list instead.
                _canStore = FindCanStore(_stockroomsType);
                if (_stockroomsType == null || _containerType == null
                    || _resourceIdType == null)
                    return false;

                _getQuantity = _containerType.GetMethod("GetResourceQuantity",
                    BindingFlags.Public | BindingFlags.Instance);
                _forceAdd = FindAdd(_containerType, "ForceAddResource");
                _add = FindAdd(_containerType, "AddResource") ?? _forceAdd;
                _hasEnoughSpace = _containerType.GetMethod("HasEnoughSpace",
                    BindingFlags.Public | BindingFlags.Instance, null,
                    new[] { _resourceIdType, typeof(float) }, null);
                _tryRemove = _containerType.GetMethod("TryRemoveResource",
                    BindingFlags.Public | BindingFlags.Instance, null,
                    new[] { _resourceIdType, typeof(float), typeof(bool) }, null);
                _spaceLeft = _containerType.GetProperty("SpaceLeftInCrates",
                    BindingFlags.Public | BindingFlags.Instance);
                _tryAddStockroom = _stockroomsType.GetMethod("TryAddStockroom",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                _removeStockroom = _stockroomsType.GetMethod("RemoveStockroom",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                _stockrooms = _stockroomsType.GetField("_stockrooms",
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
                string why;
                s.Container = NewContainer(_containerType, out why);
                s.Virtual = s.Container == null ? null : NewContainer(_containerType, out why);
                if (s.Container == null || s.Virtual == null)
                {
                    DetachContainer(s.Container);
                    s.Container = null;
                    s.Why = "container construction failed: " + why;
                    ModPackLog.Warn("treasury: " + s.Why);
                    return false;
                }
                s.Controller = FormatterServices.GetUninitializedObject(_stockroomsType);
                SetBacking(s.Controller, "Container", s.Container);
                SetBacking(s.Controller, "VirtualResourcesContainer", s.Virtual);
                PrepareCollections(_stockroomsType, s.Controller);
                // GetUninitializedObject skips the constructor, so every injected config is
                // null. 0.26.10 reads _workersConfig in CanStoreResource, which production,
                // collecting and disassembly all call before they run - a null there stalls
                // every building that pays from this purse.
                List<string> unset = CompleteShell(_stockroomsType, s.Controller);
                if (unset.Count > 0)
                    ModPackLog.VerboseInfo("treasury: shell fields left unset (not needed by "
                                           + "the purse): " + string.Join(", ", unset.ToArray()));
                s.Native = _getQuantity != null && _tryRemove != null && _add != null;
                if (!s.Native)
                {
                    s.Why = "container API incomplete";
                    DetachSeat(s);
                    return false;
                }
                string probe = SelfTest(s.Controller);
                if (probe != null)
                {
                    // A shell that throws inside the game's own work checks is worse than no
                    // purse at all: it would stall the guest's buildings with an exception
                    // every frame. Refuse it and say why.
                    s.Native = false;
                    s.Why = "purse self-test failed: " + probe;
                    ModPackLog.Warn("treasury: " + s.Why);
                    DetachSeat(s);
                    return false;
                }
                MethodInfo deposit = _forceAdd ?? _add;
                foreach (KeyValuePair<string, float> entry in s.Ledger)
                {
                    if (entry.Value <= 0f) continue;
                    object resource = Res(CanonicalId(entry.Key));
                    ParameterInfo[] parameters = deposit.GetParameters();
                    object reason = Enum.ToObject(parameters[2].ParameterType, 0);
                    object result = deposit.Invoke(s.Container, new[] { resource, (object)entry.Value, reason });
                    if (result is bool && !(bool)result)
                        throw new InvalidOperationException("initial balance refused: " + entry.Key);
                }
                WatchContainer(s.Container, true);
                WatchContainer(s.Virtual, true);
                s.Why = "";
                ModPackLog.Info("treasury: native purse ready for " + _current
                                + " (" + CapacityCrates + " crates)");
                return true;
            }
            catch (Exception e)
            {
                s.Why = e.Message;
                s.Native = false;
                DetachSeat(s);
                return false;
            }
        }

        // ------------------------------------------------- constructor binder

        /// <summary>
        /// Ask a constructor parameter for its value. Returns false when the parameter cannot
        /// be supplied. Exposed so the harness and the version guard can check a signature
        /// without a live game.
        /// </summary>
        public delegate bool ArgSource(ParameterInfo parameter, out object value);

        /// <summary>
        /// Fill a constructor's arguments by what each parameter IS, not by position:
        /// configs come from the game's config registry, the crate count goes to the
        /// capacity int, every bool is false. 0.26.10 inserted EconomyConfig in the middle
        /// of MainResourcesContainer(..); a positional call broke on that, this does not.
        /// Returns null and names the first parameter it could not satisfy otherwise.
        /// </summary>
        public static object[] BindArgs(ParameterInfo[] ps, ArgSource source, out string missing)
        {
            missing = null;
            if (ps == null) { missing = "no parameters"; return null; }
            object[] args = new object[ps.Length];
            for (int i = 0; i < ps.Length; i++)
            {
                object value;
                if (source == null || !source(ps[i], out value))
                {
                    missing = ps[i].ParameterType.Name + " " + ps[i].Name;
                    return null;
                }
                args[i] = value;
            }
            return args;
        }

        /// <summary>The purse's own answer for one MainResourcesContainer parameter.</summary>
        private static bool ContainerArg(ParameterInfo p, out object value)
        {
            value = null;
            Type t = p.ParameterType;
            if (t == typeof(int)) { value = CapacityCrates; return true; }
            if (t == typeof(bool)) { value = false; return true; }
            if (t == typeof(float)) { value = 0f; return true; }
            if (t.IsValueType) { value = Activator.CreateInstance(t); return true; }
            if (!IsConfigType(t)) return false;
            value = Config(t);
            return value != null;
        }

        /// <summary>Type-level version of <see cref="ContainerArg"/>: no config is fetched.</summary>
        private static bool ContainerArgShape(ParameterInfo p, out object value)
        {
            value = null;
            Type t = p.ParameterType;
            return t.IsValueType || IsConfigType(t);
        }

        /// <summary>
        /// Constructors to try, richest first: the native one takes every config the game
        /// injects, so it is the one that leaves no field half-initialised.
        /// </summary>
        private static ConstructorInfo[] Candidates(Type containerType)
        {
            ConstructorInfo[] all = containerType.GetConstructors(
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            Array.Sort(all, delegate(ConstructorInfo a, ConstructorInfo b)
            {
                return b.GetParameters().Length.CompareTo(a.GetParameters().Length);
            });
            return all;
        }

        /// <summary>
        /// Null when this game's MainResourcesContainer can be built by the purse; otherwise
        /// the reason. Static check only (no config is fetched) - used by the version guard.
        /// </summary>
        public static string ProbeSurface()
        {
            Type container = ReflectionUtil.FindType("Gameplay.GameResources.MainResourcesContainer");
            Type rooms = ReflectionUtil.FindType("Controllers.StockroomsController");
            if (container == null || rooms == null) return "库房类型缺失";
            string last = "没有构造函数";
            foreach (ConstructorInfo c in Candidates(container))
            {
                string missing;
                if (BindArgs(c.GetParameters(), ContainerArgShape, out missing) != null) return null;
                last = "构造参数无法提供：" + missing;
            }
            return last;
        }

        private static object NewContainer(Type containerType, out string why)
        {
            why = "no constructor";
            if (containerType == null) { why = "container type missing"; return null; }
            foreach (ConstructorInfo c in Candidates(containerType))
            {
                string missing;
                object[] args = BindArgs(c.GetParameters(), ContainerArg, out missing);
                if (args == null)
                {
                    why = "cannot supply " + missing + " for " + Signature(c);
                    continue;
                }
                try { return c.Invoke(args); }
                catch (TargetInvocationException e)
                {
                    why = Signature(c) + " threw " + (e.InnerException ?? e).Message;
                }
                catch (Exception e) { why = Signature(c) + " failed: " + e.Message; }
            }
            return null;
        }

        private static string Signature(ConstructorInfo c)
        {
            ParameterInfo[] ps = c.GetParameters();
            string[] names = new string[ps.Length];
            for (int i = 0; i < ps.Length; i++) names[i] = ps[i].ParameterType.Name;
            return c.DeclaringType.Name + "(" + string.Join(", ", names) + ")";
        }

        /// <summary>JutsuGamesConfig.Runtime.Config and everything derived from it.</summary>
        public static bool IsConfigType(Type t)
        {
            for (Type b = t; b != null; b = b.BaseType)
                if (b.FullName == "JutsuGamesConfig.Runtime.Config") return true;
            return false;
        }

        /// <summary>
        /// Give the uninitialised controller every config the real constructor/injector would
        /// have given it. The host's live controller is the preferred source (same profile,
        /// same overrides); the config registry is the fallback. Returns the reference fields
        /// that stay null, for the log.
        /// </summary>
        private static List<string> CompleteShell(Type type, object shell)
        {
            List<string> unset = new List<string>();
            object host = GameBridge.Stockrooms();
            if (host != null && !type.IsInstanceOfType(host)) host = null;
            for (Type t = type; t != null && t != typeof(object); t = t.BaseType)
            {
                foreach (FieldInfo f in t.GetFields(BindingFlags.Instance | BindingFlags.Public
                                                    | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (f.FieldType.IsValueType) continue;
                    object current;
                    try { current = f.GetValue(shell); }
                    catch (Exception) { continue; }
                    if (current != null) continue;
                    if (!IsConfigType(f.FieldType))
                    {
                        unset.Add(f.Name);
                        continue;
                    }
                    object value = null;
                    try { value = host == null ? null : f.GetValue(host); }
                    catch (Exception) { value = null; }
                    if (value == null) value = Config(f.FieldType);
                    if (value == null) { unset.Add(f.Name); continue; }
                    try { f.SetValue(shell, value); }
                    catch (Exception) { unset.Add(f.Name); }
                }
            }
            return unset;
        }

        private static MethodInfo _canStore;

        /// <summary>StockroomsController.CanStoreResource(ResourceID, float), 0.26.10+.</summary>
        private static MethodInfo FindCanStore(Type stockrooms)
        {
            if (stockrooms == null || _resourceIdType == null) return null;
            try
            {
                return stockrooms.GetMethod("CanStoreResource",
                    BindingFlags.Public | BindingFlags.Instance, null,
                    new[] { _resourceIdType, typeof(float) }, null);
            }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// Run the calls the game itself makes on a purse before any work starts. Null when
        /// they all answer; otherwise what threw.
        /// </summary>
        private static string SelfTest(object controller)
        {
            object wood;
            try { wood = Res("res_wood"); }
            catch (Exception) { return null; }        // no ResourceID to test with
            try
            {
                if (_canStore != null) _canStore.Invoke(controller, new[] { wood, (object)1f });
                object container = GameBridge.Member(controller, "Container");
                if (container == null) return "Container is null";
                _getQuantity.Invoke(container, new[] { wood });
                return null;
            }
            catch (TargetInvocationException e)
            {
                Exception inner = e.InnerException ?? e;
                return inner.GetType().Name + ": " + inner.Message;
            }
            catch (Exception e) { return e.GetType().Name + ": " + e.Message; }
        }

        // ----------------------------------------------------- teardown

        /// <summary>
        /// The real MainResourcesContainer constructor subscribes to the static
        /// TimeController.OnTimeOfDayChanged (shelf life / daily stats). A static event keeps
        /// a dropped purse alive and ticking forever, so every container we built is taken
        /// off every static event of TimeController before it is let go.
        /// </summary>
        private static void DetachContainer(object container)
        {
            if (container == null) return;
            WatchContainer(container, false);
            Type time = ReflectionUtil.FindType("Controllers.Time.TimeController");
            if (time == null) return;
            try
            {
                foreach (FieldInfo f in time.GetFields(BindingFlags.Static | BindingFlags.Public
                                                       | BindingFlags.NonPublic))
                {
                    if (!typeof(Delegate).IsAssignableFrom(f.FieldType)) continue;
                    Delegate d = f.GetValue(null) as Delegate;
                    if (d == null) continue;
                    Delegate kept = d;
                    foreach (Delegate part in d.GetInvocationList())
                        if (ReferenceEquals(part.Target, container)) kept = Delegate.Remove(kept, part);
                    if (!ReferenceEquals(kept, d)) f.SetValue(null, kept);
                }
            }
            catch (Exception e) { ModPackLog.VerboseInfo("treasury detach: " + e.Message); }
        }

        private static void WatchContainer(object container, bool watch)
        {
            if (container == null) return;
            EventInfo changed = container.GetType().GetEvent("OnResourcesUpdated");
            if (changed == null || changed.EventHandlerType != typeof(Action)) return;
            Action handler = NetCoop.MarkDirty;
            changed.RemoveEventHandler(container, handler);
            if (watch) changed.AddEventHandler(container, handler);
        }

        private static void DetachSeat(Seat s)
        {
            if (s == null || s.Borrowed) return;
            DetachContainer(s.Container);
            DetachContainer(s.Virtual);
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
            Seat seat = P;
            if (!seat.Native || _tryAddStockroom == null || structure == null) return false;
            object controller = seat.Controller;
            bool existed = HasStockroom(controller, structure);
            try
            {
                _tryAddStockroom.Invoke(controller, new[] { structure });
                return true;
            }
            catch (Exception e)
            {
                if (!existed && HasStockroom(controller, structure))
                    RollbackStockroomAdoption(controller, structure);
                ModPackLog.Warn("stockroom adopt: " + e.Message);
                return false;
            }
        }

        internal static bool RetireStockroom(object structure, string owner)
        {
            if (structure == null || string.IsNullOrEmpty(owner)) return false;
            string keep = _current;
            try
            {
                Enter(owner);
                Seat seat = P;
                if (seat == null || seat.Controller == null || _stockrooms == null) return true;
                if (!HasStockroom(seat.Controller, structure)) return true;
                if (_removeStockroom == null) return false;
                _removeStockroom.Invoke(seat.Controller, new[] { structure });
                return !HasStockroom(seat.Controller, structure);
            }
            catch (Exception e)
            {
                ModPackLog.Warn("stockroom retirement failed: " + e.Message);
                return false;
            }
            finally { Enter(keep); }
        }

        private static void RollbackStockroomAdoption(object controller, object structure)
        {
            // Native RemoveStockroom refuses the final warehouse and redistributes
            // resources. An incomplete new registration must undo membership only.
            try
            {
                object set = _stockrooms.GetValue(controller);
                MethodInfo remove = set.GetType().GetMethod("Remove", BindingFlags.Public | BindingFlags.Instance);
                remove.Invoke(set, new[] { structure });
            }
            catch (Exception e) { ModPackLog.Warn("stockroom adoption membership rollback: " + e.Message); }
            try
            {
                object container = GameBridge.Member(structure, "StructureResourceContainer");
                EventInfo capacity = container == null ? null : container.GetType().GetEvent("OnCapacityUpdated",
                    BindingFlags.Public | BindingFlags.Instance);
                MethodInfo callback = controller.GetType().GetMethod("OnStockroomCapacityUpdate",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                if (capacity != null && callback != null)
                    capacity.RemoveEventHandler(container, Delegate.CreateDelegate(capacity.EventHandlerType, controller, callback));
            }
            catch (Exception e) { ModPackLog.Warn("stockroom adoption event rollback: " + e.Message); }
            try
            {
                MethodInfo update = controller.GetType().GetMethod("UpdateCapacity",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                if (update != null) update.Invoke(controller, null);
            }
            catch (Exception e) { ModPackLog.Warn("stockroom adoption capacity rollback: " + e.Message); }
        }

        /// <summary>
        /// Move a controlled structure between native stockroom controllers. The native
        /// game aggregates stockroom contents at controller level, so ownership transfer
        /// changes the controller membership and then rebinds every existing work/state
        /// consumer to the new owner's purse. If the reflection surface is unavailable,
        /// the caller keeps the explicit owner registry and the offline ledger remains
        /// authoritative rather than pretending the native move succeeded.
        /// </summary>
        public static bool TransferStructure(object structure, string oldOwner, string newOwner)
        { return TransferStructure(structure, oldOwner, newOwner, null); }

        private static readonly HashSet<object> StructureTransfers = new HashSet<object>(NetEconomy.ReferenceComparer.Instance);

        // The owner registry must be committed before native UnassignWork callbacks can
        // request another job or reenter capture. The callback only writes that registry.
        internal static bool TransferStructure(object structure, string oldOwner, string newOwner, Action commitOwnership)
        {
            if (structure == null || string.IsNullOrEmpty(oldOwner)
                || string.IsNullOrEmpty(newOwner) || oldOwner == newOwner) return false;
            if (!StructureTransfers.Add(structure)) return false;
            string keep = _current;
            object oldController = null;
            NetEconomy.StructureTransfer transfer = null;
            bool committed = false;
            try
            {
                if (!ResolveTypes() || _tryAddStockroom == null) return false;
                transfer = new NetEconomy.StructureTransfer(structure, newOwner);
                bool isStockroom = IsStockroom(structure);
                if (!isStockroom)
                {
                    Enter(oldOwner);
                    Seat previous = P;
                    object previousController = previous == null ? null : previous.Controller;
                    Enter(newOwner);
                    Seat destination = P;
                    if (destination == null || !destination.Native || destination.Controller == null)
                        return false;
                    try { transfer.Bind(destination.Controller); }
                    catch (Exception e)
                    {
                        ModPackLog.Warn("structure consumer transfer failed: " + e.Message);
                        transfer.RestoreBindings();
                        return false;
                    }
                    if (commitOwnership != null) commitOwnership();
                    committed = true;
                    transfer.ReleaseWorkers();
                    return true;
                }

                if (_removeStockroom == null || _stockrooms == null) return false;
                Enter(oldOwner);
                Seat old = P;
                oldController = old == null ? null : old.Controller;
                if (old == null || !old.Native || oldController == null
                    || !HasStockroom(oldController, structure)) return false;

                Enter(newOwner);
                Seat destinationSeat = P;
                object newController = destinationSeat == null ? null : destinationSeat.Controller;
                if (destinationSeat == null || !destinationSeat.Native || newController == null
                    || HasStockroom(newController, structure)) return false;

                Enter(oldOwner);
                try { _removeStockroom.Invoke(oldController, new[] { structure }); }
                catch (Exception e)
                {
                    ModPackLog.Warn("stockroom remove during transfer: " + e.Message);
                    RestoreStockroomOwner(structure, oldController);
                    return false;
                }
                if (HasStockroom(oldController, structure)) return false;

                Enter(newOwner);
                try { transfer.Bind(newController); }
                catch (Exception e)
                {
                    ModPackLog.Warn("stockroom consumer transfer failed: " + e.Message);
                    RestoreStockroomOwner(structure, oldController);
                    transfer.RestoreBindings();
                    return false;
                }
                if (!AdoptStockroom(structure) || !HasStockroom(newController, structure))
                {
                    RestoreStockroomOwner(structure, oldController);
                    transfer.RestoreBindings();
                    return false;
                }
                if (commitOwnership != null) commitOwnership();
                committed = true;
                transfer.ReleaseWorkers();
                return true;
            }
            catch (Exception e)
            {
                if (committed)
                    throw new InvalidOperationException("Structure owner committed but native workforce handover failed", e);
                ModPackLog.Warn("stockroom transfer failed: " + e.Message);
                if (transfer != null) transfer.RestoreBindings();
                return false;
            }
            finally
            {
                _current = keep;
                StructureTransfers.Remove(structure);
            }
        }

        public static void Unbind()
        {
            // Every seat, not just the current one: the method handles below are shared, so a
            // seat left "native" after they are cleared would silently fall back to its ledger.
            foreach (KeyValuePair<string, Seat> kv in Purses)
            {
                Seat s = kv.Value;
                DetachSeat(s);
                s.Native = false;
                s.Controller = s.Container = s.Virtual = null;
                s.Why = "unbound";
            }
            _getQuantity = _tryRemove = _add = _forceAdd = _hasEnoughSpace = null;
            _spaceLeft = null;
            _tryAddStockroom = null;
            _removeStockroom = null;
            _stockrooms = null;
            _canStore = null;
            // Resolve again on the next Bind. Keeping the flag set made ResolveTypes answer
            // "resolved" with every handle null, so a purse could never be rebuilt in the same
            // process (scene reload, a second session).
            _typesResolved = false;
            ConfigCache.Clear();
        }

        private static bool HasStockroom(object controller, object structure)
        {
            if (controller == null || structure == null || _stockrooms == null) return false;
            try
            {
                System.Collections.IEnumerable values = _stockrooms.GetValue(controller)
                    as System.Collections.IEnumerable;
                if (values == null) return false;
                foreach (object value in values)
                    if (ReferenceEquals(value, structure) || Equals(value, structure)) return true;
            }
            catch (Exception) { }
            return false;
        }

        private static bool RestoreStockroomOwner(object structure, object oldController)
        {
            if (oldController == null || _tryAddStockroom == null) return false;
            if (!HasStockroom(oldController, structure))
            {
                try { _tryAddStockroom.Invoke(oldController, new[] { structure }); }
                catch (Exception e) { ModPackLog.Warn("stockroom transfer rollback: " + e.Message); }
            }
            bool restored = HasStockroom(oldController, structure);
            if (restored)
            {
                try { NetEconomy.BindStructure(structure, oldController); }
                catch (Exception e) { ModPackLog.Warn("stockroom consumer rollback: " + e.Message); }
            }
            else ModPackLog.Warn("stockroom transfer rollback could not restore the old controller");
            return restored;
        }

        private static bool IsStockroom(object structure)
        {
            object draft = GameBridge.Member(structure, "Draft");
            return ReadFlag(draft, "HasStorageModule")
                && ReadFlag(draft, "IsStockroom")
                && !ReadFlag(draft, "IsPrivateStockroom");
        }

        private static bool ReadFlag(object target, string name)
        {
            object value = GameBridge.Member(target, name);
            return value is bool && (bool)value;
        }

        private static readonly Dictionary<Type, object> ConfigCache = new Dictionary<Type, object>();

        /// <summary>
        /// Configs.GetConfig&lt;T&gt;() when present; otherwise a scan of GetConfigs(); otherwise
        /// the loaded ScriptableObject assets. Cached per type for the session.
        /// </summary>
        internal static object Config(Type wanted)
        {
            if (wanted == null) return null;
            object cached;
            if (ConfigCache.TryGetValue(wanted, out cached) && cached != null) return cached;
            object found = ConfigFromRegistry(wanted) ?? ConfigFromAssets(wanted);
            if (found != null) ConfigCache[wanted] = found;
            return found;
        }

        private static object ConfigFromAssets(Type wanted)
        {
            try
            {
                System.Collections.IEnumerable all =
                    UnityEngine.Resources.FindObjectsOfTypeAll(wanted) as System.Collections.IEnumerable;
                if (all == null) return null;
                foreach (object item in all)
                    if (item != null && wanted.IsInstanceOfType(item)) return item;
                return null;
            }
            catch (Exception) { return null; }
        }

        private static object ConfigFromRegistry(Type wanted)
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
            resource = CanonicalId(resource);
            if (P.Native)
            {
                try
                {
                    return Convert.ToSingle(
                        _getQuantity.Invoke(P.Container, new[] { Res(resource) }),
                        CultureInfo.InvariantCulture);
                }
                catch (Exception e) { NativeFailure("read", e); return 0f; }
            }
            float v;
            return P.Ledger.TryGetValue(resource, out v) ? v : 0f;
        }

        /// <summary>Read a known balance without treating a failed native read as an empty store.</summary>
        public static bool TryGet(string resource, out float amount)
        {
            amount = 0f;
            if (string.IsNullOrEmpty(resource)) return false;
            return TryReadBalance(P, CanonicalId(resource), out amount);
        }

        private static bool TryReadBalance(Seat seat, string resource, out float amount)
        {
            amount = 0f;
            if (!seat.Native)
            {
                seat.Ledger.TryGetValue(resource, out amount);
                return amount >= 0f && !float.IsNaN(amount) && !float.IsInfinity(amount);
            }
            try
            {
                object id = Res(resource);
                if (id == null || _getQuantity == null) return false;
                amount = Convert.ToSingle(_getQuantity.Invoke(seat.Container, new[] { id }), CultureInfo.InvariantCulture);
                return amount >= 0f && !float.IsNaN(amount) && !float.IsInfinity(amount);
            }
            catch (Exception e) { NativeFailure("read", e); return false; }
        }

        /// <summary>A complete current-seat snapshot, including zeros that clear old client stock.</summary>
        public static Dictionary<string, float> SnapshotResources()
        {
            Seat seat = P;
            return SnapshotContainer(seat, seat.Container, false);
        }

        /// <summary>
        /// A missing entry means unknown, while a real zero clears the guest's stock.
        /// A partial map also keeps the room status tail on the wire during a failed read.
        /// </summary>
        public static Dictionary<string, float> SnapshotResourcesForNetwork()
        {
            Seat seat = P;
            var snapshot = new Dictionary<string, float>(StringComparer.Ordinal);
            foreach (string id in SnapshotIds(seat))
            {
                float quantity;
                if (TryReadBalance(seat, id, out quantity)) snapshot[id] = quantity;
            }
            return snapshot;
        }

        // Ask the same whole-deposit question as AddResource, including partial crates.
        // A debit followed by a refund would refresh food and record false consumption.
        internal static bool CanReceiveTransfer(string resource, float amount)
        {
            Seat seat = P;
            if (!seat.Native) return true;
            if (_add == null) return false;
            if (_hasEnoughSpace == null) return true; // Older containers decide in AddResource.
            try { return (bool)_hasEnoughSpace.Invoke(seat.Container, new[] { Res(resource), (object)amount }); }
            catch (Exception e) { NativeFailure("capacity", e); return false; }
        }

        public static bool TrySpend(string resource, float amount)
        {
            if (string.IsNullOrEmpty(resource) || amount <= 0f || float.IsNaN(amount) || float.IsInfinity(amount)) return false;
            resource = CanonicalId(resource);
            if (P.Native)
            {
                try
                {
                    float current = Convert.ToSingle(_getQuantity.Invoke(P.Container,
                        new[] { Res(resource) }), CultureInfo.InvariantCulture);
                    if (float.IsNaN(current) || float.IsInfinity(current) || current < amount) return false;
                    object ok = _tryRemove.Invoke(P.Container,
                        new object[] { Res(resource), amount, false });
                    return ok is bool && (bool)ok;
                }
                catch (Exception e) { NativeFailure("spend", e); return false; }
            }
            float v;
            if (!P.Ledger.TryGetValue(resource, out v) || v < amount) return false;
            P.Ledger[resource] = v - amount;
            return true;
        }

        /// <summary>Deposit into B's purse. False = storage full (native semantics).</summary>
        public static bool Gain(string resource, float amount)
        { return Deposit(resource, amount, false); }

        internal static bool Gain(string resource, float amount, Action committed)
        { return Deposit(resource, amount, false, committed); }

        /// <summary>Commit an external cargo record before the native inventory notification can save it.</summary>
        internal static bool TrySpend(string resource, float amount, Action committed)
        {
            if (committed == null) return TrySpend(resource, amount);
            if (string.IsNullOrEmpty(resource) || amount <= 0f || float.IsNaN(amount) || float.IsInfinity(amount)) return false;
            Seat seat = P; DepositNotifications notifications = null;
            bool spent;
            try
            {
                if (seat.Native) notifications = new DepositNotifications(seat.Container, new[] { "OnResourcesUpdated" });
                spent = TrySpend(resource, amount);
            }
            finally { if (notifications != null) notifications.Restore(); }
            if (!spent) return false;
            committed();
            if (notifications != null) notifications.Publish(seat.Container, null, amount, null);
            return true;
        }

        // Native quest rewards and exact refunds retain their full value even at capacity.
        internal static bool ForceGain(string resource, float amount)
        { return Deposit(resource, amount, true); }

        internal static bool ForceGain(string resource, float amount, Action committed)
        { return Deposit(resource, amount, true, committed); }

        private static bool Deposit(string resource, float amount, bool force, Action committed = null)
        {
            if (string.IsNullOrEmpty(resource) || amount <= 0f || float.IsNaN(amount) || float.IsInfinity(amount)) return false;
            resource = CanonicalId(resource);
            Seat seat = P;
            if (seat.Native)
            {
                DepositNotifications notifications = null;
                object nativeResource = null, reason = null;
                try
                {
                    MethodInfo deposit = force ? _forceAdd : _add;
                    if (deposit == null) return false;
                    ParameterInfo[] ps = deposit.GetParameters();
                    reason = Enum.ToObject(ps[2].ParameterType, 0); nativeResource = Res(resource);
                    // MainResourcesContainer finishes its shelf-life bookkeeping after the
                    // base resource write. Publish notifications only after that full commit.
                    notifications = new DepositNotifications(seat.Container);
                    object ok = deposit.Invoke(seat.Container, new[] { nativeResource, (object)amount, reason });
                    if (deposit.ReturnType != typeof(void) && !(ok is bool && (bool)ok)) return false;
                }
                catch (Exception e) { NativeFailure("deposit", e); return false; }
                finally { if (notifications != null) notifications.Restore(); }
                if (committed != null) committed();
                notifications.Publish(seat.Container, nativeResource, amount, reason);
                return true;
            }
            float v;
            seat.Ledger.TryGetValue(resource, out v);
            float total = v + amount;
            if (float.IsInfinity(total)) return false;
            seat.Ledger[resource] = total;
            if (committed != null) committed();
            return true;
        }

        private sealed class DepositNotifications
        {
            private readonly object _container;
            private readonly List<KeyValuePair<FieldInfo, Delegate>> _handlers = new List<KeyValuePair<FieldInfo, Delegate>>();
            internal DepositNotifications(object container, string[] events = null)
            {
                _container = container;
                try
                {
                    foreach (string name in events ?? new[] { "OnResourceAdded", "OnResourcesUpdated" })
                        for (Type type = container.GetType(); type != null; type = type.BaseType)
                        {
                            FieldInfo field = type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic
                                | BindingFlags.Public | BindingFlags.DeclaredOnly);
                            if (field == null || !typeof(Delegate).IsAssignableFrom(field.FieldType)) continue;
                            _handlers.Add(new KeyValuePair<FieldInfo, Delegate>(field, field.GetValue(container) as Delegate));
                            field.SetValue(container, null); break;
                        }
                }
                catch { Restore(); throw; }
            }
            internal void Restore()
            { foreach (var pair in _handlers) pair.Key.SetValue(_container, pair.Value); }
            internal void Publish(object container, object resource, float amount, object reason)
            {
                foreach (var pair in _handlers)
                {
                    // The preceding event may replace this event's subscriptions.
                    // Native code reads each delegate only when that event is reached.
                    Delegate listeners = pair.Key.GetValue(container) as Delegate;
                    if (listeners == null) continue;
                    object[] args = pair.Key.Name == "OnResourceAdded"
                        ? new[] { container, resource, (object)amount, reason } : new object[0];
                    foreach (Delegate listener in listeners.GetInvocationList())
                        try { listener.DynamicInvoke(args); }
                        catch (Exception e) { ModPackLog.Warn("stockroom notification failed after committed mutation: " + (e.InnerException ?? e).Message); }
                }
            }
        }

        private static void NativeFailure(string operation, Exception error)
        {
            string message = "native stockroom " + operation + " failed: " + (error.InnerException ?? error).Message;
            if (P.Why != message) ModPackLog.Warn(message);
            P.Why = message;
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
            { "res_coal", "煤" }, { "res_wood_planks", "木板" },
            // Real ResourceID names (0.26.10) that the table above did not cover.
            { "res_cans", "罐头" }, { "res_planks", "木板" }, { "res_bricks", "砖" },
            { "res_electronics", "电子元件" }, { "res_vegetables", "蔬菜" },
            { "res_grain", "谷物" }, { "res_meat", "肉" }, { "res_explosives", "炸药" },
            { "res_fertiliser", "化肥" }, { "res_basic_tool", "基础工具" },
            { "res_adv_tool", "高级工具" }, { "res_scientificmaterial", "科研材料" },
            { "res_beverages", "饮料" }, { "res_grenades", "手雷" }, { "res_mines", "地雷" }
        };

        /// <summary>Player-facing resource name; never leaks res_* ids.</summary>
        public static string Word(string id)
        {
            string w;
            id = CanonicalId(id);
            if (Words.TryGetValue(id ?? "", out w)) return w;
            string raw = (id ?? "").StartsWith("res_") ? id.Substring(4) : (id ?? "");
            return raw.Replace('_', ' ');
        }

        /// <summary>One-line purse for the HUD.</summary>
        public static string Line()
        {
            return "库房 " + Word("res_food_rations") + " " + Math.Round(Get("res_food_rations"))
                   + " · " + Word("res_ammo") + " " + Math.Round(Get("res_ammo"))
                   + " · " + Word("res_wood") + " " + Math.Round(Get("res_wood"))
                   + (FreeCrates() >= 0 ? " · 空格 " + FreeCrates() : "");
        }

        // -------------------------------------------------------- persistence

        private const string PurseFile = "purse.txt";
        private static readonly string[] PurseStatNames =
        {
            "ResourcesProducedInLast24H", "ResourcesScavengedInLast24H",
            "ResourcesUsedInLast24H", "ResourcesProducedPreviousDay",
            "ResourcesScavengedPreviousDay", "ResourcesUsedPreviousDay"
        };

        public static Dictionary<string, Dictionary<string, float>> CapturePurses()
        {
            var purses = new Dictionary<string, Dictionary<string, float>>(StringComparer.Ordinal);
            string keep = _current;
            try
            {
                foreach (KeyValuePair<string, Seat> entry in Purses)
                {
                    if (entry.Value.Borrowed) continue;
                    Enter(entry.Key);
                    Seat seat = P;
                    if (seat.Borrowed) continue;
                    // A native zero is authoritative; the pre-binding ledger is not a
                    // fallback. Saving also must distinguish an unreadable balance from zero.
                    purses[entry.Key] = SnapshotContainer(seat, seat.Container, true);
                }
                return purses;
            }
            finally { Enter(keep); }
        }

        public static Dictionary<string, PurseSnapshot> CapturePurseStates()
        {
            var states = new Dictionary<string, PurseSnapshot>(StringComparer.Ordinal);
            string keep = _current;
            try
            {
                foreach (KeyValuePair<string, Seat> entry in Purses)
                {
                    if (entry.Value.Borrowed) continue;
                    Enter(entry.Key);
                    Seat seat = P;
                    if (seat.Borrowed) continue;
                    var state = new PurseSnapshot
                    {
                        Native = seat.Native && seat.Virtual != null,
                        Resources = SnapshotContainer(seat, seat.Container, true),
                        VirtualResources = seat.Native && seat.Virtual != null
                            ? SnapshotContainer(seat, seat.Virtual, true)
                            : new Dictionary<string, float>(StringComparer.Ordinal)
                    };
                    if (state.Native)
                    {
                        state.PhysicalExpirations = CaptureExpirations(seat.Container,
                            "GetFoodRationsExpirations", "GetMeatRationsExpirations");
                        state.VirtualExpirations = CaptureExpirations(seat.Virtual,
                            "GetCorpsesRationsExpirations");
                        ValidateExpirationGroup(state.PhysicalExpirations, state.Resources, "res_food_rations", "res_meat");
                        ValidateExpirationGroup(state.VirtualExpirations, state.VirtualResources, "virt_corpse");
                        state.PhysicalStats = CaptureStats(seat.Container);
                    }
                    states[entry.Key] = state;
                }
                return states;
            }
            finally { Enter(keep); }
        }

        public static void RestorePurseStates(Dictionary<string, PurseSnapshot> states)
        {
            if (states == null) return;
            // Reject malformed or incompatible snapshots before any live seat can be
            // created, cleared or removed by the mutation-failure cleanup below.
            foreach (KeyValuePair<string, PurseSnapshot> entry in states)
                ValidatePurseState(entry.Key, entry.Value);
            states = PreparePurseRestoreTargets(states);
            string keep = _current;
            try
            {
                foreach (KeyValuePair<string, PurseSnapshot> entry in states)
                {
                    Enter(entry.Key);
                    Seat seat = P;
                    if (seat.Borrowed) continue;
                    if (!entry.Value.Native)
                    {
                        foreach (KeyValuePair<string, float> resource in entry.Value.Resources)
                            Set(resource.Key, resource.Value);
                    }
                    else if (seat.Native)
                    {
                        RestoreContainer(seat.Container, entry.Value.Resources);
                        RestoreContainer(seat.Virtual, entry.Value.VirtualResources);
                        RestoreExpirations(seat.Container, entry.Value.PhysicalExpirations,
                            "res_food_rations", "res_meat");
                        RestoreExpirations(seat.Virtual, entry.Value.VirtualExpirations,
                            "virt_corpse");
                        RestoreStats(seat.Container, entry.Value.PhysicalStats);
                    }
                    else
                    {
                        if (entry.Value.VirtualResources.Count > 0
                            || (entry.Value.PhysicalExpirations != null && entry.Value.PhysicalExpirations.Count > 0)
                            || (entry.Value.VirtualExpirations != null && entry.Value.VirtualExpirations.Count > 0))
                            throw new InvalidDataException("Native purse state cannot be loaded without native containers");
                        seat.Ledger.Clear();
                        foreach (KeyValuePair<string, float> resource in entry.Value.Resources)
                        {
                            ValidateSavedResource(resource.Key, resource.Value);
                            seat.Ledger[CanonicalId(resource.Key)] = resource.Value;
                        }
                    }
                }
            }
            catch
            {
                ClearSidecarSeats();
                throw;
            }
            finally { Enter(keep); }
        }

        private static void ValidatePurseState(string owner, PurseSnapshot state)
        {
            if (string.IsNullOrWhiteSpace(owner) || state == null || state.Resources == null
                || state.VirtualResources == null || state.PhysicalExpirations == null
                || state.VirtualExpirations == null || state.PhysicalStats == null)
                throw new InvalidDataException("Invalid saved purse state");
            foreach (KeyValuePair<string, float> item in state.Resources) ValidateSavedResource(item.Key, item.Value);
            foreach (KeyValuePair<string, float> item in state.VirtualResources) ValidateSavedResource(item.Key, item.Value);
            if (!state.Native)
            {
                if (state.VirtualResources.Count != 0 || state.PhysicalExpirations.Count != 0
                    || state.VirtualExpirations.Count != 0 || state.PhysicalStats.Count != 0)
                    throw new InvalidDataException("Ledger purse state contains native inventory data");
                return;
            }
            ValidateExpirationGroup(state.PhysicalExpirations, state.Resources, "res_food_rations", "res_meat");
            ValidateExpirationGroup(state.VirtualExpirations, state.VirtualResources, "virt_corpse");
            ValidateStats(state.PhysicalStats);
            if (_resourceIdType == null && !ResolveTypes())
                throw new InvalidDataException("Native resource types unavailable");
            ValidateNativeResources(state.Resources);
            ValidateNativeResources(state.VirtualResources);
            foreach (Dictionary<string, float> group in state.PhysicalStats.Values)
                ValidateNativeResources(group);
        }

        private static void ValidateNativeResources(Dictionary<string, float> resources)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string id in resources.Keys)
            {
                string canonical = CanonicalId(id);
                if (!Enum.IsDefined(_resourceIdType, canonical) || !seen.Add(canonical))
                    throw new InvalidDataException("Invalid or duplicate native purse resource: " + id);
            }
        }

        private static void ValidateExpirationGroup(Dictionary<string, List<float>> expirations,
            Dictionary<string, float> resources, params string[] ids)
        {
            if (expirations.Count != ids.Length)
                throw new InvalidDataException("Invalid purse expiration resource group");
            foreach (string id in ids)
            {
                List<float> buckets;
                if (!expirations.TryGetValue(id, out buckets) || buckets == null || buckets.Count == 0)
                    throw new InvalidDataException("Purse expiration buckets missing: " + id);
                float total = 0f;
                foreach (float bucket in buckets)
                {
                    if (float.IsNaN(bucket) || float.IsInfinity(bucket) || bucket < 0f)
                        throw new InvalidDataException("Invalid purse expiration quantity: " + id);
                    total += bucket;
                }
                float balance;
                resources.TryGetValue(id, out balance);
                if (Math.Abs(total - balance) > Math.Max(0.01f, balance * 0.0001f))
                    throw new InvalidDataException("Purse expiration buckets do not match balance: " + id);
            }
        }

        private static void ValidateStats(Dictionary<string, Dictionary<string, float>> stats)
        {
            if (stats.Count != PurseStatNames.Length)
                throw new InvalidDataException("Invalid saved purse statistics groups");
            foreach (string name in PurseStatNames)
            {
                Dictionary<string, float> values;
                if (!stats.TryGetValue(name, out values) || values == null)
                    throw new InvalidDataException("Saved purse statistics missing: " + name);
                foreach (KeyValuePair<string, float> item in values) ValidateSavedResource(item.Key, item.Value);
            }
        }

        private static Dictionary<string, PurseSnapshot> PreparePurseRestoreTargets(Dictionary<string, PurseSnapshot> states)
        {
            var prepared = new Dictionary<string, PurseSnapshot>(StringComparer.Ordinal);
            object probe = null;
            try
            {
                foreach (KeyValuePair<string, PurseSnapshot> entry in states)
                {
                    prepared[entry.Key] = entry.Value;
                    if (!entry.Value.Native) continue;
                    Seat seat;
                    Purses.TryGetValue(entry.Key, out seat);
                    if (seat != null && seat.Borrowed) continue;
                    object physical, virtualResources;
                    if (seat != null)
                    {
                        if (!seat.Native)
                            throw new InvalidDataException("Native purse state cannot be loaded without native containers");
                        physical = seat.Container; virtualResources = seat.Virtual;
                    }
                    else
                    {
                        if (probe == null)
                        {
                            if (!ResolveTypes()) throw new InvalidDataException("Native purse restore API unavailable");
                            string why;
                            probe = NewContainer(_containerType, out why);
                            if (probe == null)
                                throw new InvalidDataException("Native purse restore container unavailable: " + why);
                        }
                        // Both native stores use the same configuration and constructor.
                        physical = virtualResources = probe;
                    }
                    var state = new PurseSnapshot
                    {
                        Native = true,
                        Resources = entry.Value.Resources,
                        VirtualResources = entry.Value.VirtualResources,
                        PhysicalExpirations = AdaptExpirationTarget(physical, entry.Value.PhysicalExpirations),
                        VirtualExpirations = AdaptExpirationTarget(virtualResources, entry.Value.VirtualExpirations),
                        PhysicalStats = entry.Value.PhysicalStats
                    };
                    ValidateExpirationGroup(state.PhysicalExpirations, state.Resources, "res_food_rations", "res_meat");
                    ValidateExpirationGroup(state.VirtualExpirations, state.VirtualResources, "virt_corpse");
                    ValidateStatsTarget(physical);
                    prepared[entry.Key] = state;
                }
                return prepared;
            }
            finally { DetachContainer(probe); }
        }

        private static Dictionary<string, List<float>> AdaptExpirationTarget(object container,
            Dictionary<string, List<float>> expirations)
        {
            if (container == null || _getQuantity == null || _tryRemove == null || (_forceAdd ?? _add) == null)
                throw new InvalidDataException("Native purse restore API unavailable");
            MethodInfo load = container.GetType().GetMethod("LoadResourceExpirations",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null,
                new[] { _resourceIdType, typeof(List<float>) }, null);
            if (load == null) throw new InvalidDataException("Purse expiration restore API unavailable");
            var adapted = new Dictionary<string, List<float>>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, List<float>> entry in expirations)
            {
                string name = entry.Key == "res_food_rations" ? "GetFoodRationsExpirations"
                    : entry.Key == "res_meat" ? "GetMeatRationsExpirations" : "GetCorpsesRationsExpirations";
                MethodInfo getter = container.GetType().GetMethod(name,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                var current = getter == null ? null : getter.Invoke(container, null) as IEnumerable<float>;
                int count = current == null ? 0 : new List<float>(current).Count;
                if (count == 0) throw new InvalidDataException("Purse expiration target is unavailable: " + entry.Key);
                var buckets = new List<float>(new float[count]);
                // Indices are remaining expiration cycles. A new profile may shorten
                // that limit, but must never extend an existing resource's lifetime.
                for (int i = 0; i < entry.Value.Count; i++)
                    buckets[Math.Min(i, count - 1)] += entry.Value[i];
                adapted[entry.Key] = buckets;
            }
            return adapted;
        }

        private static void ValidateStatsTarget(object container)
        {
            if (container.GetType().GetMethod("AddResourceStat",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) == null)
                throw new InvalidDataException("Purse statistics restore API unavailable");
            foreach (string name in PurseStatNames)
            {
                PropertyInfo property = container.GetType().GetProperty(name,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                object values = property == null ? null : property.GetValue(container, null);
                if (values == null || values.GetType().GetMethod("Clear", Type.EmptyTypes) == null)
                    throw new InvalidDataException("Purse statistics clear API unavailable: " + name);
            }
        }

        private static Dictionary<string, Dictionary<string, float>> CaptureStats(object container)
        {
            var result = new Dictionary<string, Dictionary<string, float>>(StringComparer.Ordinal);
            foreach (string name in PurseStatNames)
            {
                PropertyInfo property = container.GetType().GetProperty(name,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (property == null) throw new InvalidDataException("Purse statistics reader unavailable: " + name);
                var group = new Dictionary<string, float>(StringComparer.Ordinal);
                object raw = property.GetValue(container, null);
                System.Collections.IEnumerable values = raw as System.Collections.IEnumerable;
                if (values == null) throw new InvalidDataException("Invalid purse statistics: " + name);
                foreach (object pair in values)
                {
                    Type type = pair.GetType();
                    string id = Convert.ToString(type.GetProperty("Key").GetValue(pair, null), CultureInfo.InvariantCulture);
                    float amount = Convert.ToSingle(type.GetProperty("Value").GetValue(pair, null), CultureInfo.InvariantCulture);
                    ValidateSavedResource(id, amount); group[id] = amount;
                }
                result[name] = group;
            }
            return result;
        }

        private static void RestoreStats(object container, Dictionary<string, Dictionary<string, float>> stats)
        {
            ValidateStats(stats);
            MethodInfo add = container.GetType().GetMethod("AddResourceStat",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (add == null) throw new InvalidDataException("Purse statistics restore API unavailable");
            foreach (KeyValuePair<string, Dictionary<string, float>> group in stats)
            {
                PropertyInfo property = container.GetType().GetProperty(group.Key,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (property == null) throw new InvalidDataException("Purse statistics target unavailable: " + group.Key);
                object values = property.GetValue(container, null);
                MethodInfo clear = values == null ? null : values.GetType().GetMethod("Clear", Type.EmptyTypes);
                if (clear == null) throw new InvalidDataException("Purse statistics clear API unavailable: " + group.Key);
                clear.Invoke(values, null);
                foreach (KeyValuePair<string, float> item in group.Value)
                    add.Invoke(container, new[] { values, Res(item.Key), (object)item.Value });
            }
        }

        private static HashSet<string> SnapshotIds(Seat seat)
        {
            var ids = new HashSet<string>(Ids, StringComparer.Ordinal);
            Type resourceType = _resourceIdType ?? ReflectionUtil.FindType("Gameplay.GameResources.ResourceID");
            if (resourceType != null)
                foreach (string id in Enum.GetNames(resourceType)) ids.Add(id);
            foreach (string id in seat.Ledger.Keys) ids.Add(id);
            return ids;
        }

        private static Dictionary<string, float> SnapshotContainer(Seat seat, object container, bool forSave)
        {
            var snapshot = new Dictionary<string, float>(StringComparer.Ordinal);
            foreach (string id in SnapshotIds(seat))
            {
                if (string.IsNullOrWhiteSpace(id))
                {
                    // A ledger key with no name can never be restored. It used to abort the
                    // whole snapshot, and through the net tick's catch the rest of the frame.
                    lock (InvalidNativeWarnings)
                        if (InvalidNativeWarnings.Add("<blank id>"))
                            ModPackLog.Warn("blank purse resource id skipped before save");
                    continue;
                }
                float quantity;
                if (seat.Native)
                {
                    if (container == null || _getQuantity == null)
                        throw new InvalidDataException("Native purse container is unavailable");
                    quantity = Convert.ToSingle(_getQuantity.Invoke(container, new[] { Res(id) }),
                        CultureInfo.InvariantCulture);
                    // A read must not abort its caller either: SnapshotResources() feeds the
                // co-op snapshot and used to throw on the same corrupt value it warns about.
                if (float.IsNaN(quantity) || float.IsInfinity(quantity) || quantity < 0f)
                    {
                        lock (InvalidNativeWarnings)
                            if (InvalidNativeWarnings.Add(id))
                                ModPackLog.Warn("invalid native resource normalized to zero before save: " + id);
                        quantity = 0f;
                    }
                }
                else
                {
                    seat.Ledger.TryGetValue(id, out quantity);
                    // The native branch normalised a corrupt reading before it was saved; the
                    // ledger branch did not, so one bad entry threw out of the capture and
                    // took the caller's frame with it. Same treatment, same one-time warning.
                    if (float.IsNaN(quantity) || float.IsInfinity(quantity) || quantity < 0f)
                    {
                        lock (InvalidNativeWarnings)
                            if (InvalidNativeWarnings.Add("ledger:" + id))
                                ModPackLog.Warn("invalid ledger resource normalized to zero before save: " + id);
                        quantity = 0f;
                    }
                }
                ValidateSavedResource(id, quantity);
                snapshot[id] = quantity;
            }
            return snapshot;
        }

        private static Dictionary<string, List<float>> CaptureExpirations(object container, params string[] getters)
        {
            var result = new Dictionary<string, List<float>>(StringComparer.Ordinal);
            for (int i = 0; i < getters.Length; i++)
            {
                string resource = getters[i] == "GetFoodRationsExpirations" ? "res_food_rations"
                    : getters[i] == "GetMeatRationsExpirations" ? "res_meat" : "virt_corpse";
                MethodInfo getter = container == null ? null : container.GetType().GetMethod(getters[i],
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (getter == null || getter.GetParameters().Length != 0)
                    throw new InvalidDataException("Purse expiration reader unavailable: " + getters[i]);
                object raw = getter.Invoke(container, null);
                var values = raw as IEnumerable<float>;
                if (values == null) throw new InvalidDataException("Invalid purse expiration data: " + resource);
                result[resource] = new List<float>(values);
            }
            return result;
        }

        private static void RestoreContainer(object container, Dictionary<string, float> resources)
        {
            if (container == null || _resourceIdType == null || _getQuantity == null || _tryRemove == null)
                throw new InvalidDataException("Native purse restore API unavailable");
            foreach (string id in Enum.GetNames(_resourceIdType))
            {
                float current = Convert.ToSingle(_getQuantity.Invoke(container, new[] { Res(id) }),
                    CultureInfo.InvariantCulture);
                if (current <= 0f) continue;
                object removed = _tryRemove.Invoke(container,
                    new[] { Res(id), (object)current, (object)true });
                if (removed is bool && !(bool)removed)
                    throw new InvalidOperationException("Could not clear native purse resource " + id);
            }
            MethodInfo deposit = _forceAdd ?? _add;
            if (deposit == null) throw new InvalidDataException("Native purse deposit API unavailable");
            foreach (KeyValuePair<string, float> resource in resources)
            {
                ValidateSavedResource(resource.Key, resource.Value);
                string id = CanonicalId(resource.Key);
                object result = deposit.Invoke(container, new[]
                {
                    Res(id), (object)resource.Value,
                    Enum.ToObject(deposit.GetParameters()[2].ParameterType, 0)
                });
                if (result is bool && !(bool)result)
                    throw new InvalidOperationException("Could not restore native purse resource " + id);
            }
        }

        private static void RestoreExpirations(object container,
            Dictionary<string, List<float>> expirations, params string[] required)
        {
            if (expirations == null)
                throw new InvalidDataException("Native purse expiration data is missing");
            MethodInfo load = container == null ? null : container.GetType().GetMethod("LoadResourceExpirations",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (load == null || load.GetParameters().Length != 2)
                throw new InvalidDataException("Purse expiration restore API unavailable");
            foreach (string id in required)
            {
                List<float> buckets;
                if (!expirations.TryGetValue(id, out buckets) || buckets == null)
                    throw new InvalidDataException("Purse expiration buckets missing: " + id);
                float sum = 0f;
                foreach (float bucket in buckets)
                {
                    if (float.IsNaN(bucket) || float.IsInfinity(bucket) || bucket < 0f)
                        throw new InvalidDataException("Invalid purse expiration quantity: " + id);
                    sum += bucket;
                }
                float balance = Convert.ToSingle(_getQuantity.Invoke(container, new[] { Res(id) }),
                    CultureInfo.InvariantCulture);
                if (Math.Abs(sum - balance) > Math.Max(0.01f, balance * 0.0001f))
                    throw new InvalidDataException("Purse expiration buckets do not match balance: " + id);
                load.Invoke(container, new object[] { Res(id), buckets });
            }
        }

        private static void ValidateSavedResource(string id, float quantity)
        {
            if (string.IsNullOrWhiteSpace(id) || float.IsNaN(quantity)
                || float.IsInfinity(quantity) || quantity < 0f)
                throw new InvalidDataException("Invalid saved purse resource quantity: " + id);
        }

        public static void RestorePurses(Dictionary<string, Dictionary<string, float>> purses)
        {
            if (purses == null) return;
            string keep = _current;
            try
            {
                foreach (KeyValuePair<string, Dictionary<string, float>> entry in purses)
                {
                    if (string.IsNullOrWhiteSpace(entry.Key) || entry.Value == null)
                        throw new InvalidDataException("Invalid purse owner");
                    Enter(entry.Key);
                    if (P.Borrowed) continue;
                    foreach (KeyValuePair<string, float> resource in entry.Value)
                    {
                        if (string.IsNullOrWhiteSpace(resource.Key) || float.IsNaN(resource.Value)
                            || float.IsInfinity(resource.Value) || resource.Value < 0f)
                            throw new InvalidDataException("Invalid purse resource quantity: " + resource.Key);
                        Set(resource.Key, resource.Value);
                    }
                }
            }
            finally { Enter(keep); }
        }

        /// <summary>Forget mod-owned purses when changing saves; the game owns borrowed stores.</summary>
        public static void ClearSidecarSeats()
        {
            List<string> removed = new List<string>();
            foreach (KeyValuePair<string, Seat> entry in Purses)
            {
                if (entry.Value.Borrowed) continue;
                DetachSeat(entry.Value);
                removed.Add(entry.Key);
            }
            for (int i = 0; i < removed.Count; i++) Purses.Remove(removed[i]);
            _current = NetCoop.DefaultOwner;
        }

        public static void Reset()
        {
            // Every seat's purse, not just the current one: a stale purse would hand a
            // reconnecting player someone else's remaining supplies.
            foreach (KeyValuePair<string, Seat> kv in Purses)
            {
                if (kv.Value.Native && !kv.Value.Borrowed && _tryRemove != null)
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
            foreach (KeyValuePair<string, Seat> kv in Purses) DetachSeat(kv.Value);
            Purses.Clear();
            ConfigCache.Clear();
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
            if (float.IsNaN(value) || float.IsInfinity(value))
                throw new ArgumentOutOfRangeException("value", "Resource balance must be finite");
            resource = CanonicalId(resource);
            if (value < 0f) value = 0f;
            float current = Get(resource);
            bool applied = value > current ? ForceGain(resource, value - current)
                : value < current ? TrySpend(resource, current - value) : true;
            if (!applied)
                throw new InvalidOperationException("Could not restore resource balance for " + resource);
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
                    if (string.IsNullOrEmpty(kv.Key) || kv.Value.Borrowed) continue;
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
                if (P.Borrowed) return;
                var sb = new System.Text.StringBuilder();
                sb.AppendLine("native=" + (P.Native ? "1" : "0"));
                var seen = new HashSet<string>();
                if (P.Native && _resourceIdType != null)
                    foreach (string id in Enum.GetNames(_resourceIdType))
                    {
                        float value = Get(id);
                        if (value <= 0f) continue;
                        sb.AppendLine(id + "=" + value.ToString("0.##", CultureInfo.InvariantCulture));
                        seen.Add(id);
                    }
                for (int i = 0; i < Ids.Length; i++)
                {
                    if (seen.Contains(Ids[i])) continue;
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
                if (P.Borrowed) return;
                foreach (string line in File.ReadAllLines(path, System.Text.Encoding.UTF8))
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = CanonicalId(line.Substring(0, eq).Trim());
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
            return Enum.Parse(_resourceIdType, CanonicalId(resource));
        }
    }
}
