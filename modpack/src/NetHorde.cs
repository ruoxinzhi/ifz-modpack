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
        public bool Partial; // a scouting update must not kill groups outside this recipient's view
        public readonly List<string> Retired = new List<string>();
    }

    public sealed class WaveGroup
    {
        public string HostGroupId;
        public string Draft;
        public float X, Z;
        public int Members;
        public bool Virtual;
        /// <summary>Seat whose base this group was aimed at ("" = the main HQ).</summary>
        public string TargetOwner;
    }

    /// <summary>
    /// Native swarms use Wave snapshots; loose physical event groups use NetGroups.
    /// Loose virtual event groups have a separate inventory so they retain their
    /// native representation without acquiring a synthetic Swarm or physical body.
    /// </summary>
    public static class NetHorde
    {
        private const string HarmonyId = "ifz.modpack.horde";
        public const string VirtualGroupsId = "\0IFZ-VIRTUAL-GROUPS-1";

        private static HarmonyLib.Harmony _harmony;
        private static bool _suppress;
        private static bool _hostHook;
        private static bool _preserveMirrors;
        private static bool _receivingBaseline;
        private static readonly HashSet<string> BaselineWaves = new HashSet<string>();
        private static readonly HashSet<string> BaselinePhysical = new HashSet<string>();
        private static readonly HashSet<string> BaselineLooseVirtuals = new HashSet<string>();
        private static readonly Dictionary<string, object> LooseVirtuals = new Dictionary<string, object>();
        private static readonly Dictionary<string, object> PhysicalMirrors = new Dictionary<string, object>();
        private static readonly Dictionary<string, WaveState> PendingWaves = new Dictionary<string, WaveState>();
        private static readonly Dictionary<string, object> PendingPhysicalRetirements = new Dictionary<string, object>();
        private static readonly Dictionary<string, object> PendingVirtualRetirements = new Dictionary<string, object>();
        private static int _pendingWaveCursor, _pendingPhysicalCursor, _pendingVirtualCursor;

        private static Type _swarmType;
        private static PropertyInfo _swarmGroups;
        private static PropertyInfo _swarmVirtualGroups;
        private static PropertyInfo _swarmId;
        private static PropertyInfo _swarmMovement;
        private static MethodInfo _swarmMovementTeleport;
        private static MethodInfo _swarmAdd;
        private static MethodInfo _swarmVirtualAdd;
        private static MethodInfo _spawnerCreate;
        private static MethodInfo _swarmFactoryCreate;
        private static Type _factoryType;
        private static Type _groupType;
        private static PropertyInfo _groupTypeProp;
        private static PropertyInfo _groupChars;
        private static Type _virtualGroupType;
        private static PropertyInfo _virtualId;
        private static PropertyInfo _virtualTypeProp;
        private static PropertyInfo _virtualChars;
        private static PropertyInfo _targetHandler;
        private static PropertyInfo _handlerTarget;
        private static MethodInfo _setGroupTarget;
        private static PropertyInfo _groupTransform;
        private static PropertyInfo _groupPosition;
        private static MethodInfo _getDraftByName;
        private static object _groupsConfig;
        private static MethodInfo _build;
        private static FieldInfo _groupIsVisible;
        private static MethodInfo _groupShow;
        private static PropertyInfo _groupCharacters;
        private static PropertyInfo _characterGameObject;
        private static PropertyInfo _characterView;
        private static PropertyInfo _viewGameObject;
        private static MethodInfo _characterIsInsideEnterable;
        private static PropertyInfo _gameObjectActiveSelf;
        private static PropertyInfo _gameObjectActiveInHierarchy;
        private static MethodInfo _characterEnableObjectAndRenderer;
        private static MethodInfo _characterEnableObject;

        private sealed class MirrorWave
        {
            public object Swarm;
            public readonly Dictionary<string, object> Virtuals = new Dictionary<string, object>();
            public readonly Dictionary<string, object> Physical = new Dictionary<string, object>();
        }

        private static readonly Dictionary<string, MirrorWave> Mirrors = new Dictionary<string, MirrorWave>();
        private static readonly HashSet<string> LastBroadcast = new HashSet<string>();

        private static readonly Dictionary<string, WaveState> Seen = new Dictionary<string, WaveState>();
        private static int _wavesApplied;
        private static int _groupsBuilt;
        private static int _receivedWaves;
        private static int _visibleGroups;
        private static int _invisibleGroups;
        private static string _lastDiagnosticFailure = "";

        public static bool Installed { get { return _harmony != null; } }
        public static bool Suppressed { get { return _suppress; } }
        public static bool HostHook { get { return _hostHook; } }
        public static bool SeenWave(string id) { return id != null && Seen.ContainsKey(id); }
        public static int WavesApplied { get { return _wavesApplied; } }
        public static int GroupsBuilt { get { return _groupsBuilt; } }
        public static int ReceivedWaves { get { return _receivedWaves; } }
        public static int VisibleGroups { get { return _visibleGroups; } }
        public static int InvisibleGroups { get { return _invisibleGroups; } }
        public static bool DiagnosticHealthy
        {
            get
            {
                bool healthy, pending; string detail;
                Diagnose(out healthy, out pending, out detail);
                return healthy;
            }
        }
        public static string DiagnosticLine()
        {
            bool healthy, pending; string detail;
            Diagnose(out healthy, out pending, out detail);
            return detail;
        }

        public static void Diagnose(out bool healthy, out bool pending, out string detail)
        {
            RefreshVisibility();
            healthy = pending = false;
            if (!Installed) { detail = "尸潮钩子未接入"; return; }
            if (!Suppressed) { detail = "客机仍在本地生成尸潮"; return; }
            string sample = _receivedWaves > 0 ? "已收到 " + _receivedWaves + " 波" : "已同步感染者";
            if (_invisibleGroups > 0)
            { detail = sample + "，但有 " + _invisibleGroups + " 组户外感染者模型异常"; return; }
            if (_visibleGroups == 0)
            {
                pending = true;
                detail = _receivedWaves == 0 && PhysicalMirrors.Count == 0
                    ? "尚未收到房主感染者样本，显隐待验证"
                    : sample + "；当前没有需显示的户外成员，显隐待验证";
                return;
            }
            healthy = true;
            detail = sample + "，感染者可见（" + _visibleGroups + " 组）";
        }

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
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (target == null) return false;
                MethodInfo prefix = typeof(NetHorde).GetMethod("DecidePrefix",
                    BindingFlags.NonPublic | BindingFlags.Static);
                if (prefix == null) return false;
                _harmony = new HarmonyLib.Harmony(HarmonyId);
                _harmony.Patch(target, new HarmonyLib.HarmonyMethod(prefix), null);
                Type events = ReflectionUtil.FindType("EventsSystem.EventsSystemController");
                MethodInfo spawn = events == null ? null : events.GetMethod("SpawnHorde",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (spawn == null) throw new MissingMethodException("EventsSystemController.SpawnHorde");
                _harmony.Patch(spawn, new HarmonyLib.HarmonyMethod(typeof(NetHorde).GetMethod("EventSpawnPrefix",
                    BindingFlags.Static | BindingFlags.NonPublic)), null);
                bool guardedSteps = false;
                foreach (Type nested in events.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (!nested.Name.StartsWith("<SpawnGroupFromAction>", StringComparison.Ordinal)) continue;
                    MethodInfo step = nested.GetMethod("MoveNext",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (step == null) continue;
                    _harmony.Patch(step, new HarmonyLib.HarmonyMethod(typeof(NetHorde).GetMethod("EventStepPrefix",
                        BindingFlags.Static | BindingFlags.NonPublic)), null);
                    guardedSteps = true;
                }
                if (!guardedSteps) throw new MissingMethodException("SpawnGroupFromAction.MoveNext");
                // Swarm.Update converts virtual groups on its own. Only the host may
                // choose the conversion frame and new physical group identities.
                foreach (string name in new[] { "ConvertGroup", "StartAttackingHq" })
                {
                    MethodInfo guestStep = _swarmType.GetMethod(name,
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (guestStep != null)
                        _harmony.Patch(guestStep, new HarmonyLib.HarmonyMethod(prefix), null);
                }
                MethodInfo virtualStep = _virtualGroupType == null ? null : _virtualGroupType.GetMethod("TryConvertingGroup",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                if (virtualStep != null) _harmony.Patch(virtualStep, new HarmonyLib.HarmonyMethod(prefix), null);
                ModPackLog.Info("horde: the host rolls the waves, we rebuild them");
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("horde guard: " + e.Message);
                if (_harmony != null) _harmony.UnpatchAll(HarmonyId);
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
                if (_swarmAdd != null)
                    _harmony.Patch(_swarmAdd, null, new HarmonyLib.HarmonyMethod(
                        typeof(NetHorde).GetMethod("MaterializedPostfix", BindingFlags.NonPublic | BindingFlags.Static)));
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
            // A disconnected guest retains the same scene until its reconnect
            // baseline arrives. Pending native event coroutines remain guarded.
            if (_preserveMirrors && !_hostHook) return;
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

        private static bool EventSpawnPrefix(ref bool __result)
        {
            if (!_suppress) return true;
            __result = true;
            return false;
        }

        private static bool EventStepPrefix(ref bool __result)
        {
            if (!_suppress) return true;
            __result = false;
            return false;
        }

        // ------------------------------------------------------------ host side

        /// <summary>Broadcast sink, set by the facade (null = not connected yet).</summary>
        public static Action<WaveState> OnWaveSpawned;

        /// <summary>Postfix on SpawnSwarm: read the wave we just made and report it.</summary>
        private static void SpawnedPostfix(object __result)
        {
            Report(__result);
        }

        private static void MaterializedPostfix(object __instance)
        {
            Report(__instance);
        }

        /// <summary>Also covers event-created and already active waves for late joiners.</summary>
        public static List<WaveState> Collect(bool broadcast = false)
        {
            var result = new List<WaveState>();
            object spawner = GameBridge.Resolve("Gameplay.Units.Spawning.SwarmSpawner");
            IEnumerable swarms = GameBridge.Member(spawner, "Swarms") as IEnumerable;
            if (swarms == null) return result;
            var live = new HashSet<string>();
            foreach (object swarm in swarms)
            {
                if (!GameBridge.Alive(swarm)) continue;
                WaveState wave = Describe(swarm);
                if (wave == null || string.IsNullOrEmpty(wave.Id)) continue;
                result.Add(wave); live.Add(wave.Id);
            }
            if (broadcast)
            {
                foreach (string id in LastBroadcast)
                    if (!live.Contains(id)) result.Add(new WaveState { Id = id });
                LastBroadcast.Clear();
                foreach (string id in live) LastBroadcast.Add(id);
            }
            else
            {
                // A late-join baseline has already exposed these waves to that guest.
                // Keep them in the retirement set even if one disappears before the
                // first periodic sweep.
                LastBroadcast.UnionWith(live);
            }
            return result;
        }

        public static NetMessage CollectVirtualGroups()
        {
            var inventory = new WaveState { Id = VirtualGroupsId };
            object controller = GameBridge.Resolve("Gameplay.Units.Enemy.VirtualGroupsController");
            IEnumerable groups = GameBridge.Member(controller, "Groups") as IEnumerable;
            if (groups == null) return null;
            var swarmGroups = new HashSet<object>();
            object spawner = GameBridge.Resolve("Gameplay.Units.Spawning.SwarmSpawner");
            IEnumerable swarms = GameBridge.Member(spawner, "Swarms") as IEnumerable;
            if (swarms != null)
                foreach (object swarm in swarms)
                {
                    IEnumerable members = GameBridge.Member(swarm, "VirtualGroups") as IEnumerable;
                    if (members != null) foreach (object group in members) swarmGroups.Add(group);
                }
            if (groups != null)
                foreach (object group in groups)
                {
                    if (!GameBridge.Alive(group) || swarmGroups.Contains(group)
                        || object.Equals(GameBridge.Member(group, "IsInSwarm"), true)
                        || string.Equals(Convert.ToString(GameBridge.Member(group, "Fraction")), "Player", StringComparison.Ordinal)) continue;
                    int members = CountMembers(group, _virtualChars);
                    string id = ReadString(group, _virtualId);
                    float x, z;
                    if (members <= 0 || string.IsNullOrEmpty(id) || !ReadPosition(group, out x, out z)) continue;
                    inventory.Groups.Add(new WaveGroup { HostGroupId = id, Draft = ReadString(group, _virtualTypeProp),
                        Members = members, Virtual = true, X = x, Z = z });
                }
            return new NetMessage(NetMsg.Wave, NetCmd.EncWave(inventory).Payload);
        }

        public static bool ApplyWaveMessage(NetMessage message)
        {
            if (message == null || message.Type != NetMsg.Wave) return false;
            WaveState wave = NetCmd.DecWave(message.Payload);
            return string.Equals(wave.Id, VirtualGroupsId, StringComparison.Ordinal)
                ? ApplyVirtualGroups(message.Payload) : ApplyWave(wave);
        }

        public static bool ApplyVirtualGroups(byte[] payload)
        {
            WaveState inventory = NetCmd.DecWave(payload);
            var wanted = new HashSet<string>();
            bool complete = true;
            foreach (WaveGroup state in inventory.Groups)
            {
                if (state == null || !state.Virtual || state.Members <= 0 || string.IsNullOrEmpty(state.HostGroupId))
                { complete = false; continue; }
                if (!wanted.Add(state.HostGroupId)) { complete = false; continue; }
                PendingVirtualRetirements.Remove(state.HostGroupId);
                if (_receivingBaseline) BaselineLooseVirtuals.Add(state.HostGroupId);
                object group;
                if (!LooseVirtuals.TryGetValue(state.HostGroupId, out group) || !GameBridge.Alive(group))
                {
                    group = BuildVirtual(state);
                    if (!GameBridge.Alive(group)) { complete = false; continue; }
                    LooseVirtuals[state.HostGroupId] = group;
                }
                if (!ReconcileVirtualMembers(group, state.Members)) complete = false;
                WriteVirtualPosition(group, state.X, state.Z);
            }
            if (complete)
            {
                var removed = new List<string>();
                foreach (var group in LooseVirtuals)
                    if (!wanted.Contains(group.Key))
                    {
                        Retire(group.Value);
                        if (!GameBridge.Alive(group.Value) || CountMembers(group.Value, _virtualChars) == 0) removed.Add(group.Key);
                        else { complete = false; PendingVirtualRetirements[group.Key] = group.Value; }
                    }
                foreach (string id in removed) LooseVirtuals.Remove(id);
            }
            return complete;
        }

        public static int ApplyPhysicalGroups(byte[] payload)
        {
            return ApplyPhysicalGroupsWithOrder(payload, 0U, 0UL, 0U);
        }

        public static int ApplyPhysicalGroupsWithOrder(byte[] payload, uint fastSequence,
            ulong fastTimestamp, uint fastWatermark)
        {
            List<GroupState> states = NetCmd.DecGroups(payload, fastSequence != 0U);
            if (fastSequence != 0U)
            {
                for (int i = 0; i < states.Count; i++)
                    if (states[i] != null)
                    {
                        states[i].FastSequence = fastSequence;
                        states[i].FastTimestamp = fastTimestamp;
                    }
            }
            else if (fastWatermark != 0U)
                for (int j = 0; j < states.Count; j++)
                    if (states[j] != null) states[j].FastWatermark = fastWatermark;
            var accepted = new List<GroupState>();
            int applied = NetGroups.Apply(states, accepted);
            foreach (GroupState state in accepted)
            {
                if (state == null || string.IsNullOrEmpty(state.Id)) continue;
                if (_receivingBaseline && state.Members > 0) BaselinePhysical.Add(state.Id);
                if (state.Members > 0) PendingPhysicalRetirements.Remove(state.Id);
                if (!string.IsNullOrEmpty(state.Owner)) { PhysicalMirrors.Remove(state.Id); continue; }
                object group = NetGroups.ByHostId(state.Id);
                if (state.Members > 0 && GameBridge.Alive(group))
                {
                    if (IsInfected(group))
                    {
                        PhysicalMirrors[state.Id] = group;
                        if (!EnsureVisible(group)) _lastDiagnosticFailure = "physical group model unavailable: " + state.Id;
                    }
                }
                else if (state.Members <= 0)
                {
                    if (GameBridge.Alive(group) && CountMembers(group, _groupChars) > 0)
                    {
                        PhysicalMirrors[state.Id] = group;
                        PendingPhysicalRetirements[state.Id] = group;
                    }
                    else PhysicalMirrors.Remove(state.Id);
                }
            }
            return applied;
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
            try
            {
                OnWaveSpawned(wave);
                LastBroadcast.Add(wave.Id);
            }
            catch (Exception e) { ModPackLog.Warn("horde report: " + e.Message); }
        }

        private static WaveState Describe(object swarm)
        {
            try
            {
                var wave = new WaveState();
                object id = _swarmId == null ? null : _swarmId.GetValue(swarm, null);
                wave.Id = id == null ? "wave-" + DateTime.UtcNow.Ticks : id.ToString();
                // SwarmSpawner.CreateSwarm creates VirtualGroup objects first. They are
                // the only infected bodies that exist at SpawnSwarm postfix time; omitting
                // this collection makes the guest receive no wave until a later conversion
                // (and in practice it often never receives one at all).
                AddGroups(wave, swarm, _swarmVirtualGroups, _virtualTypeProp, _virtualChars,
                          _virtualGroupType, true);
                AddGroups(wave, swarm, _swarmGroups, _groupTypeProp, _groupChars,
                          _groupType, false);
                return wave;
            }
            catch (Exception) { return null; }
        }

        private static void AddGroups(WaveState wave, object swarm, PropertyInfo collection,
                                      PropertyInfo draftProp, PropertyInfo charsProp,
                                      Type itemType, bool virtualGroups)
        {
            if (wave == null || collection == null) return;
            IEnumerable groups;
            try { groups = collection.GetValue(swarm, null) as IEnumerable; }
            catch (Exception) { return; }
            if (groups == null) return;
            foreach (object group in groups)
            {
                if (group == null) continue;
                float x, z;
                if (!(virtualGroups ? ReadPosition(swarm, out x, out z) : ReadPosition(group, out x, out z)))
                {
                    // The virtual group's transform is assigned by Swarm.Update on the
                    // next frame. SpawnSwarm's postfix runs before that update, so use the
                    // authoritative swarm position for the initial snapshot.
                    if (!ReadPosition(swarm, out x, out z)) continue;
                }
                int members = CountMembers(group, charsProp);
                if (members <= 0) continue;
                string draft = ReadString(group, draftProp);
                string hostId = ReadString(group, virtualGroups ? _virtualId :
                    (itemType == null ? null : itemType.GetProperty("Id",
                        BindingFlags.Public | BindingFlags.Instance)));
                if (string.IsNullOrEmpty(hostId)) continue;
                wave.Groups.Add(new WaveGroup
                {
                    HostGroupId = hostId,
                    Draft = draft,
                    X = x,
                    Z = z,
                    Members = members,
                    Virtual = virtualGroups,
                    TargetOwner = virtualGroups ? null : OwnerOfTarget(group)
                });
            }
        }

        private static int CountMembers(object group, PropertyInfo charsProp)
        {
            if (group == null || charsProp == null) return 0;
            try
            {
                object value = charsProp.GetValue(group, null);
                ICollection list = value as ICollection;
                if (list != null) return list.Count;
                int count = 0;
                IEnumerable items = value as IEnumerable;
                if (items != null) foreach (object ignored in items) count++;
                return count;
            }
            catch (Exception) { return 0; }
        }

        private static string ReadString(object target, PropertyInfo prop)
        {
            if (target == null || prop == null) return null;
            try
            {
                object value = prop.GetValue(target, null);
                return value == null ? null : value.ToString();
            }
            catch (Exception) { return null; }
        }

        // ----------------------------------------------------------- guest side

        /// <summary>Rebuild the host's wave here: a real wave object holding real groups.</summary>
        public static bool ApplyWave(WaveState wave)
        {
            if (wave == null || string.IsNullOrEmpty(wave.Id)) return false;
            if (_receivingBaseline) BaselineWaves.Add(wave.Id);
            bool first = !Seen.ContainsKey(wave.Id);
            if (first && wave.Groups.Count > 0) _receivedWaves++;
            Seen[wave.Id] = wave;
            MirrorWave mirror;
            bool recreateSwarm = false;
            if (!Mirrors.TryGetValue(wave.Id, out mirror))
            {
                if (wave.Groups.Count == 0) { Seen.Remove(wave.Id); return false; }
                object swarm = CreateSwarm(wave.Id);
                if (swarm == null) return false;
                mirror = new MirrorWave { Swarm = swarm };
                Mirrors[wave.Id] = mirror;
            }
            else if (!GameBridge.Alive(mirror.Swarm) && wave.Groups.Count > 0)
            {
                object swarm = CreateSwarm(wave.Id);
                if (!GameBridge.Alive(swarm)) return false;
                mirror.Swarm = swarm;
                recreateSwarm = true;
            }
            int built = 0;
            var virtualIds = new HashSet<string>();
            var physicalIds = new HashSet<string>();
            bool complete = true;
            for (int pass = 0; pass < 2; pass++)
            {
                if (pass == 1 && !complete) break;
                bool wantVirtual = pass == 0;
                for (int i = 0; i < wave.Groups.Count; i++)
                {
                    WaveGroup g = wave.Groups[i];
                    if (g == null || string.IsNullOrEmpty(g.HostGroupId) || g.Members <= 0
                        || g.Virtual != wantVirtual) continue;
                    object group;
                    if (g.Virtual)
                    {
                        virtualIds.Add(g.HostGroupId);
                        if (!mirror.Virtuals.TryGetValue(g.HostGroupId, out group)
                            || !GameBridge.Alive(group) || recreateSwarm)
                        {
                            RemoveNativeGroup(mirror.Swarm, _swarmVirtualGroups, group);
                            if (!GameBridge.Alive(group)) group = BuildVirtual(g);
                            if (group == null || _swarmVirtualAdd == null) { complete = false; continue; }
                            try
                            {
                                _swarmVirtualAdd.Invoke(mirror.Swarm, new[] { group });
                                if (!ContainsNativeGroup(mirror.Swarm, _swarmVirtualGroups, group))
                                    throw new InvalidOperationException("native swarm refused virtual group");
                            }
                            catch (Exception e)
                            {
                                Retire(group); RemoveNativeGroup(mirror.Swarm, _swarmVirtualGroups, group);
                                ModPackLog.Warn("wave virtual add: " + e.Message); complete = false; continue;
                            }
                            mirror.Virtuals[g.HostGroupId] = group;
                            built++;
                        }
                        if (!ReconcileVirtualMembers(group, g.Members)) complete = false;
                        WritePosition(group, g.X, g.Z);
                        WriteSwarmPosition(mirror.Swarm, g.X, g.Z);
                        continue;
                    }
                    physicalIds.Add(g.HostGroupId);
                    if (!mirror.Physical.TryGetValue(g.HostGroupId, out group)
                        || !GameBridge.Alive(group) || recreateSwarm)
                    {
                        RemoveNativeGroup(mirror.Swarm, _swarmGroups, group);
                        // The high-rate Groups channel can beat the wave packet. Adopt its
                        // native body instead of making a second group with the same host id.
                        group = NetGroups.ByHostId(g.HostGroupId);
                        // A scouted wave carries the total, not the visible roster. Let Groups
                        // create the bodies, then adopt them on the next wave update.
                        if (wave.Partial && !GameBridge.Alive(group)) continue;
                        if (!GameBridge.Alive(group)) group = BuildGroup(g);
                        if (group == null || _swarmAdd == null) { complete = false; continue; }
                        try
                        {
                            _swarmAdd.Invoke(mirror.Swarm, new[] { group });
                            if (!ContainsNativeGroup(mirror.Swarm, _swarmGroups, group))
                                throw new InvalidOperationException("native swarm refused physical group");
                        }
                        catch (Exception e)
                        {
                            Retire(group); RemoveNativeGroup(mirror.Swarm, _swarmGroups, group);
                            NetGroups.Forget(g.HostGroupId, group);
                            ModPackLog.Warn("wave group add: " + e.Message); complete = false; continue;
                        }
                        mirror.Physical[g.HostGroupId] = group;
                        NetGroups.Register(g.HostGroupId, group);
                        built++;
                    }
                    if (!EnsureVisible(group))
                        _lastDiagnosticFailure = "感染者组 " + g.HostGroupId + " 未能启用渲染";
                    WriteSwarmPosition(mirror.Swarm, g.X, g.Z);
                    // Native Swarm.Add always targets the global HQ, so aim afterwards.
                    if (!string.IsNullOrEmpty(g.TargetOwner)) AimAt(group, g.TargetOwner);
                }
            }
            for (int i = 0; i < wave.Retired.Count; i++) complete = RetireKnown(mirror, wave.Retired[i]) & complete;
            // Add the replacements first. Killing the last virtual member first would
            // make the native swarm destroy itself before its physical groups arrive.
            if (complete && !wave.Partial)
            {
                complete = RetireMissing(mirror.Virtuals, virtualIds, mirror.Swarm, _swarmVirtualGroups)
                    & RetireMissing(mirror.Physical, physicalIds, mirror.Swarm, _swarmGroups);
            }
            _groupsBuilt += built;
            RefreshVisibility();
            if (first && built > 0) _wavesApplied++;
            if (wave.Groups.Count == 0 && complete && mirror.Virtuals.Count == 0 && mirror.Physical.Count == 0)
            {
                UnityEngine.Component empty = mirror.Swarm as UnityEngine.Component;
                if (empty != null) UnityEngine.Object.Destroy(empty.gameObject);
                Mirrors.Remove(wave.Id); Seen.Remove(wave.Id);
            }
            if (complete) PendingWaves.Remove(wave.Id);
            else PendingWaves[wave.Id] = wave;
            return built > 0;
        }

        public static void ApplyPending()
        {
            if (PendingWaves.Count == 0 && PendingPhysicalRetirements.Count == 0
                && PendingVirtualRetirements.Count == 0) return;
            // A retirement packet is sent once. Native callbacks may refuse or throw
            // transiently, so keep the owned body indexed until a later main-thread pass.
            foreach (string id in PendingWindow(PendingWaves, ref _pendingWaveCursor))
            { WaveState wave; if (PendingWaves.TryGetValue(id, out wave)) ApplyWave(wave); }
            RetryRetirements(PendingPhysicalRetirements, PhysicalMirrors, _groupChars, true, ref _pendingPhysicalCursor);
            RetryRetirements(PendingVirtualRetirements, LooseVirtuals, _virtualChars, false, ref _pendingVirtualCursor);
        }

        private static List<string> PendingWindow<T>(Dictionary<string, T> pending, ref int cursor)
        {
            int count = pending.Count, take = Math.Min(8, count);
            var ids = new List<string>(take);
            if (count == 0) { cursor = 0; return ids; }
            int start = cursor % count, index = 0;
            foreach (string id in pending.Keys)
                if (index++ >= start) { ids.Add(id); if (ids.Count == take) break; }
            if (ids.Count < take)
                foreach (string id in pending.Keys) { ids.Add(id); if (ids.Count == take) break; }
            cursor = (start + take) % count;
            return ids;
        }

        private static void RetryRetirements(Dictionary<string, object> pending, Dictionary<string, object> tracked,
            PropertyInfo characters, bool physical, ref int cursor)
        {
            List<string> ids = PendingWindow(pending, ref cursor);
            foreach (string id in ids)
            {
                object group = pending[id]; Retire(group);
                if (GameBridge.Alive(group) && CountMembers(group, characters) > 0) continue;
                pending.Remove(id); tracked.Remove(id);
                if (physical) NetGroups.Forget(id, group);
            }
        }

        private static void RefreshVisibility()
        {
            _visibleGroups = 0;
            _invisibleGroups = 0;
            var inspected = new HashSet<object>();
            foreach (MirrorWave mirror in Mirrors.Values)
                foreach (object group in mirror.Physical.Values)
                    if (inspected.Add(group)) CountVisibility(group);
            foreach (object group in PhysicalMirrors.Values)
                if (inspected.Add(group) && IsInfected(group))
                    CountVisibility(group);
        }

        private enum GroupVisibility { NotRequired, Visible, Missing }

        private static void CountVisibility(object group)
        {
            GroupVisibility state = InspectVisibility(group);
            if (state == GroupVisibility.Visible) _visibleGroups++;
            else if (state == GroupVisibility.Missing) _invisibleGroups++;
        }

        private static bool IsInfected(object group)
        { return string.Equals(Convert.ToString(GameBridge.Member(group, "Fraction")), "Infected", StringComparison.Ordinal); }

        /// <summary>
        /// A group built on a guest can have native alert/damage state while its
        /// renderer remains disabled. Re-enable the same native visibility path the
        /// game uses when a hidden infected group is revealed.
        /// </summary>
        private static bool EnsureVisible(object group)
        {
            if (group == null || !GameBridge.Alive(group)) return false;
            try
            {
                if (!ReadNativeGroupVisible(group) && _groupShow != null)
                    _groupShow.Invoke(group, null);
                // Show owns the native fog/hideout eligibility checks. Never turn a
                // refusal into a reveal by writing its private visibility flag.
                if (!ReadNativeGroupVisible(group)) return false;
                if (!UsesCharacterModels(group)) return true;
                object chars = _groupCharacters == null ? null : _groupCharacters.GetValue(group, null);
                IEnumerable list = chars as IEnumerable;
                if (list != null)
                    foreach (object character in list)
                    {
                        if (!GameBridge.Alive(character) || !NetVision.MemberVisible(group, character)) continue;
                        bool inside;
                        if (!TryReadInside(character, out inside)) continue;
                        object root = _characterGameObject == null ? null
                            : _characterGameObject.GetValue(character, null);
                        if (inside)
                        {
                            if (!ObjectActive(root) && _characterEnableObject != null)
                                _characterEnableObject.Invoke(character, null);
                        }
                        else if ((!ObjectActive(root) || !ObjectActive(CharacterViewObject(character)))
                                 && _characterEnableObjectAndRenderer != null)
                            _characterEnableObjectAndRenderer.Invoke(character, null);
                    }
                return InspectVisibility(group) != GroupVisibility.Missing;
            }
            catch (Exception e)
            {
                _lastDiagnosticFailure = e.GetType().Name;
                return false;
            }
        }

        private static bool ReadGroupVisible(object group)
        { return InspectVisibility(group) == GroupVisibility.Visible; }

        private static GroupVisibility InspectVisibility(object group)
        {
            try
            {
                if (!GameBridge.Alive(group)) return GroupVisibility.NotRequired;
                if (_groupIsVisible == null && group.GetType().GetMethod("IsVisible",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, Type.EmptyTypes, null) == null) return GroupVisibility.Missing;
                // Native fog, vehicles, enterables and virtual hideout fights may
                // intentionally have no character model available to inspect.
                if (!ReadNativeGroupVisible(group) || !UsesCharacterModels(group))
                    return GroupVisibility.NotRequired;
                if (_groupCharacters == null
                    || _characterGameObject == null || _characterView == null
                    || _viewGameObject == null) return GroupVisibility.Missing;
                object chars = _groupCharacters.GetValue(group, null);
                IEnumerable list = chars as IEnumerable;
                if (list == null) return GroupVisibility.Missing;
                bool inspected = false;
                foreach (object character in list)
                {
                    if (!GameBridge.Alive(character) || !NetVision.MemberVisible(group, character)) continue;
                    bool inside;
                    if (!TryReadInside(character, out inside)) return GroupVisibility.Missing;
                    if (inside) continue;
                    inspected = true;
                    if (!ObjectActive(_characterGameObject.GetValue(character, null))
                        || !ObjectActive(CharacterViewObject(character))) return GroupVisibility.Missing;
                }
                return inspected ? GroupVisibility.Visible : GroupVisibility.NotRequired;
            }
            catch (Exception) { return GroupVisibility.Missing; }
        }

        private static bool ReadNativeGroupVisible(object group)
        {
            if (!GameBridge.Alive(group)) return false;
            if (_groupIsVisible != null) return (bool)_groupIsVisible.GetValue(group);
            MethodInfo visible = group.GetType().GetMethod("IsVisible",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                null, Type.EmptyTypes, null);
            return visible != null && (bool)visible.Invoke(group, null);
        }

        private static bool UsesCharacterModels(object group)
        {
            object vehicle = GameBridge.Member(GameBridge.Member(group, "VehicleHandler"), "Vehicle");
            if (GameBridge.Alive(vehicle)) return false;
            object hideout = GameBridge.Member(group, "Hideout");
            if (!GameBridge.Alive(hideout)
                || !ReferenceEquals(GameBridge.Member(hideout, "MainGroup"), group)) return true;
            object virtualFight = GameBridge.Member(GameBridge.Member(hideout, "Draft"),
                "AssignMainGroupToVirtualFight");
            return !(virtualFight is bool) || !(bool)virtualFight;
        }

        private static bool TryReadInside(object character, out bool inside)
        {
            inside = false;
            if (_characterIsInsideEnterable == null) return false;
            inside = (bool)_characterIsInsideEnterable.Invoke(character, null);
            return true;
        }

        private static object CharacterViewObject(object character)
        {
            object view = _characterView == null ? null : _characterView.GetValue(character, null);
            return !GameBridge.Alive(view) || _viewGameObject == null ? null
                : _viewGameObject.GetValue(view, null);
        }

        private static bool ObjectActive(object gameObject)
        {
            if (!GameBridge.Alive(gameObject)) return false;
            if (_gameObjectActiveInHierarchy != null)
                return (bool)_gameObjectActiveInHierarchy.GetValue(gameObject, null);
            return _gameObjectActiveSelf != null
                && (bool)_gameObjectActiveSelf.GetValue(gameObject, null);
        }

        private static object CreateSwarm(string id)
        {
            try
            {
                object spawner = GameBridge.Resolve("Gameplay.Units.Spawning.SwarmSpawner");
                if (spawner != null && _spawnerCreate != null)
                    return _spawnerCreate.Invoke(spawner, new object[] { id });
                if (_swarmFactoryCreate != null && GameBridge.Alive(_factoryInstance))
                    return _swarmFactoryCreate.Invoke(_factoryInstance, new object[] { id });
            }
            catch (Exception e) { ModPackLog.Warn("wave create: " + e.Message); }
            return null;
        }

        private static object Draft(string name)
        {
            if (_groupsConfig == null)
            {
                Type config = ReflectionUtil.FindType("Gameplay.Units.Enemy.GroupsConfig");
                if (config != null) _groupsConfig = ResolveConfig(config);
            }
            return _groupsConfig == null || _getDraftByName == null || string.IsNullOrEmpty(name)
                ? null : _getDraftByName.Invoke(_groupsConfig, new object[] { name });
        }

        private static object BuildVirtual(WaveGroup g)
        {
            try
            {
                object draft = Draft(g.Draft);
                object controller = GameBridge.Resolve("Gameplay.Units.Enemy.VirtualGroupsController");
                if (draft == null || controller == null) return null;
                foreach (MethodInfo method in controller.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public))
                    if (method.Name == "Create" && method.GetParameters().Length == 2)
                        return method.Invoke(controller, new object[] { draft, g.Members });
            }
            catch (Exception e) { ModPackLog.Warn("wave virtual spawn: " + e.Message); }
            return null;
        }

        private static bool ReconcileVirtualMembers(object group, int wanted)
        {
            try
            {
                IList members = _virtualChars == null ? null : _virtualChars.GetValue(group, null) as IList;
                if (members == null) return false;
                if (members.Count < wanted)
                {
                    Type factoryType = ReflectionUtil.FindType("Gameplay.Units.Virtual.VirtualCharacter+Factory");
                    object factory = factoryType == null ? null : GameBridge.ResolveType(factoryType);
                    MethodInfo create = null;
                    if (factory != null)
                        foreach (MethodInfo method in factory.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
                        {
                            ParameterInfo[] ps = method.GetParameters();
                            if (method.Name == "Create" && ps.Length == 3 && ps[0].ParameterType.IsInstanceOfType(group))
                            { create = method; break; }
                        }
                    MethodInfo add = create == null ? null : group.GetType().GetMethod("Add",
                        BindingFlags.Public | BindingFlags.Instance, null, new[] { create.ReturnType }, null);
                    object draft = GameBridge.Member(GameBridge.Member(group, "Draft"), "CharacterDraft");
                    if (create == null || add == null || draft == null) return false;
                    while (members.Count < wanted)
                    {
                        int before = members.Count;
                        object info = Activator.CreateInstance(create.GetParameters()[1].ParameterType);
                        object member = create.Invoke(factory, new[] { group, info, draft });
                        if (member == null) return false;
                        add.Invoke(group, new[] { member });
                        if (members.Count != before + 1) return false;
                    }
                }
                while (members.Count > wanted)
                {
                    int before = members.Count;
                    object health = GameBridge.Member(members[before - 1], "Health");
                    MethodInfo kill = health == null ? null : health.GetType().GetMethod("Kill",
                        BindingFlags.Public | BindingFlags.Instance);
                    if (kill == null) return false;
                    ParameterInfo[] parameters = kill.GetParameters();
                    object[] arguments = new object[parameters.Length];
                    for (int i = 0; i < parameters.Length; i++) arguments[i] = parameters[i].DefaultValue;
                    kill.Invoke(health, arguments);
                    if (members.Count >= before) return false;
                }
                return members.Count == wanted;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("wave virtual members: " + (e.InnerException ?? e).Message);
                return false;
            }
        }

        private static void WritePosition(object target, float x, float z)
        {
            try
            {
                object transform = _groupTransform == null ? null : _groupTransform.GetValue(target, null);
                if (transform == null || _groupPosition == null) return;
                UnityEngine.Vector3 current = (UnityEngine.Vector3)_groupPosition.GetValue(transform, null);
                _groupPosition.SetValue(transform, new UnityEngine.Vector3(x, current.y, z), null);
            }
            catch (Exception) { }
        }

        private static void WriteVirtualPosition(object group, float x, float z)
        {
            object movement = GameBridge.Member(group, "Movement");
            MethodInfo teleport = movement == null ? null : movement.GetType().GetMethod("Teleport",
                BindingFlags.Public | BindingFlags.Instance, null,
                new[] { ReflectionUtil.FindType("UnityEngine.Vector3") }, null);
            if (teleport == null) WritePosition(group, x, z);
            else teleport.Invoke(movement, new[] { NewVector(x, 0f, z) });
        }

        private static void WriteSwarmPosition(object swarm, float x, float z)
        {
            try
            {
                object movement = _swarmMovement == null ? null : _swarmMovement.GetValue(swarm, null);
                if (movement != null && _swarmMovementTeleport != null)
                {
                    _swarmMovementTeleport.Invoke(movement, new[] { NewVector(x, 0f, z) });
                    return;
                }
            }
            catch (Exception) { }
            WritePosition(swarm, x, z);
        }

        private static bool RetireMissing(Dictionary<string, object> groups, HashSet<string> wanted,
                                          object swarm, PropertyInfo listProperty)
        {
            var removed = new List<string>();
            bool complete = true;
            foreach (var group in groups)
            {
                if (wanted.Contains(group.Key)) continue;
                Retire(group.Value);
                PropertyInfo characters = listProperty == _swarmVirtualGroups ? _virtualChars : _groupChars;
                if (GameBridge.Alive(group.Value) && CountMembers(group.Value, characters) > 0)
                { complete = false; continue; }
                NetGroups.Forget(group.Key, group.Value);
                // Native destruction is deferred to end of frame. Remove the retired
                // entry now so Swarm.Update cannot convert it again in that interval.
                RemoveNativeGroup(swarm, listProperty, group.Value);
                removed.Add(group.Key);
            }
            foreach (string id in removed) groups.Remove(id);
            return complete;
        }

        private static void RemoveNativeGroup(object swarm, PropertyInfo listProperty, object group)
        {
            if (swarm == null || listProperty == null || group == null) return;
            System.Collections.IList list = listProperty.GetValue(swarm, null) as System.Collections.IList;
            if (list != null && list.Contains(group)) list.Remove(group);
        }

        private static bool ContainsNativeGroup(object swarm, PropertyInfo listProperty, object group)
        {
            IEnumerable list = listProperty == null ? null : listProperty.GetValue(swarm, null) as IEnumerable;
            if (list != null)
                foreach (object member in list) if (ReferenceEquals(member, group)) return true;
            return false;
        }

        private static bool RetireKnown(MirrorWave mirror, string id)
        {
            return RetireKnown(mirror.Physical, id, mirror.Swarm, _swarmGroups, _groupChars)
                & RetireKnown(mirror.Virtuals, id, mirror.Swarm, _swarmVirtualGroups, _virtualChars);
        }

        private static bool RetireKnown(Dictionary<string, object> groups, string id, object swarm,
                                         PropertyInfo collection, PropertyInfo characters)
        {
            object group;
            if (!groups.TryGetValue(id, out group)) return true;
            Retire(group);
            if (GameBridge.Alive(group) && CountMembers(group, characters) > 0) return false;
            RemoveNativeGroup(swarm, collection, group);
            groups.Remove(id); NetGroups.Forget(id, group);
            return true;
        }

        private static void Retire(object group)
        {
            if (!GameBridge.Alive(group)) return;
            try
            {
                MethodInfo kill = group.GetType().GetMethod("KillAllCharacters", BindingFlags.Public | BindingFlags.Instance);
                if (kill == null) return;
                ParameterInfo[] ps = kill.GetParameters();
                object[] args = new object[ps.Length];
                for (int i = 0; i < ps.Length; i++) args[i] = ps[i].DefaultValue;
                kill.Invoke(group, args);
            }
            catch (Exception e) { ModPackLog.Warn("wave retire: " + e.Message); }
        }

        private static object BuildGroup(WaveGroup g)
        {
            if (_build == null || g == null || g.Members <= 0) return null;
            try
            {
                object draft = Draft(g.Draft);
                if (draft == null) return null;
                object builder = GameBridge.Resolve("Gameplay.Units.GroupBuilder");
                if (builder == null) return null;
                Type t = builder.GetType();
                Call(t, builder, "Clear");
                Call(t, builder, "SetCharactersCountToCreate", Math.Max(1, g.Members));
                Call(t, builder, "SetPosition", NewVector(g.X, 0f, g.Z));
                object group = _build.Invoke(builder, new[] { draft });
                if (group != null) Call(group.GetType(), group, "UpdateViewRange", true);
                return group;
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
                ParameterInfo[] ps = _setGroupTarget.GetParameters();
                object[] args = new object[ps.Length];
                args[0] = structure; args[1] = false;
                for (int i = 2; i < ps.Length; i++) args[i] = ps[i].DefaultValue;
                _setGroupTarget.Invoke(handler, args);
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
            if (!_preserveMirrors)
            {
                foreach (MirrorWave mirror in Mirrors.Values) RetireMirror(mirror);
                foreach (object group in LooseVirtuals.Values) Retire(group);
                foreach (var group in PhysicalMirrors)
                { Retire(group.Value); NetGroups.Forget(group.Key, group.Value); }
                Mirrors.Clear(); LooseVirtuals.Clear(); PhysicalMirrors.Clear();
                PendingWaves.Clear(); PendingPhysicalRetirements.Clear(); PendingVirtualRetirements.Clear();
                _pendingWaveCursor = _pendingPhysicalCursor = _pendingVirtualCursor = 0;
            }
            Seen.Clear();
            LastBroadcast.Clear(); BaselineWaves.Clear(); BaselinePhysical.Clear(); BaselineLooseVirtuals.Clear(); _receivingBaseline = false;
            _wavesApplied = 0;
            _groupsBuilt = 0;
            _receivedWaves = 0;
            _visibleGroups = 0;
            _invisibleGroups = 0;
            _lastDiagnosticFailure = "";
            _suppress = _preserveMirrors;
        }

        public static bool ResetRoomTransient(bool preserveWorld, bool hosting)
        {
            _receivingBaseline = false; BaselineWaves.Clear(); BaselinePhysical.Clear(); BaselineLooseVirtuals.Clear();
            if (hosting)
            {
                Mirrors.Clear(); LooseVirtuals.Clear(); PhysicalMirrors.Clear(); Seen.Clear();
                PendingWaves.Clear(); PendingPhysicalRetirements.Clear(); PendingVirtualRetirements.Clear();
                _pendingWaveCursor = _pendingPhysicalCursor = _pendingVirtualCursor = 0;
                _preserveMirrors = false;
                Uninstall();
                return true;
            }
            _preserveMirrors = preserveWorld;
            if (!preserveWorld) Reset();
            return true;
        }

        public static bool BeginBaseline()
        {
            _preserveMirrors = true; _receivingBaseline = true; BaselineWaves.Clear(); BaselinePhysical.Clear(); BaselineLooseVirtuals.Clear();
            foreach (var group in PhysicalMirrors)
                if (GameBridge.Alive(group.Value)) NetGroups.Register(group.Key, group.Value);
            foreach (MirrorWave mirror in Mirrors.Values)
                foreach (var group in mirror.Physical)
                    if (GameBridge.Alive(group.Value)) NetGroups.Register(group.Key, group.Value);
            return true;
        }

        public static bool CompleteBaseline()
        {
            if (!_receivingBaseline) return false;
            var removed = new List<string>();
            foreach (var mirror in Mirrors)
                if (!BaselineWaves.Contains(mirror.Key))
                {
                    if (RetireMirror(mirror.Value)) removed.Add(mirror.Key);
                    else PendingWaves[mirror.Key] = new WaveState { Id = mirror.Key };
                }
            foreach (string id in removed) { Mirrors.Remove(id); Seen.Remove(id); }
            removed.Clear();
            foreach (var group in PhysicalMirrors)
                if (!BaselinePhysical.Contains(group.Key))
                {
                    Retire(group.Value);
                    if (!GameBridge.Alive(group.Value) || CountMembers(group.Value, _groupChars) == 0)
                    { NetGroups.Forget(group.Key, group.Value); removed.Add(group.Key); }
                    else PendingPhysicalRetirements[group.Key] = group.Value;
                }
            foreach (string id in removed) PhysicalMirrors.Remove(id);
            removed.Clear();
            foreach (var group in LooseVirtuals)
                if (!BaselineLooseVirtuals.Contains(group.Key))
                {
                    Retire(group.Value);
                    if (!GameBridge.Alive(group.Value) || CountMembers(group.Value, _virtualChars) == 0) removed.Add(group.Key);
                    else PendingVirtualRetirements[group.Key] = group.Value;
                }
            foreach (string id in removed) LooseVirtuals.Remove(id);
            _receivingBaseline = false; BaselineWaves.Clear(); BaselinePhysical.Clear(); BaselineLooseVirtuals.Clear();
            return true;
        }

        private static bool RetireMirror(MirrorWave mirror)
        {
            bool complete = RetireMissing(mirror.Virtuals, new HashSet<string>(), mirror.Swarm, _swarmVirtualGroups)
                & RetireMissing(mirror.Physical, new HashSet<string>(), mirror.Swarm, _swarmGroups);
            if (!complete) return false;
            UnityEngine.Component swarm = mirror.Swarm as UnityEngine.Component;
            if (swarm != null) UnityEngine.Object.Destroy(swarm.gameObject);
            return true;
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
                _swarmVirtualGroups = _swarmType.GetProperty("VirtualGroups",
                    BindingFlags.Public | BindingFlags.Instance);
                _swarmId = _swarmType.GetProperty("Id", BindingFlags.Public | BindingFlags.Instance);
                _swarmMovement = _swarmType.GetProperty("Movement", BindingFlags.Public | BindingFlags.Instance);
                Type movementType = _swarmMovement == null ? null : _swarmMovement.PropertyType;
                _swarmMovementTeleport = movementType == null ? null
                    : movementType.GetMethod("Teleport", BindingFlags.Public | BindingFlags.Instance,
                        null, new[] { ReflectionUtil.FindType("UnityEngine.Vector3") }, null);
                _swarmAdd = _swarmType.GetMethod("Add", BindingFlags.Public | BindingFlags.Instance,
                    null, new[] { ReflectionUtil.FindType("Gameplay.Units.Group") }, null);
                Type virtualType = ReflectionUtil.FindType("Gameplay.Units.Virtual.VirtualGroup");
                _swarmVirtualAdd = virtualType == null ? null : _swarmType.GetMethod("Add",
                    BindingFlags.Public | BindingFlags.Instance, null, new[] { virtualType }, null);
                Type spawnerType = ReflectionUtil.FindType("Gameplay.Units.Spawning.SwarmSpawner");
                _spawnerCreate = spawnerType == null ? null : spawnerType.GetMethod("CreateSwarm",
                    BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(string) }, null);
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
                    _groupCharacters = _groupChars;
                    _groupIsVisible = _groupType.GetField("_isVisible",
                        BindingFlags.NonPublic | BindingFlags.Instance);
                    _groupShow = _groupType.GetMethod("Show",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                        null, Type.EmptyTypes, null);
                    Component();
                }

                _virtualGroupType = ReflectionUtil.FindType("Gameplay.Units.Virtual.VirtualGroup");
                if (_virtualGroupType != null)
                {
                    _virtualId = _virtualGroupType.GetProperty("ID",
                        BindingFlags.Public | BindingFlags.Instance);
                    _virtualTypeProp = _virtualGroupType.GetProperty("Type",
                        BindingFlags.Public | BindingFlags.Instance);
                    _virtualChars = _virtualGroupType.GetProperty("ICharacters",
                        BindingFlags.Public | BindingFlags.Instance)
                        ?? _virtualGroupType.GetProperty("Characters",
                            BindingFlags.Public | BindingFlags.Instance);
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
                Type character = ReflectionUtil.FindType("Gameplay.Units.Characters.Character");
                if (character != null)
                {
                    _characterGameObject = character.GetProperty("gameObject",
                        BindingFlags.Public | BindingFlags.Instance);
                    _characterView = character.GetProperty("View",
                        BindingFlags.Public | BindingFlags.Instance);
                    _viewGameObject = _characterView == null ? null
                        : _characterView.PropertyType.GetProperty("gameObject",
                            BindingFlags.Public | BindingFlags.Instance);
                    _characterIsInsideEnterable = character.GetMethod("IsInsideEnterable",
                        BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
                    Type gameObject = ReflectionUtil.FindType("UnityEngine.GameObject");
                    if (gameObject != null)
                    {
                        _gameObjectActiveSelf = gameObject.GetProperty("activeSelf",
                            BindingFlags.Public | BindingFlags.Instance);
                        _gameObjectActiveInHierarchy = gameObject.GetProperty("activeInHierarchy",
                            BindingFlags.Public | BindingFlags.Instance);
                    }
                    _characterEnableObjectAndRenderer = character.GetMethod("EnableObjectAndRenderer",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                        null, Type.EmptyTypes, null);
                    _characterEnableObject = character.GetMethod("EnableObject",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                        null, Type.EmptyTypes, null);
                }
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
