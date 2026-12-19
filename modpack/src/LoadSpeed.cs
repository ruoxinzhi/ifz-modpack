using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>
    /// Load-speed layer: cut the loading screen time by removing waits that carry no
    /// information, and by overlapping the disk work the game does sequentially.
    ///
    /// Two hooks, both structural (no cache is added, no download is skipped):
    ///
    ///  1. UI.LoadingScreenCanvas.PlayIntro(Action) - prefix marks the intro as skipped when
    ///     the player has seen it, so the video's fixed play time drops out of the load.
    ///     MarkIntroToBeSkipped() is the game's own public escape hatch; we only call it.
    ///
    ///  2. MapOperator.Runtime.Data.MapData.LoadFromFile(TileGrid, CacheParameters,
    ///     CancellationToken, bool, Action&lt;float&gt;) - vanilla loads each map tile with
    ///     `await` inside a foreach: read tile 1, deserialize tile 1, read tile 2, ... The
    ///     disk read is independent per tile; deserialization and the ordered merge stay
    ///     sequential because the tile serializers are not thread-safe.
    ///
    ///     Failure semantics mirror vanilla exactly (the 2026-11-14 stall taught this the
    ///     hard way): vanilla's private per-tile loader catches every exception, logs, and
    ///     returns null, and the outer loop turns null into `return false`. Vanilla's
    ///     LoadFromFile therefore NEVER faults. The replacement keeps that invariant - a
    ///     failed tile logs an error and completes our returned task with `false`, which is
    ///     an outcome the game already handles for corrupt files. A task that faults (the
    ///     old rewrite threw) surfaces inside the game's await, which has no failure exit:
    ///     that is the exact stall players saw on 2026-11-14.
    ///
    ///     Reflection failures before the first await (prelude) return true so the vanilla
    ///     loader runs instead - Clear() is idempotent, so re-running vanilla is safe.
    /// </summary>
    [Serializable]
    public class LoadSpeedSection
    {
        public bool Enabled = true;
        /// <summary>Skip the intro video once the game has already shown it (config option).</summary>
        public bool SkipIntro = true;
        /// <summary>
        /// Overlap per-tile disk reads during map loading. The replacement completes like the
        /// vanilla loader does - `true`, or `false` + an error log on a failed tile - so a
        /// mod fault degrades to vanilla's own failure path instead of stalling the screen.
        /// </summary>
        public bool ParallelDiskLoad = true;
        /// <summary>
        /// Lift the three delays the game applies to installs it does not recognise
        /// (CompilationVersionChecker.IsValid() == false: the folder is not under
        /// steamapps/common, or a *.exe.bak / Icon.ico / _Redist sits next to the exe).
        ///
        /// While that flag is false the city picker pays a fixed 10 s wait for every map
        /// tile, TilesStatsManager pays another 1 s x tile-count before the info panel can
        /// appear, and MaxServerRequestsValidator collapses the server list to one URL with
        /// MaxRequests = 1 - so tiles are fetched strictly one at a time. On this machine
        /// the folder is D:\games\... and Infection Free Zone.exe.bak exists, so all three
        /// fire and the picker crawls.
        ///
        /// We flip only the three consumers above. IsValid() itself is untouched, so the
        /// analytics, console and version-text paths keep the game's own verdict.
        /// </summary>
        public bool FastCityPicker = true;
        /// <summary>
        /// Map tiles in flight while the picker streams. 0 keeps the game's own 30; the
        /// clamp is 4..64 so a typo cannot open a hundred sockets.
        /// </summary>
        public int CityPickerConcurrency = 30;
    }

    public static class LoadSpeedPatches
    {
        private const string HarmonyId = "ifz.modpack.loadspeed";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static bool _applied;
        private static LoadSpeedSection _s;
        private static readonly object LoadLifecycleGate = new object();
        private static readonly HashSet<CancellationTokenSource> LoadLifetimes =
            new HashSet<CancellationTokenSource>();
        private static int _loadGeneration;
        private sealed class NativeFieldChange
        {
            public FieldInfo Field;
            public WeakReference Target;
            public object Original, Written;
        }
        private static readonly List<NativeFieldChange> NativeChanges = new List<NativeFieldChange>();

        public static bool Applied { get { return _applied; } }

        /// <summary>True when the three city-picker throttle consumers were bound.</summary>
        public static bool PickerReady { get { return _pickerReady; } }

        public static int Apply(ModPackConfig cfg)
        {
            RemoveAll();
            if (cfg == null || !cfg.Enabled) return 0;
            LoadSpeedSection section = cfg.LoadSpeed;
            if (section == null || !section.Enabled)
            {
                ModPackLog.VerboseInfo("load-speed layer disabled by config");
                return 0;
            }
            _s = section;

            int applied = 0;

            // 1. intro video: the game owns the skip flag, we just raise it earlier.
            if (section.SkipIntro)
            {
                Type canvas = ReflectionUtil.FindType("UI.LoadingScreenCanvas");
                if (canvas != null)
                {
                    MethodInfo play = canvas.GetMethod("PlayIntro",
                        BindingFlags.Public | BindingFlags.Instance);
                    if (play != null)
                    {
                        Harmony.Patch(play, new HarmonyMethod(typeof(LoadSpeedPatches)
                            .GetMethod("PlayIntroPrefix", BindingFlags.Public | BindingFlags.Static)), null);
                        applied++;
                    }
                }
            }

            // 2. parallel tile loading: only if every reflected member resolves.
            if (section.ParallelDiskLoad && PrepareDiskMembers())
            {
                Type mapData = ReflectionUtil.FindType("MapOperator.Runtime.Data.MapData");
                if (mapData != null)
                {
                    MethodInfo load = mapData.GetMethod("LoadFromFile",
                        BindingFlags.Public | BindingFlags.Instance);
                    if (load != null)
                    {
                        Harmony.Patch(load, new HarmonyMethod(typeof(LoadSpeedPatches)
                            .GetMethod("LoadFromFilePrefix", BindingFlags.Public | BindingFlags.Static)), null);
                        applied++;
                    }
                }
            }
            else if (section.ParallelDiskLoad)
            {
                ModPackLog.Warn("load-speed: parallel disk load unavailable, vanilla loader stays");
            }

            // 3. city picker / map download: the delays the game adds to unrecognised installs.
            if (section.FastCityPicker) applied += ApplyCityPicker(section);

            _applied = applied > 0;
            ModPackLog.Info("load-speed layer armed | hooks=" + applied
                            + " skipIntro=" + section.SkipIntro
                            + " parallelDisk=" + (section.ParallelDiskLoad && _diskReady)
                            + " pickerFast=" + (section.FastCityPicker && _pickerReady)
                            + " pickerConcurrency=" + ClampConcurrency(section.CityPickerConcurrency));
            return applied;
        }

        public static void RemoveAll()
        {
            CancelLoads();
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception e) { ModPackLog.Warn("load-speed unpatch failed: " + e.Message); }
            RestoreNativeFields();
            _applied = false;
            _s = null;
            _diskReady = false;
            _pickerReady = false;
            _throttleField = null;
            _statsThrottleField = null;
        }

        private static void CancelLoads()
        {
            CancellationTokenSource[] cancels;
            lock (LoadLifecycleGate)
            {
                Interlocked.Increment(ref _loadGeneration);
                cancels = new CancellationTokenSource[LoadLifetimes.Count];
                LoadLifetimes.CopyTo(cancels);
                LoadLifetimes.Clear();
            }
            for (int i = 0; i < cancels.Length; i++)
                try { cancels[i].Cancel(); }
                catch (ObjectDisposedException) { }
        }

        private static CancellationTokenSource BeginLoad(CancellationToken nativeToken,
                                                         out int generation)
        {
            CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(nativeToken);
            bool current;
            lock (LoadLifecycleGate)
            {
                generation = Volatile.Read(ref _loadGeneration);
                current = generation == _loadGeneration;
                if (current) LoadLifetimes.Add(lifetime);
            }
            if (!current) lifetime.Cancel();
            return lifetime;
        }

        private static void EndLoad(CancellationTokenSource lifetime)
        {
            lock (LoadLifecycleGate) LoadLifetimes.Remove(lifetime);
            lifetime.Dispose();
        }

        private static void RequireCurrentLoad(int generation, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (generation != Volatile.Read(ref _loadGeneration))
                throw new OperationCanceledException(token);
        }

        // ---- hook 3: city picker / map download throttle -------------------------

        private static bool _pickerReady;
        private static FieldInfo _throttleField;
        private static FieldInfo _statsThrottleField;
        private static int _pickerQueued;
        private static readonly System.Diagnostics.Stopwatch PickerClock =
            new System.Diagnostics.Stopwatch();

        /// <summary>0 means "leave the game's own 30 alone"; anything else clamps to 4..64.</summary>
        public static int ClampConcurrency(int requested)
        {
            if (requested <= 0) return 0;
            if (requested < 4) return 4;
            if (requested > 64) return 64;
            return requested;
        }

        private static int ApplyCityPicker(LoadSpeedSection section)
        {
            int applied = 0;
            Type tiles = ReflectionUtil.FindType("TilesGraphicManager");
            if (tiles != null)
            {
                ConstructorInfo ctor = null;
                foreach (ConstructorInfo candidate in tiles.GetConstructors(
                    BindingFlags.Public | BindingFlags.Instance))
                {
                    if (candidate.GetParameters().Length == 4) { ctor = candidate; break; }
                }
                if (ctor != null && ThrottleField(tiles) != null)
                {
                    Harmony.Patch(ctor, null, new HarmonyMethod(typeof(LoadSpeedPatches)
                        .GetMethod("TilesCtorPostfix", BindingFlags.Public | BindingFlags.Static)));
                    applied++;
                }
                else
                {
                    ModPackLog.Warn("city-picker: TilesGraphicManager changed shape, the 10 s tile wait stays");
                }

                int concurrency = ClampConcurrency(section.CityPickerConcurrency);
                FieldInfo maxTiles = tiles.GetField("MaxDownloadTiles",
                    BindingFlags.Public | BindingFlags.Static);
                if (concurrency > 0 && maxTiles != null)
                {
                    try { SetNativeField(maxTiles, null, concurrency); }
                    catch (Exception e)
                    {
                        ModPackLog.Warn("city-picker concurrency not applied: " + e.Message);
                    }
                }
            }

            Type stats = ReflectionUtil.FindType("MapTiler.TilesStatsManager");
            if (stats != null)
            {
                MethodInfo awake = stats.GetMethod("Awake",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                if (awake != null && ThrottleField(stats) != null)
                {
                    Harmony.Patch(awake, null, new HarmonyMethod(typeof(LoadSpeedPatches)
                        .GetMethod("StatsAwakePostfix", BindingFlags.Public | BindingFlags.Static)));
                    applied++;
                }
                // ProjectContext may have built it before this plugin woke up: flip the live one.
                object live = FindLive(stats);
                if (live != null) DisableThrottle(live, ref _statsThrottleField, "stats manager");
            }

            Type limiter = ReflectionUtil.FindType("MaxServerRequestsValidator");
            if (limiter != null)
            {
                MethodInfo validate = limiter.GetMethod("Validate",
                    BindingFlags.Public | BindingFlags.Static);
                if (validate != null)
                {
                    Harmony.Patch(validate, new HarmonyMethod(typeof(LoadSpeedPatches)
                        .GetMethod("SkipServerTrimPrefix", BindingFlags.Public | BindingFlags.Static)), null);
                    applied++;
                }
            }

            // Probes: the picker used to sit silent for minutes, so leave a timing trail.
            Type picker = (ReflectionUtil.FindType("MapTiler.TilesGridController")
                          ?? ReflectionUtil.FindType("TilesGridController"));
            if (picker != null)
            {
                MethodInfo init = picker.GetMethod("Init",
                    BindingFlags.Public | BindingFlags.Instance);
                if (init != null)
                {
                    Harmony.Patch(init, new HarmonyMethod(typeof(LoadSpeedPatches)
                        .GetMethod("PickerInitPrefix", BindingFlags.Public | BindingFlags.Static)), null);
                }
                MethodInfo start = picker.GetMethod("LoadTile",
                    BindingFlags.Public | BindingFlags.Instance);
                if (start != null)
                {
                    Harmony.Patch(start, new HarmonyMethod(typeof(LoadSpeedPatches)
                        .GetMethod("PickerStartPrefix", BindingFlags.Public | BindingFlags.Static)), null);
                }
            }
            if (tiles != null)
            {
                MethodInfo queue = tiles.GetMethod("AddToQueue",
                    BindingFlags.Public | BindingFlags.Instance);
                if (queue != null)
                {
                    Harmony.Patch(queue, null, new HarmonyMethod(typeof(LoadSpeedPatches)
                        .GetMethod("PickerQueuePostfix", BindingFlags.Public | BindingFlags.Static)));
                }
            }

            _pickerReady = applied > 0;
            if (_pickerReady)
            {
                ModPackLog.Info("city-picker speed armed | hooks=" + applied
                                + " tileWait=off statsWait=off serverTrim=off"
                                + " concurrency=" + ClampConcurrency(section.CityPickerConcurrency));
            }
            return applied;
        }

        private static FieldInfo ThrottleField(Type type)
        {
            if (type == null) return null;
            return type.GetField("_compilationVersionIsValid",
                BindingFlags.Instance | BindingFlags.NonPublic);
        }

        /// <summary>
        /// Both classes cache IsValid() in a plain instance field at construction. Flipping the
        /// field - not the static verdict - leaves analytics, console and version text alone.
        /// </summary>
        private static void DisableThrottle(object instance, ref FieldInfo cache, string label)
        {
            if (_s == null || !_s.FastCityPicker || instance == null) return;
            try
            {
                if (cache == null) cache = ThrottleField(instance.GetType());
                if (cache == null) return;
                object current = cache.GetValue(instance);
                if (current is bool && (bool)current) return;   // nothing to lift
                SetNativeField(cache, instance, true);
                ModPackLog.Info("city-picker throttle lifted | " + label
                                + " (10 s per tile / 1 s x tiles / one request at a time)");
            }
            catch (Exception e)
            {
                ModPackLog.Warn("city-picker throttle not lifted (" + label + "): " + e.Message);
            }
        }

        private static bool LiveTarget(NativeFieldChange change, out object target)
        {
            target = change.Target == null ? null : change.Target.Target;
            return change.Field.IsStatic || target != null && GameBridge.Alive(target);
        }

        private static void SetNativeField(FieldInfo field, object target, object value)
        {
            object current = field.GetValue(target);
            if (Equals(current, value)) return;
            NativeFieldChange owned = null;
            for (int i = NativeChanges.Count - 1; i >= 0; i--)
            {
                NativeFieldChange change = NativeChanges[i];
                object live;
                if (!LiveTarget(change, out live)) { NativeChanges.RemoveAt(i); continue; }
                if (change.Field == field && ReferenceEquals(live, target)) owned = change;
            }
            // An external write ends the old baseline before this module takes ownership again.
            object original = owned != null && Equals(current, owned.Written) ? owned.Original : current;
            field.SetValue(target, value);
            if (owned == null)
            {
                owned = new NativeFieldChange { Field = field,
                    Target = field.IsStatic ? null : new WeakReference(target) };
                NativeChanges.Add(owned);
            }
            owned.Original = original;
            owned.Written = value;
        }

        private static void RestoreNativeFields()
        {
            foreach (NativeFieldChange change in NativeChanges)
            {
                object target;
                if (!LiveTarget(change, out target)) continue;
                try
                {
                    if (Equals(change.Field.GetValue(target), change.Written))
                        change.Field.SetValue(target, change.Original);
                }
                catch (Exception e)
                {
                    ModPackLog.Warn("load-speed native restore failed (" + change.Field.Name + "): " + e.Message);
                }
            }
            NativeChanges.Clear();
        }

        private static object FindLive(Type type)
        {
            try
            {
                MethodInfo find = typeof(UnityEngine.Object).GetMethod("FindObjectOfType",
                    BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(Type) }, null);
                if (find == null) return null;
                return find.Invoke(null, new object[] { type });
            }
            catch (Exception) { return null; }
        }

        public static void TilesCtorPostfix(object __instance)
        {
            DisableThrottle(__instance, ref _throttleField, "tile grid");
        }

        public static void StatsAwakePostfix(object __instance)
        {
            DisableThrottle(__instance, ref _statsThrottleField, "tile stats");
        }

        public static bool SkipServerTrimPrefix()
        {
            if (_s == null || !_s.FastCityPicker) return true;
            // keep every mirror and MaxRequests exactly as authored
            return false;
        }

        public static void PickerInitPrefix()
        {
            if (_s == null || !_s.FastCityPicker) return;
            _pickerQueued = 0;
            PickerClock.Reset();
            PickerClock.Start();
            ModPackLog.Info("city picker opened | streaming starts");
        }

        public static void PickerQueuePostfix()
        {
            if (_s == null || !_s.FastCityPicker) return;
            _pickerQueued++;
            if (_pickerQueued == 1 || _pickerQueued % 25 == 0)
            {
                ModPackLog.Info("city picker tiles queued=" + _pickerQueued
                                + " elapsed=" + PickerClock.ElapsedMilliseconds + "ms");
            }
        }

        public static void PickerStartPrefix()
        {
            if (_s == null || !_s.FastCityPicker) return;
            PickerClock.Stop();
            ModPackLog.Info("city picker confirmed | tiles=" + _pickerQueued
                            + " in " + PickerClock.ElapsedMilliseconds + "ms");
        }

        // ---- hook 1: intro -------------------------------------------------------

        public static bool PlayIntroPrefix(object __instance)
        {
            if (_s == null || !_s.SkipIntro || __instance == null) return true;
            try
            {
                // The game's own public switch: PlayIntro then short-circuits itself and
                // immediately invokes the finish callback - no video time is spent.
                MethodInfo skip = __instance.GetType().GetMethod("MarkIntroToBeSkipped",
                    BindingFlags.Public | BindingFlags.Instance);
                if (skip != null) skip.Invoke(__instance, null);
            }
            catch (Exception e)
            {
                ModPackLog.Warn("load-speed intro skip failed: " + e.Message);
            }
            return true;   // let the vanilla skip branch do the rest (music, finish callback)
        }

        // ---- hook 2: parallel tile loading --------------------------------------

        private static bool _diskReady;
        private static MethodInfo _clear;
        private static PropertyInfo _tileGrid;
        private static PropertyInfo _idAssigner;
        private static Type _idAssignerType;
        private static FieldInfo _objectsInTiles;
        private static MethodInfo _add;
        private static FieldInfo _byteSerializer;
        private static FieldInfo _jsonSerializer;
        private static MethodInfo _loadFromDisk;
        private static MethodInfo _byteDeserialize;
        private static MethodInfo _jsonDeserialize;
        private static MethodInfo _clearAddedIds;
        private static MethodInfo _getHighestId;
        // Per-tile IO helpers are resolved once, not 5x for every tile in the map.
        private static MethodInfo _getCachePath;
        private static MethodInfo _getJsonName;
        private static MethodInfo _getBinaryName;
        private static MethodInfo _fileExists;
        private static Type _cacheParamsType;
        private static PropertyInfo _googleTile;

        /// <summary>Open generic helper: unwraps Task&lt;T&gt; for whatever T the serializer uses
        /// (the real serializers return Task&lt;Dto.DataTile&gt;; casting to Task&lt;object&gt; would
        /// throw InvalidCastException because generic types are invariant).</summary>
        private static readonly MethodInfo _awaitGeneric = typeof(LoadSpeedPatches).GetMethod(
            "AwaitGenericResult", BindingFlags.NonPublic | BindingFlags.Static);

        private static bool PrepareDiskMembers()
        {
            try
            {
                Type mapData = ReflectionUtil.FindType("MapOperator.Runtime.Data.MapData");
                Type fileReader = ReflectionUtil.FindType("MapOperator.Runtime.Providers.IO.FileReader");
                Type unityTile = ReflectionUtil.FindType("MapOperator.Runtime.Geography.Tiles.UnityTile");
                Type idAssigner = ReflectionUtil.FindType("MapOperator.Runtime.Data.IdAssigner");
                if (mapData == null || fileReader == null || unityTile == null || idAssigner == null)
                    return false;

                _clear = mapData.GetMethod("Clear", BindingFlags.Public | BindingFlags.Instance);
                _tileGrid = mapData.GetProperty("TileGrid",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _idAssigner = mapData.GetProperty("IdAssigner",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                _idAssignerType = idAssigner;
                _objectsInTiles = mapData.GetField("ObjectsInTiles",
                    BindingFlags.Public | BindingFlags.Instance);
                // MapData has several Add overloads (one of them generic): GetMethod("Add")
                // would throw AmbiguousMatchException on the real class. Pick the exact
                // non-generic Add(DataTile) by parameter type name.
                foreach (MethodInfo candidate in mapData.GetMethods(
                    BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    ParameterInfo[] pars = candidate.GetParameters();
                    if (candidate.Name == "Add" && !candidate.IsGenericMethodDefinition
                        && pars.Length == 1 && pars[0].ParameterType.Name == "DataTile")
                    {
                        _add = candidate;
                        break;
                    }
                }
                _byteSerializer = mapData.GetField("_byteDataTileSerializer",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                _jsonSerializer = mapData.GetField("_jsonDataTileSerializer",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                _loadFromDisk = fileReader.GetMethod("LoadFromDiskAsync",
                    BindingFlags.Public | BindingFlags.Static);
                // Existence proof only - at load time the Deserialize method is resolved from
                // the concrete serializer instance (byte and json can be different classes
                // behind the same interface, and interface-member walking is order-dependent).
                _byteDeserialize = FindDeserialize(_byteSerializer);
                _jsonDeserialize = FindDeserialize(_jsonSerializer);
                _clearAddedIds = null;    // resolved per data tile: tile.GetType().GetMethod(...)
                _getHighestId = idAssigner.GetMethod("GetHighestId",
                    BindingFlags.Public | BindingFlags.Instance);
                _googleTile = unityTile.GetProperty("GoogleTile",
                    BindingFlags.Public | BindingFlags.Instance);

                if (_clear == null || _tileGrid == null || _idAssigner == null
                    || _idAssignerType == null || _objectsInTiles == null || _add == null
                    || _byteSerializer == null || _jsonSerializer == null
                    || _loadFromDisk == null || _byteDeserialize == null
                    || _jsonDeserialize == null
                    || _getHighestId == null || _googleTile == null)
                    return false;

                _diskReady = true;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Existence proof: the interface has at least one concrete Deserialize(byte[],
        /// CancellationToken) implementation. The byte and JSON serializers can be different
        /// concrete classes behind the same interface.
        /// </summary>
        private static MethodInfo FindDeserialize(FieldInfo field)
        {
            if (field == null) return null;
            Type serializerType = field.FieldType;
            if (serializerType.IsInterface)
            {
                // The concrete type is created in the field initializer; walk the interface.
                foreach (Type candidate in serializerType.Assembly.GetTypes())
                {
                    if (!serializerType.IsAssignableFrom(candidate) || candidate.IsInterface) continue;
                    MethodInfo m = candidate.GetMethod("Deserialize",
                        BindingFlags.Public | BindingFlags.Instance);
                    if (m != null) return m;
                }
                return null;
            }
            return serializerType.GetMethod("Deserialize", BindingFlags.Public | BindingFlags.Instance);
        }

        public static bool LoadFromFilePrefix(object __instance, object tileGrid,
            object cacheParameters, CancellationToken token, bool reassignID,
            object progressUpdated, ref object __result)
        {
            if (_s == null || !_s.ParallelDiskLoad || __instance == null || tileGrid == null
                || cacheParameters == null || !_diskReady)
            {
                return true;   // fall back to the vanilla sequential loader
            }
            List<object> tileList;
            try
            {
                tileList = RunVanillaPrelude(__instance, tileGrid);
            }
            catch (Exception e)
            {
                ModPackLog.Warn("load-speed prelude failed, vanilla loader takes over: " + e.Message);
                return true;   // vanilla re-runs its own prelude; Clear() is idempotent
            }

            // The task mirrors vanilla completion semantics (true / false-on-failed-tile) and
            // never faults - see the class doc. Anything a fault would have carried is turned
            // into vanilla's own failure outcome inside LoadAllTiles.
            int generation;
            CancellationTokenSource lifetime = BeginLoad(token, out generation);
            __result = LoadAllTiles(__instance, tileList, tileGrid, cacheParameters, lifetime,
                generation, reassignID, progressUpdated);
            return false;
        }

        /// <summary>
        /// Vanilla lines 120-124 of LoadFromFile: Clear(), TileGrid = ..., IdAssigner = new
        /// IdAssigner(), ObjectsInTiles.Clear() - plus the tile enumeration. Runs
        /// synchronously inside the prefix so a reflection failure still reaches the
        /// try/catch that falls back to vanilla.
        /// </summary>
        private static List<object> RunVanillaPrelude(object instance, object tileGrid)
        {
            _clear.Invoke(instance, null);
            _tileGrid.SetValue(instance, tileGrid, null);
            // vanilla replaces the assigner on every load; reusing the old one would carry
            // stale ids across sessions
            _idAssigner.SetValue(instance, Activator.CreateInstance(_idAssignerType), null);
            if (_objectsInTiles != null)
            {
                object dict = _objectsInTiles.GetValue(instance);
                IDictionary clearable = dict as IDictionary;
                if (clearable != null) clearable.Clear();
            }

            IEnumerable tiles = tileGrid as IEnumerable;
            if (tiles == null) throw new InvalidOperationException("tile grid is not enumerable");
            List<object> tileList = new List<object>();
            foreach (object tile in tiles) tileList.Add(tile);
            return tileList;
        }

        private sealed class TileBlob
        {
            public byte[] Data;
            public bool UseJson;
            public string Name;
        }

        private static async Task<bool> LoadAllTiles(object instance, List<object> tileList,
            object tileGrid, object cacheParameters, CancellationTokenSource lifetime,
            int generation, bool reassignID, object progressUpdated)
        {
            CancellationToken token = lifetime.Token;
            try
            {
                RequireCurrentLoad(generation, token);
                int total = tileList.Count;
                if (total == 0) return true;   // vanilla: the foreach never runs

                Action<float> progress = progressUpdated as Action<float>;
                int tilesCount = ResolveTilesCount(tileGrid, total);

                // Keep raw disk buffers bounded independently of map size. Deserialization stays
                // ordered on the captured Unity context; serializers are not thread-safe.
                const int readWindow = 4;
                TileBlob[] blobs = null;
                object idAssigner = _idAssigner.GetValue(instance, null);
                object byteSerializer = _byteSerializer.GetValue(instance);
                object jsonSerializer = _jsonSerializer.GetValue(instance);
                List<object> dataTiles = new List<object>(total);
                for (int j = 0; j < total; j++)
                {
                    if (j % readWindow == 0)
                    {
                        RequireCurrentLoad(generation, token);
                        int count = Math.Min(readWindow, total - j);
                        var reads = new Task<TileBlob>[count];
                        for (int i = 0; i < count; i++)
                            reads[i] = ReadTile(cacheParameters, TileName(tileList[j + i]), token);
                        blobs = await Task.WhenAll(reads);
                    }
                    RequireCurrentLoad(generation, token);
                    TileBlob blob = blobs[j % readWindow];
                    blobs[j % readWindow] = null;
                    object dataTile = null;
                    if (blob == null || blob.Data == null || blob.Data.Length == 0)
                    {
                        ModPackLog.Error("file not found: "
                            + (blob != null ? blob.Name : TileName(tileList[j])), null);
                    }
                    else
                    {
                        try
                        {
                            object serializer = blob.UseJson ? jsonSerializer : byteSerializer;
                            MethodInfo deserialize = serializer.GetType()
                                .GetMethod("Deserialize", BindingFlags.Public | BindingFlags.Instance);
                            if (deserialize == null)
                                throw new InvalidOperationException("serializer has no Deserialize method");
                            object desTask = deserialize.Invoke(serializer,
                                new object[] { blob.Data, token });
                            dataTile = await AwaitDeserializerTask(desTask);
                        }
                        catch (Exception e)   // vanilla per-tile catch: log and fail this tile
                        {
                            ModPackLog.Error("exception during loading file: " + blob.Name, e);
                        }
                    }
                    if (blob != null) blob.Data = null;
                    if (dataTile == null)
                    {
                        // vanilla logs before returning false; a silent false here would be
                        // indistinguishable from a hang (this is how the 2026-11-14 bug hid)
                        ModPackLog.Error("tile deserialized to null: "
                            + (blob != null ? blob.Name : TileName(tileList[j])), null);
                        return false;
                    }
                    if (reassignID) ClearAddedIds(dataTile);
                    dataTiles.Add(dataTile);
                    if (idAssigner != null) _getHighestId.Invoke(idAssigner, new object[] { dataTile });
                    if (progress != null) progress((float)dataTiles.Count / tilesCount);
                }

                // Vanilla's second loop: Add() runs only after every tile has loaded, so a
                // failed load leaves the map data untouched (nothing half-added).
                RequireCurrentLoad(generation, token);
                foreach (object dataTile in dataTiles)
                {
                    RequireCurrentLoad(generation, token);
                    _add.Invoke(instance, new object[] { dataTile });
                }
                return true;
            }
            catch (OperationCanceledException) { return false; }
            catch (Exception e)
            {
                // Absolute invariant: this task completes the way vanilla completes - `false`
                // on failure, never a faulted task (a faulted task is what stalled the game
                // on 2026-11-14).
                if (generation == Volatile.Read(ref _loadGeneration) && !token.IsCancellationRequested)
                    ModPackLog.Warn("load-speed parallel load failed: " + e.Message);
                return false;
            }
            finally { EndLoad(lifetime); }
        }

        /// <summary>
        /// Resolve the four per-tile IO helpers once. RefCache logs a Warn on a miss
        /// (required = true): these are not optional probes - losing one = no tiles load.
        /// </summary>
        private static void EnsureTileReflections(object cacheParameters)
        {
            if (cacheParameters == null) return;
            Type ct = cacheParameters.GetType();
            if (ct == _cacheParamsType && _getCachePath != null) return;
            _cacheParamsType = ct;
            _getCachePath = RefCache.Method(ct, "GetCachePath", 0);
            _getJsonName = RefCache.Method(ct, "GetFileName",
                new[] { typeof(string), typeof(string) });
            _getBinaryName = RefCache.Method(ct, "GetFileName",
                new[] { typeof(string) });
            _fileExists = RefCache.Method(ct, "FileExists", new[] { typeof(string) });
        }

        /// <summary>IO only: mirror the vanilla private per-tile loader up to the deserialize
        /// call. A null blob = vanilla's per-tile failure (logged, becomes `false` in phase 2).</summary>
        private static async Task<TileBlob> ReadTile(object cacheParameters, string tileName,
            CancellationToken token)
        {
            try
            {
                EnsureTileReflections(cacheParameters);
                if (_getCachePath == null || _getJsonName == null
                    || _getBinaryName == null || _fileExists == null)
                    return null;

                // vanilla skips a tile whose cache path is empty (private loader returns null)
                string cachePath = (string)_getCachePath.Invoke(cacheParameters, null);
                if (string.IsNullOrEmpty(cachePath)) return null;

                string jsonName = (string)_getJsonName.Invoke(cacheParameters,
                    new object[] { tileName, "json" });
                bool useJson = (bool)_fileExists.Invoke(cacheParameters, new object[] { jsonName });
                string fileName = useJson
                    ? jsonName
                    : (string)_getBinaryName.Invoke(cacheParameters, new object[] { tileName });

                Task<byte[]> diskTask = (Task<byte[]>)_loadFromDisk.Invoke(null,
                    new object[] { cacheParameters, fileName, token });
                byte[] data = await diskTask;
                return new TileBlob { Data = data, UseJson = useJson, Name = tileName };
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception)
            {
                return null;   // vanilla per-tile catch: a failed read is a null tile
            }
        }

        private static async Task<object> AwaitDeserializerTask(object task)
        {
            if (task == null)
            {
                ModPackLog.Warn("deserialize returned no task");
                return null;
            }
            // The runtime type of an async method's task is NOT Task<T> itself: .NET Core+
            // returns an internal AsyncStateMachineBox<T> deriving from Task<T>. Walk the base
            // type chain to the first Task<T> ancestor instead of checking GetType() directly.
            Type t = task.GetType();
            while (t != null && (!t.IsGenericType || t.GetGenericTypeDefinition() != typeof(Task<>)))
                t = t.BaseType;
            if (t == null)
            {
                ModPackLog.Warn("deserialize task is not Task<T>: " + task.GetType().FullName);
                return null;
            }
            MethodInfo closed = _awaitGeneric.MakeGenericMethod(t.GetGenericArguments()[0]);
            return await (Task<object>)closed.Invoke(null, new object[] { task });
        }

        private static async Task<object> AwaitGenericResult<T>(Task<T> task)
        {
            return await task;
        }

        /// <summary>Vanilla divides progress by tileGrid.TilesCount, not the local list count.</summary>
        private static int ResolveTilesCount(object tileGrid, int fallback)
        {
            try
            {
                PropertyInfo count = tileGrid.GetType().GetProperty("TilesCount",
                    BindingFlags.Public | BindingFlags.Instance);
                if (count != null)
                {
                    object value = count.GetValue(tileGrid, null);
                    if (value is int && (int)value > 0) return (int)value;
                }
            }
            catch (Exception) { }
            return fallback;
        }

        private static string TileName(object tile)
        {
            if (tile == null || _googleTile == null) return "";
            try
            {
                object googleTile = _googleTile.GetValue(tile, null);
                return googleTile == null ? "" : googleTile.ToString();
            }
            catch (Exception)
            {
                return "";
            }
        }

        private static void ClearAddedIds(object dataTile)
        {
            try
            {
                if (dataTile == null) return;
                MethodInfo clear = _clearAddedIds;
                if (clear == null || clear.DeclaringType != dataTile.GetType())
                {
                    clear = dataTile.GetType().GetMethod("ClearAddedObjectsID",
                        BindingFlags.Public | BindingFlags.Instance);
                    _clearAddedIds = clear;
                }
                if (clear != null) clear.Invoke(dataTile, null);
            }
            catch (Exception)
            {
                // vanilla treats a failed id clear as fatal; we keep it best-effort so a
                // schema change degrades to re-assignment rather than a failed load
            }
        }
    }
}
