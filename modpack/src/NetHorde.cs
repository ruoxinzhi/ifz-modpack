using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

namespace IFZ.ModPack
{
    /// <summary>One wave as the host spawned it: identity + the groups it is made of.</summary>
    public sealed class WaveState
    {
        public string Id;
        public readonly List<WaveGroup> Groups = new List<WaveGroup>();
    }

    public sealed class WaveGroup
    {
        public string HostGroupId;
        public string Draft;
        public float X, Z;
        public int Members;
        /// <summary>Seat whose base this group was aimed at ("" = the main HQ).</summary>
        public string TargetOwner;
    }

    /// <summary>
    /// One wave, rolled by the host, spawned by both.
    ///
    /// The guest must not roll its *own* wave - that would be a different attack (R2).
    /// But it must still have a wave, because the game's alerts, event cards and kill
    /// counters hang off the wave object (Swarm), not off loose people. So:
    ///
    ///   1. the guest stops making its own decision (prefix on
    ///      SwarmSpawner.OnHourChanged - a private void, SwarmSpawner.cs:176, so
    ///      skipping it cannot hand a null back to a caller);
    ///   2. the host reports the wave it just spawned - Swarm.Groups holds the composition
    ///      (Swarm.cs:135), Group.Type gives the look, Group.Characters the strength;
    ///   3. the guest rebuilds exactly that: Swarm.Factory.Create(id) (Swarm.cs:46) plus
    ///      Swarm.Add(Group) (:445) for each group created by the official GroupBuilder.
    ///
    /// So the guest's own world still contains a real wave that its own systems can see,
    /// and it is the same wave the host is fighting.
    /// </summary>
    public static class NetHorde
    {
        private const string HarmonyId = "ifz.modpack.horde";

        private static HarmonyLib.Harmony _harmony;
        private static bool _suppress;
        private static bool _hostHook;

        private static Type _swarmType;
        private static PropertyInfo _swarmGroups;
        private static PropertyInfo _swarmId;
        private static MethodInfo _swarmAdd;
        private static MethodInfo _swarmFactoryCreate;
        private static Type _factoryType;
        private static Type _groupType;
        private static PropertyInfo _groupTypeProp;
        private static PropertyInfo _groupChars;
        private static PropertyInfo _targetHandler;
        private static PropertyInfo _handlerTarget;
        private static MethodInfo _setGroupTarget;
        private static PropertyInfo _groupTransform;
        private static PropertyInfo _groupPosition;
        private static MethodInfo _getDraftByName;
        private static object _groupsConfig;
        private static MethodInfo _build;

        private static readonly Dictionary<string, WaveState> Seen = new Dictionary<string, WaveState>();
        private static int _wavesApplied;
        private static int _groupsBuilt;

        public static bool Installed { get { return _harmony != null; } }
        public static bool Suppressed { get { return _suppress; } }
        public static bool HostHook { get { return _hostHook; } }
        public static bool SeenWave(string id) { return id != null && Seen.ContainsKey(id); }
        public static int WavesApplied { get { return _wavesApplied; } }
        public static int GroupsBuilt { get { return _groupsBuilt; } }

        /// <summary>Only a joined guest stops rolling its own waves; the host keeps rolling.</summary>
        public static bool ShouldSuppress(bool hosting, bool inSession)
        {
            return inSession && !hosting;
        }

        // ------------------------------------------------------------- lifecycle

        /// <summary>
        /// Guest: stop rolling, and be ready to rebuild the host's waves.
        /// Host: keep rolling, and report every wave.
        /// </summary>
        public static bool Install(bool hosting)
        {
            Bind();
            if (hosting) return InstallHostHook();
            return InstallGuestGuard();
        }

        private static bool InstallGuestGuard()
        {
            if (_harmony != null) return true;
            try
            {
                Type spawner = ReflectionUtil.FindType("Gameplay.Units.Spawning.SwarmSpawner");
                if (spawner == null) return false;
                MethodInfo target = spawner.GetMethod("OnHourChanged",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                if (target == null) return false;
                MethodInfo prefix = typeof(NetHorde).GetMethod("DecidePrefix",
                    BindingFlags.NonPublic | BindingFlags.Static);
                if (prefix == null) return false;
                _harmony = new HarmonyLib.Harmony(HarmonyId);
                _harmony.Patch(target, new HarmonyLib.HarmonyMethod(prefix), null);
                ModPackLog.Info("horde: the host rolls the waves, we rebuild them");
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("horde guard: " + e.Message);
                _harmony = null;
                return false;
            }
        }

        private static bool InstallHostHook()
        {
            if (_harmony != null) return _hostHook;
            try
            {
                Type spawner = ReflectionUtil.FindType("Gameplay.Units.Spawning.SwarmSpawner");
                if (spawner == null) return false;
                MethodInfo target = spawner.GetMethod("SpawnSwarm",
                    BindingFlags.Public | BindingFlags.Instance);
                if (target == null) return false;
                MethodInfo postfix = typeof(NetHorde).GetMethod("SpawnedPostfix",
                    BindingFlags.NonPublic | BindingFlags.Static);
                if (postfix == null) return false;
                _harmony = new HarmonyLib.Harmony(HarmonyId);
                _harmony.Patch(target, null, new HarmonyLib.HarmonyMethod(postfix));
                _hostHook = true;
                ModPackLog.Info("horde: reporting every wave we roll");
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("horde host hook: " + e.Message);
                _harmony = null;
                return false;
            }
        }

        public static void Uninstall()
        {
            if (_harmony != null)
            {
                try { _harmony.UnpatchAll(HarmonyId); }
                catch (Exception) { }
            }
            _harmony = null;
            _suppress = false;
            _hostHook = false;
        }

        /// <summary>Stop this machine from rolling its own waves.</summary>
        public static void Suppress() { _suppress = true; }

        /// <summary>Roll waves again (session ended).</summary>
        public static void Resume() { _suppress = false; }

        /// <summary>True = run the game's own hourly roll. Asserted offline.</summary>
        public static bool ShouldRunHourlySpawn()
        {
            return !_suppress;
        }

        private static bool DecidePrefix()
        {
            return ShouldRunHourlySpawn();
        }

        // ------------------------------------------------------------ host side

        /// <summary>Broadcast sink, set by the facade (null = not connected yet).</summary>
        public static Action<WaveState> OnWaveSpawned;

        /// <summary>Postfix on SpawnSwarm: read the wave we just made and report it.</summary>
        private static void SpawnedPostfix(object __result)
        {
            Report(__result);
        }

        /// <summary>
        /// Broadcast the wave again after the host has aimed its groups at their bases.
        /// The first report (at spawn) has no targets yet; this one carries the owners.
        /// </summary>
        public static void Report(object swarm)
        {
            if (swarm == null || OnWaveSpawned == null) return;
            WaveState wave = Describe(swarm);
            if (wave == null || wave.Groups.Count == 0) return;
            try { OnWaveSpawned(wave); }
            catch (Exception e) { ModPackLog.Warn("horde report: " + e.Message); }
        }

        private static WaveState Describe(object swarm)
        {
            try
            {
                var wave = new WaveState();
                object id = _swarmId == null ? null : _swarmId.GetValue(swarm, null);
                wave.Id = id == null ? "wave-" + DateTime.UtcNow.Ticks : id.ToString();
                IEnumerable groups = _swarmGroups == null ? null
                    : _swarmGroups.GetValue(swarm, null) as IEnumerable;
                if (groups == null) return wave;
                foreach (object group in groups)
                {
                    if (group == null) continue;
                    float x, z;
                    if (!ReadPosition(group, out x, out z)) continue;
                    int members = 0;
                    try
                    {
                        ICollection list = _groupChars.GetValue(group, null) as ICollection;
                        if (list != null) members = list.Count;
                    }
                    catch (Exception) { }
                    string draft = null;
                    try { draft = _groupTypeProp == null ? null : _groupTypeProp.GetValue(group, null) as string; }
                    catch (Exception) { }
                    string hostId = null;
                    try
                    {
                        PropertyInfo idProp = _groupType.GetProperty("Id",
                            BindingFlags.Public | BindingFlags.Instance);
                        hostId = idProp == null ? null : idProp.GetValue(group, null) as string;
                    }
                    catch (Exception) { }
                    wave.Groups.Add(new WaveGroup
                    {
                        HostGroupId = hostId,
                        Draft = draft,
                        X = x,
                        Z = z,
                        Members = members,
                        TargetOwner = OwnerOfTarget(group)
                    });
                }
                return wave;
            }
            catch (Exception) { return null; }
        }

        // ----------------------------------------------------------- guest side

        /// <summary>Rebuild the host's wave here: a real wave object holding real groups.</summary>
        public static bool ApplyWave(WaveState wave)
        {
            if (wave == null || string.IsNullOrEmpty(wave.Id)) return false;
            if (Seen.ContainsKey(wave.Id))
            {
                // A later report of the same wave carries the owners the host chose
                // after spawning; aim our rebuilt groups instead of ignoring it.
                AimWave(wave);
                return false;
            }
            Seen[wave.Id] = wave;

            object swarm = null;
            if (_swarmFactoryCreate != null && _factoryInstance != null)
            {
                try { swarm = _swarmFactoryCreate.Invoke(_factoryInstance, new object[] { wave.Id }); }
                catch (Exception) { swarm = null; }
            }
            int built = 0;
            for (int i = 0; i < wave.Groups.Count; i++)
            {
                WaveGroup g = wave.Groups[i];
                object group = BuildGroup(g);
                if (group == null) continue;
                built++;
                if (!string.IsNullOrEmpty(g.HostGroupId))
                    NetGroups.Register(g.HostGroupId, group);
                if (!string.IsNullOrEmpty(g.TargetOwner)) AimAt(group, g.TargetOwner);
                if (swarm != null && _swarmAdd != null)
                {
                    try { _swarmAdd.Invoke(swarm, new[] { group }); }
                    catch (Exception) { }
                }
            }
            _groupsBuilt += built;
            if (built > 0) _wavesApplied++;
            if (swarm == null)
                ModPackLog.Warn("wave " + wave.Id + ": rebuilt groups without a wave object");
            return built > 0;
        }

        private static object BuildGroup(WaveGroup g)
        {
            if (_build == null || _groupsConfig == null || _getDraftByName == null) return null;
            try
            {
                object draft = string.IsNullOrEmpty(g.Draft)
                    ? null : _getDraftByName.Invoke(_groupsConfig, new object[] { g.Draft });
                if (draft == null) return null;
                object builder = GameBridge.Resolve("Gameplay.Units.GroupBuilder");
                if (builder == null) return null;
                Type t = builder.GetType();
                Call(t, builder, "Clear");
                Call(t, builder, "SetCharactersCountToCreate", Math.Max(1, g.Members));
                Call(t, builder, "SetPosition", NewVector(g.X, 0f, g.Z));
                return _build.Invoke(builder, new[] { draft });
            }
            catch (Exception e)
            {
                ModPackLog.Warn("wave group: " + e.Message);
                return null;
            }
        }

        /// <summary>Which seat's base this group is currently chewing on (null = main HQ).</summary>
        private static string OwnerOfTarget(object group)
        {
            if (group == null || _targetHandler == null || _handlerTarget == null) return null;
            try
            {
                object handler = _targetHandler.GetValue(group, null);
                object target = handler == null ? null : _handlerTarget.GetValue(handler, null);
                return NetBases.OwnerOfStructure(target);
            }
            catch (Exception) { return null; }
        }

        /// <summary>Aim a rebuilt group at the same seat's base as the host's group.</summary>
        private static bool AimAt(object group, string owner)
        {
            if (group == null || string.IsNullOrEmpty(owner) || _setGroupTarget == null) return false;
            NetBases.Base b = NetBases.Of(owner);
            object structure = b == null ? null : b.Structure;
            if (structure == null) return false;
            try
            {
                object handler = _targetHandler == null ? null : _targetHandler.GetValue(group, null);
                if (handler == null) return false;
                _setGroupTarget.Invoke(handler, new[] { structure, (object)false });
                return true;
            }
            catch (Exception) { return false; }
        }

        private static void AimWave(WaveState wave)
        {
            if (wave == null) return;
            for (int i = 0; i < wave.Groups.Count; i++)
            {
                WaveGroup g = wave.Groups[i];
                if (string.IsNullOrEmpty(g.HostGroupId) || string.IsNullOrEmpty(g.TargetOwner)) continue;
                AimAt(NetGroups.ByHostId(g.HostGroupId), g.TargetOwner);
            }
        }

        public static void Reset()
        {
            Seen.Clear();
            _wavesApplied = 0;
            _groupsBuilt = 0;
            _suppress = false;
        }

        // ---------------------------------------------------------------- bind

        public static bool Bind()
        {
            try
            {
                _swarmType = ReflectionUtil.FindType("Gameplay.Units.Swarms.Swarm");
                if (_swarmType == null) return false;
                _swarmGroups = _swarmType.GetProperty("Groups",
                    BindingFlags.Public | BindingFlags.Instance);
                _swarmId = _swarmType.GetProperty("Id", BindingFlags.Public | BindingFlags.Instance);
                _swarmAdd = _swarmType.GetMethod("Add", BindingFlags.Public | BindingFlags.Instance,
                    null, new[] { ReflectionUtil.FindType("Gameplay.Units.Group") }, null);
                _factoryType = _swarmType.GetNestedType("Factory", BindingFlags.Public | BindingFlags.NonPublic);
                if (_factoryType != null)
                {
                    object factory = GameBridge.ResolveType(_factoryType);
                    MethodInfo create = _factoryType.GetMethod("Create",
                        BindingFlags.Public | BindingFlags.Instance);
                    if (factory != null && create != null)
                    {
                        _factoryInstance = factory;
                        _swarmFactoryCreate = create;   // Create(string id) -> Swarm
                    }
                }

                _groupType = ReflectionUtil.FindType("Gameplay.Units.Group");
                if (_groupType != null)
                {
                    _groupTypeProp = _groupType.GetProperty("Type", BindingFlags.Public | BindingFlags.Instance);
                    _targetHandler = _groupType.GetProperty("TargetHandler",
                        BindingFlags.Public | BindingFlags.Instance);
                    if (_targetHandler != null)
                    {
                        Type handler = _targetHandler.PropertyType;
                        _handlerTarget = handler.GetProperty("Target",
                            BindingFlags.Public | BindingFlags.Instance);
                        _setGroupTarget = handler.GetMethod("SetTarget",
                            BindingFlags.Public | BindingFlags.Instance);
                    }
                    _groupChars = _groupType.GetProperty("Characters",
                        BindingFlags.Public | BindingFlags.Instance);
                    Component();
                }

                Type config = ReflectionUtil.FindType("Gameplay.Units.Enemy.GroupsConfig");
                if (config != null)
                {
                    _getDraftByName = config.GetMethod("GetDraftByName",
                        BindingFlags.Public | BindingFlags.Instance);
                    _groupsConfig = ResolveConfig(config);
                }
                Type builder = ReflectionUtil.FindType("Gameplay.Units.GroupBuilder");
                if (builder != null)
                    foreach (MethodInfo m in builder.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                        if (m.Name == "Build" && m.GetParameters().Length == 1) { _build = m; break; }
                return _swarmType != null;
            }
            catch (Exception) { return false; }
        }

        private static object _factoryInstance;

        private static void Component()
        {
            Type component = ReflectionUtil.FindType("UnityEngine.Component");
            if (component == null) return;
            _groupTransform = component.GetProperty("transform", BindingFlags.Public | BindingFlags.Instance);
            if (_groupTransform != null)
                _groupPosition = _groupTransform.PropertyType.GetProperty("position",
                    BindingFlags.Public | BindingFlags.Instance);
        }

        private static bool ReadPosition(object group, out float x, out float z)
        {
            x = z = 0f;
            try
            {
                object transform = _groupTransform == null ? null : _groupTransform.GetValue(group, null);
                object v = transform == null || _groupPosition == null
                    ? null : _groupPosition.GetValue(transform, null);
                if (v == null) return false;
                UnityEngine.Vector3 p = (UnityEngine.Vector3)v;
                x = p.x;
                z = p.z;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static object ResolveConfig(Type configType)
        {
            try
            {
                Type configs = ReflectionUtil.FindType("JutsuGamesConfig.Runtime.Configs")
                               ?? ReflectionUtil.FindType("Ifz.Configs")
                               ?? ReflectionUtil.FindType("Configs");
                if (configs == null) return null;
                foreach (MethodInfo m in configs.GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    if (m.Name != "GetConfig" || !m.IsGenericMethodDefinition) continue;
                    if (m.GetGenericArguments().Length != 1 || m.GetParameters().Length != 0) continue;
                    object value = m.MakeGenericMethod(configType).Invoke(null, null);
                    if (value != null) return value;
                }
            }
            catch (Exception) { }
            return null;
        }

        private static object NewVector(float x, float y, float z)
        {
            Type vt = ReflectionUtil.FindType("UnityEngine.Vector3");
            return Activator.CreateInstance(vt, x, y, z);
        }

        private static void Call(Type t, object target, string name, params object[] args)
        {
            try
            {
                foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (m.Name != name || m.GetParameters().Length != args.Length) continue;
                    m.Invoke(target, args);
                    return;
                }
            }
            catch (Exception) { }
        }

        public static string Line()
        {
            if (_suppress) return "尸潮：由房主统一下发";
            if (WavesApplied > 0) return "已重建 " + WavesApplied + " 波";
            return "";
        }
    }
}
