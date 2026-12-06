using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;

internal static class FullAuditCombatDeathDeliveryRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Static;
    public sealed class Residents
    {
        public List<Person> Citizens { get; } = new List<Person>();
        public List<Person> Workers { get; } = new List<Person>();
        public void RemoveCitizen(Person person) { Citizens.Remove(person); Workers.Remove(person); }
    }
    public sealed class ResidentsWithoutRemoval { }
    public sealed class Person : Gameplay.Units.Characters.Character
    {
        public UnityEngine.Vector3 Position { get; set; }
        internal Residents Home;
        internal void Die()
        {
            Health.SetHp(0f);
            // The offline Harmony stub records registration; invoke its prefix explicitly.
            MethodInfo prefix = typeof(NetCombat).GetMethod("ResidentRemovalPrefix", Hidden);
            if (prefix != null) prefix.Invoke(null, new object[] { this });
            Home.RemoveCitizen(this);
            UnityEngine.Object.Destroy(this);
        }
    }
    private sealed class Fixture : IDisposable
    {
        internal readonly Residents Home = new Residents();
        private readonly Dictionary<FieldInfo, object> _fields = new Dictionary<FieldInfo, object>();
        private readonly Dictionary<string, Type> _types;
        private readonly Dictionary<string, Type> _oldTypes;
        private readonly Dictionary<Type, object> _resolved;
        private readonly Dictionary<Type, object> _oldResolved;
        private readonly Dictionary<Type, float> _at;
        private readonly Dictionary<Type, float> _oldAt;
        private readonly HashSet<string> _patches = new HashSet<string>(HarmonyLib.Harmony.Active);
        private readonly float _time = UnityEngine.Time.unscaledTime;
        private readonly object _assemblyCount;
        internal Fixture()
        {
            Save(typeof(NetUnits)); Save(typeof(NetCombat)); Save(typeof(NetPatches));
            _types = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", Hidden).GetValue(null);
            _oldTypes = new Dictionary<string, Type>(_types);
            _resolved = (Dictionary<Type, object>)typeof(GameBridge).GetField("Resolved", Hidden).GetValue(null);
            _oldResolved = new Dictionary<Type, object>(_resolved);
            _at = (Dictionary<Type, float>)typeof(GameBridge).GetField("ResolvedAt", Hidden).GetValue(null);
            _oldAt = new Dictionary<Type, float>(_at);
            _assemblyCount = typeof(ReflectionUtil).GetField("_assemblyCount", Hidden).GetValue(null);
            NetCombat.Unbind(); NetUnits.Unbind();
            Set(typeof(NetPatches), "_hosting", true);
            Set(typeof(NetUnits), "_bound", true); Set(typeof(NetUnits), "_characterType", typeof(Person));
            Set(typeof(NetUnits), "_id", typeof(Person).GetProperty("Id"));
            Set(typeof(NetUnits), "_position", typeof(Person).GetProperty("Position"));
            Set(typeof(NetUnits), "_transform", null);
            Set(typeof(NetUnits), "_citizens", typeof(Residents).GetProperty("Citizens"));
            Set(typeof(NetUnits), "_workers", typeof(Residents).GetProperty("Workers"));
            Set(typeof(NetCombat), "_deathControllerType", typeof(Residents));
            _types["Controllers.CharacterLogic.CitizensController"] = typeof(Residents);
            _types["Gameplay.Units.Player.Workers.WorkersController"] = typeof(Residents);
            typeof(ReflectionUtil).GetField("_assemblyCount", Hidden).SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
            Advance(100f); NetCombat.Bind();
        }
        private void Save(Type type)
        {
            foreach (FieldInfo field in type.GetFields(Hidden | BindingFlags.Public))
                if (!field.IsLiteral && !field.IsInitOnly) _fields[field] = field.GetValue(null);
        }
        internal Person Add(string id)
        { var person = new Person { Id = id, Home = Home }; Home.Citizens.Add(person); Home.Workers.Add(person); return person; }
        internal void Advance(float time)
        {
            UnityEngine.Time.unscaledTime = time;
            _resolved[typeof(Residents)] = Home; _at[typeof(Residents)] = time;
        }
        internal void RemoveDeathBoundary()
        {
            _types["Controllers.CharacterLogic.CitizensController"] = typeof(ResidentsWithoutRemoval);
            typeof(ReflectionUtil).GetField("_assemblyCount", Hidden).SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
        }
        public void Dispose()
        {
            NetCombat.Unbind(); NetUnits.Unbind();
            foreach (var entry in _fields) entry.Key.SetValue(null, entry.Value);
            _types.Clear(); foreach (var pair in _oldTypes) _types[pair.Key] = pair.Value;
            _resolved.Clear(); foreach (var pair in _oldResolved) _resolved[pair.Key] = pair.Value;
            _at.Clear(); foreach (var pair in _oldAt) _at[pair.Key] = pair.Value;
            typeof(ReflectionUtil).GetField("_assemblyCount", Hidden).SetValue(null, _assemblyCount);
            HarmonyLib.Harmony.Active.Clear(); foreach (string patch in _patches) HarmonyLib.Harmony.Active.Add(patch);
            UnityEngine.Time.unscaledTime = _time;
        }
    }
    private sealed class BackpressuredLink : INetLink, INetBackpressureLink
    {
        internal bool Accept;
        internal readonly List<NetMessage> Sent = new List<NetMessage>();
        public bool TrySend(NetMessage message) { if (!Accept) return false; Sent.Add(message); return true; }
        public void Send(NetMessage message) { Sent.Add(message); }
        public bool TryReceive(out NetMessage message) { message = null; return false; }
        public bool HasPendingMessages { get { return false; } }
        public void Tick(float dt) { }
        public void OnPong(ushort id) { }
        public float RttMs { get { return 0f; } }
        public bool Connected { get { return true; } }
        public event Action<string> OnDropped { add { } remove { } }
        public void Dispose() { }
    }
    private static void Set(Type type, string name, object value)
    { type.GetField(name, Hidden).SetValue(null, value); }
    private static List<CombatState> Wire(List<CombatState> states)
    { return NetCmd.DecCombat(NetCmd.EncCombat(states).Payload); }

    internal static void Run(Action<string, bool, string> check)
    {
        Newtonsoft.Json.JsonConvert.SerializeObject(new { Warmup = true });
        RemovalBeforePoll(check); DeathBeforeFirstPoll(check); BoundedBatches(check);
        RemovalIsNotDeath(check); DeferredDelivery(check); RoomLifecycle(check);
        DeathBeforePendingCreation(check); RejectedMappingCanRecover(check); MissingDeathBoundary(check); SaturatedAdmission(check);
    }
    private static void RemovalBeforePoll(Action<string, bool, string> check)
    {
        using (var world = new Fixture())
        {
            Person host = world.Add("death-native-removal");
            var guest = new Person { Id = host.Id };
            int before = NetCombat.Collect().Count;
            host.Die(); world.Advance(100.6f);
            List<CombatState> deaths = Wire(NetCombat.Collect());
            int touched = NetCombat.ApplyTo(deaths, id => id == guest.Id ? guest : null);
            NetCombat.ApplyTo(deaths, id => guest);
            check("Combat death: native removal and destruction before poll still kill the guest through wire",
                before == 1 && deaths.Count == 1 && deaths[0].Dead && deaths[0].Hp01 == 0f
                    && touched == 1 && guest.Health.Hp == 0f && guest.Health.DeathCallbacks == 1,
                "before=" + before + " deaths=" + deaths.Count + " guestHp=" + guest.Health.Hp + " callbacks=" + guest.Health.DeathCallbacks);
            check("Combat death: native death boundary hook is installed once across rebind",
                NetCombat.Bind() && HarmonyLib.Harmony.CountFor("ifz.modpack.net.combat") == 1,
                "hooks=" + HarmonyLib.Harmony.CountFor("ifz.modpack.net.combat"));
        }
    }
    private static void DeathBeforeFirstPoll(Action<string, bool, string> check)
    {
        using (var world = new Fixture())
        {
            Person host = world.Add("death-before-any-sample"); host.Die(); world.Advance(101f);
            int baselineDeaths = 0;
            foreach (NetMessage message in NetCombat.BaselineStream())
                if (message != null) foreach (CombatState state in NetCmd.DecCombat(message.Payload)) if (state.Dead) baselineDeaths++;
            int fullDeaths = NetCombat.CollectFull().FindAll(state => state.Dead).Count;
            List<CombatState> after = Wire(NetCombat.Collect());
            check("Combat death: unsampled death survives private newcomer reads until room collection",
                baselineDeaths == 1 && fullDeaths == 1 && after.Count == 1 && after[0].Dead,
                "baseline=" + baselineDeaths + " full=" + fullDeaths + " broadcast=" + after.Count);
        }
    }
    private static void BoundedBatches(Action<string, bool, string> check)
    {
        using (var world = new Fixture())
        {
            NetCombat.MaxPerTick = 7;
            for (int i = 0; i < 23; i++) world.Add("death-batch-" + i).Die();
            world.Advance(101f); var seen = new HashSet<string>(); int max = 0;
            for (int tick = 0; tick < 6; tick++)
            {
                List<CombatState> states = Wire(NetCombat.Collect()); max = Math.Max(max, states.Count);
                foreach (CombatState state in states) if (state.Dead) seen.Add(state.Id);
            }
            check("Combat death: empty native roster drains every terminal state in bounded batches",
                max == 7 && seen.Count == 23 && NetCombat.Collect().Count == 0, "maxBatch=" + max + " uniqueDeaths=" + seen.Count);
        }
    }
    private static void RemovalIsNotDeath(Action<string, bool, string> check)
    {
        using (var world = new Fixture())
        {
            Person leave = world.Add("alive-retired"), recycled = world.Add("alive-destroyed-wrapper"), worker = world.Add("alive-new-role");
            NetCombat.Collect(); world.Home.Citizens.Remove(leave); world.Home.Workers.Remove(leave);
            world.Home.Citizens.Remove(recycled); world.Home.Workers.Remove(recycled); UnityEngine.Object.Destroy(recycled);
            world.Home.Workers.Remove(worker); world.Advance(101f);
            List<CombatState> states = Wire(NetCombat.Collect()); NetCombat.ApplyTo(states, id => leave);
            check("Combat death: removal, worker role changes and wrapper cleanup do not infer death",
                states.FindAll(state => state.Dead).Count == 0 && leave.Health.Hp == 100f && worker.Health.Hp == 100f,
                "deathStates=" + states.FindAll(state => state.Dead).Count + " liveHp=" + leave.Health.Hp);
            Person host = world.Add("retired-alias"); host.Die(); world.Advance(102f);
            List<CombatState> deaths = Wire(NetCombat.Collect());
            Person remapped = new Person { Id = "recycled-live-person" };
            int applied = NetCombat.ApplyTo(deaths, id => remapped);
            check("Combat death: a retired guest mapping cannot redirect terminal state to a different live body",
                deaths.Count == 1 && applied == 0 && remapped.Health.Hp == 100f, "deaths=" + deaths.Count + " applied=" + applied + " remappedHp=" + remapped.Health.Hp);
            Set(typeof(NetPatches), "_hosting", false); world.Add("guest-local-death").Die(); world.Advance(103f);
            check("Combat death: local guest simulation cannot author terminal broadcasts",
                NetCombat.Collect().FindAll(state => state.Dead).Count == 0, "guest death is ignored by host capture");
        }
    }
    private static void DeferredDelivery(Action<string, bool, string> check)
    {
        using (var world = new Fixture())
        using (var session = new NetSession(NetRole.Host, "death-delivery") { Diagnostic = true })
        {
            var guest = new Person { Id = "backpressure-death" }; world.Add(guest.Id).Die(); world.Advance(101f);
            var link = new BackpressuredLink();
            typeof(NetSession).GetField("_link", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(session, link);
            typeof(NetSession).GetField("_phase", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(session, NetPhase.Active);
            session.SendTo(NetCmd.EncCombat(NetCombat.Collect()));
            session.Tick(0.01f); int blocked = link.Sent.Count;
            link.Accept = true; session.Tick(0.01f); int delivered = 0;
            foreach (NetMessage message in link.Sent) if (message.Type == NetMsg.Combat)
            { delivered++; NetCombat.ApplyTo(NetCmd.DecCombat(message.Payload), id => guest); }
            check("Combat death: production session retries terminal wire after send backpressure",
                blocked == 0 && delivered == 1 && guest.Health.Hp == 0f,
                "blockedSends=" + blocked + " combatFrames=" + delivered + " guestHp=" + guest.Health.Hp);
        }
    }
    private static void RoomLifecycle(Action<string, bool, string> check)
    {
        using (var world = new Fixture())
        {
            world.Add("death-old-world").Die();
            typeof(NetPatches).GetMethod("ResetRoomTransient", Hidden).Invoke(null, new object[] { false });
            world.Advance(101f);
            check("Combat death: room and world reset discard unsent identities before the next world",
                NetCombat.Collect().Count == 0 && NetCombat.CollectFull().Count == 0, "old-world deaths are absent");
            world.Add("death-unbind").Die(); NetCombat.Unbind(); NetCombat.Bind(); world.Advance(102f);
            check("Combat death: unbind removes the native hook and its pending terminal states",
                NetCombat.Collect().Count == 0 && HarmonyLib.Harmony.CountFor("ifz.modpack.net.combat") == 1,
                "reboundHooks=" + HarmonyLib.Harmony.CountFor("ifz.modpack.net.combat"));
        }
    }
    private static void DeathBeforePendingCreation(Action<string, bool, string> check)
    {
        using (var world = new Fixture())
        using (var session = new NetSession(NetRole.Client, "delayed-resident") { Diagnostic = true })
        {
            Set(typeof(NetPatches), "_hosting", false);
            typeof(NetPatches).GetMethod("Wire", Hidden).Invoke(null, new object[] { session });
            bool ready = false; int created = 0; Person spawned = null;
            NetUnits.Spawn = state => { if (!ready) return null; created++; spawned = world.Add(state.Id); return spawned; };
            var definition = new UnitState { Id = "dies-before-home-ready", Info = "{\"CharacterId\":\"dies-before-home-ready\"}", X = 8f, Z = 12f };
            session.OnUnits(NetCmd.EncUnits(new List<UnitState> { definition }));
            session.OnCombat(NetCmd.EncCombat(new List<CombatState> { new CombatState { Id = definition.Id, Dead = true, NativeDeath = true } }));
            ready = true; NetUnits.ApplyPending();
            object found = NetUnits.Find(definition.Id);
            check("Combat delayed resident: Units then terminal wire cannot create a live body when ApplyPending later succeeds",
                found == null || ((Person)found).Health.Hp == 0f,
                "created=" + created + " hp=" + (found == null ? -1f : ((Person)found).Health.Hp));
            NetUnits.Apply(NetCmd.DecUnits(NetCmd.EncUnits(new List<UnitState> { definition }).Payload));
            NetUnits.ApplyPending();
            found = NetUnits.Find(definition.Id);
            int pending = ((IDictionary)typeof(NetUnits).GetField("Pending", Hidden).GetValue(null)).Count;
            check("Combat delayed resident: stale definitions cannot resurrect or perpetually retry a dead identity",
                (found == null || ((Person)found).Health.Hp == 0f) && pending == 0 && created <= 1,
                "created=" + created + " pending=" + pending + " hp=" + (found == null ? -1f : ((Person)found).Health.Hp));
            NetCombat.Reset();
            NetUnits.Apply(new List<UnitState> { definition });
            check("Combat delayed resident: a new room can create a reused native identity after terminal reset",
                spawned != null && spawned.Health.Hp == 100f, "spawnedHp=" + (spawned == null ? -1f : spawned.Health.Hp));
        }
    }
    private static void RejectedMappingCanRecover(Action<string, bool, string> check)
    {
        using (var world = new Fixture())
        {
            Set(typeof(NetPatches), "_hosting", false);
            var wrong = new Person { Id = "live-recycled-target" };
            var death = Wire(new List<CombatState> { new CombatState { Id = "waiting-for-real-identity", Dead = true, NativeDeath = true } });
            int rejected = NetCombat.ApplyTo(death, id => wrong);
            Person correct = null; NetUnits.Spawn = state => correct = world.Add(state.Id);
            NetUnits.Apply(new List<UnitState> { new UnitState { Id = death[0].Id, Info = "{\"CharacterId\":\"waiting-for-real-identity\"}" } });
            check("Combat delayed resident: rejecting a recycled alias preserves terminal state for the later matching identity",
                rejected == 0 && wrong.Health.Hp == 100f && (correct == null || correct.Health.Hp == 0f),
                "wrongHp=" + wrong.Health.Hp + " laterHp=" + (correct == null ? -1f : correct.Health.Hp));
            Person existing = world.Add(death[0].Id); NetUnits.RebuildIndex();
            NetUnits.Apply(new List<UnitState> { new UnitState { Id = existing.Id, Info = "{}" } });
            check("Combat delayed resident: a later matching native body replays the cached terminal state at identity application",
                existing.Health.Hp == 0f && existing.Health.DeathCallbacks == 1 && wrong.Health.Hp == 100f,
                "matchingHp=" + existing.Health.Hp + " callbacks=" + existing.Health.DeathCallbacks + " wrongHp=" + wrong.Health.Hp);
        }
    }
    private static void MissingDeathBoundary(Action<string, bool, string> check)
    {
        using (var world = new Fixture())
        {
            world.RemoveDeathBoundary(); bool health = NetCombat.Bind();
            PropertyInfo capture = typeof(NetCombat).GetProperty("DeathCaptureReady");
            bool captureReady = capture != null && (bool)capture.GetValue(null);
            var link = new ConnectionJourneyRegressionTests.Link();
            using (var session = new NetSession(NetRole.Host, "death-boundary") { Diagnostic = true })
            {
                typeof(NetPatches).GetMethod("Wire", Hidden).Invoke(null, new object[] { session });
                session.OnActivated = null; session.SeatFor = delegate { return "p1"; }; session.AuthenticatedSeatFor = null;
                SignedHandshake.AutoHostOn(session, link, 42);
                link.Incoming.Enqueue(new NetMessage(NetMsg.Hello, new NetWriter().I32(NetSession.ProtoVersion).Text("death-boundary")
                    .Text("guest").Text("").Text("").Text("missing-death-hook").Build()));
                session.Tick(.01f);
                check("Combat admission: health-only binding explicitly reports missing death capture and rejects a proved guest",
                    health && !captureReady && capture != null && session.Phase == NetPhase.Dropped
                        && !link.Sent.Exists(message => message.Type == NetMsg.Welcome),
                    "healthBound=" + health + " captureReady=" + captureReady + " phase=" + session.Phase + " why=" + NetCombat.Unavailable);
                string words = (string)typeof(NetPatches).GetMethod("PlainReason", Hidden).Invoke(null, new object[] { session.Reason });
                check("Combat admission: missing capture gives the guest an actionable native-sync message",
                    words.Contains("房主") && words.Contains("死亡") && words.Contains("日志")
                        && !words.Contains("native resident"), words);
            }
        }
    }
    private static void SaturatedAdmission(Action<string, bool, string> check)
    {
        using (var world = new Fixture())
        {
            var tombstones = (List<string>)typeof(NetCombat).GetField("DeathTombstones", Hidden).GetValue(null);
            for (int i = 0; i < 32767; i++) tombstones.Add("saturation-" + i);
            world.Add("saturation-last-accepted").Die();
            var admission = typeof(NetCombat).GetProperty("HostAdmissionRefusal");
            check("Combat admission: the 32768th terminal identity is retained before the overflow boundary",
                tombstones.Count == 32768 && tombstones[32767] == "saturation-last-accepted"
                    && admission != null && admission.GetValue(null) == null, "retained=" + tombstones.Count);
            world.Add("saturation-overflow").Die();
            check("Combat admission: the 32769th identity marks failure without growing or evicting terminal history",
                tombstones.Count == 32768 && tombstones[0] == "saturation-0" && admission != null
                    && admission.GetValue(null) != null, "retained=" + tombstones.Count);
            var link = new ConnectionJourneyRegressionTests.Link();
            using (var session = new NetSession(NetRole.Host, "death-overflow") { Diagnostic = true })
            {
                typeof(NetPatches).GetMethod("Wire", Hidden).Invoke(null, new object[] { session });
                session.OnActivated = null; session.SeatFor = delegate { return "p1"; }; session.AuthenticatedSeatFor = null;
                SignedHandshake.AutoHostOn(session, link, 42);
                link.Incoming.Enqueue(new NetMessage(NetMsg.Hello, new NetWriter().I32(NetSession.ProtoVersion).Text("death-overflow")
                    .Text("guest").Text("").Text("").Text("overflow-death-history").Build()));
                session.Tick(.01f);
                check("Combat admission: terminal-history overflow rejects later signed handshakes before Welcome",
                    session.Phase == NetPhase.Dropped && !link.Sent.Exists(message => message.Type == NetMsg.Welcome),
                    "phase=" + session.Phase + " welcome=" + link.Sent.Exists(message => message.Type == NetMsg.Welcome));
                string words = (string)typeof(NetPatches).GetMethod("PlainReason", Hidden).Invoke(null, new object[] { session.Reason });
                check("Combat admission: full terminal history tells players to reopen the room",
                    words.Contains("房主") && words.Contains("重新开房") && !words.Contains("exceeded"), words);
            }
            var baselineLink = new BackpressuredLink { Accept = true };
            using (var session = new NetSession(NetRole.Host, "death-overflow") { Diagnostic = true })
            {
                typeof(NetPatches).GetMethod("Wire", Hidden).Invoke(null, new object[] { session });
                typeof(NetSession).GetField("_link", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(session, baselineLink);
                typeof(NetSession).GetField("_phase", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(session, NetPhase.Active);
                session.OnWorldReady();
                check("Combat admission: overflow between handshake and WorldReady cannot start an incomplete baseline",
                    !session.Active && !session.SendingBaseline && !baselineLink.Sent.Exists(message => message.Type == NetMsg.BaselineReady),
                    "phase=" + session.Phase + " baseline=" + session.SendingBaseline);
            }
        }
    }
}
