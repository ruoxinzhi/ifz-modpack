using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using IFZ.ModPack;
using Newtonsoft.Json;

internal static class FullAuditGameplayBridgeRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Static;
    private static Type Bridge { get { return typeof(NetPatches).Assembly.GetType("IFZ.ModPack.NetGameplay"); } }
    private static object Call(string name, params object[] args)
    {
        MethodInfo method = Bridge == null ? null : Bridge.GetMethod(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        return method == null ? null : method.Invoke(null, args);
    }
    private static bool Apply(NetMessage packet)
    {
        if (packet == null) return false;
        try { return Equals(Call("Apply", packet.Payload), true); }
        catch (TargetInvocationException) { return false; }
    }
    private static void SetGuest(bool guest)
    {
        typeof(NetPatches).GetField("_hosting", Hidden).SetValue(null, !guest);
        typeof(NetPatches).GetField("_mySeat", Hidden).SetValue(null, guest ? "p1" : "p0");
        typeof(NetPatches).GetField("_guestReadySent", Hidden).SetValue(null, guest);
    }

    public static void Run(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        foreach (string name in new[] { "_hosting", "_mySeat", "_guestReadySent" })
        { FieldInfo field = typeof(NetPatches).GetField(name, Hidden); saved[field] = field.GetValue(null); }
        int day = Controllers.Time.TimeController.Day;
        object oldSubmit = Bridge == null ? null : Bridge.GetField("SubmitFaction").GetValue(null);
        var cfg = new ModPackConfig { Faction = new FactionSection { RecoveryPerDay = 0f } };
        try
        {
            SetGuest(false); Controllers.Time.TimeController.Day = 1;
            FactionPatches.RemoveAll(); FactionPatches.Apply(cfg); DecisionPanel.Reset();
            FactionControl.OnDayFor("p0", 1, cfg.Faction); FactionControl.OnDayFor("p1", 1, cfg.Faction);
            FactionControl.ResolveRefuse(Faction.Workers, cfg.Faction);
            Controllers.Time.TimeController.Day = 9;
            FactionControl.OnDayFor("p0", 9, cfg.Faction); FactionControl.OnDayFor("p1", 9, cfg.Faction);
            NetMessage own = Call("Encode", "p1") as NetMessage;
            NetMessage foreign = Call("Encode", "p0") as NetMessage;
            DecisionPanel.Reset(); SetGuest(true);
            int submitted = 0; byte faction = 0, choice = 255; int issued = 0;
            if (Bridge != null) Bridge.GetField("SubmitFaction").SetValue(null,
                new Func<byte, int, byte, bool>((f, d, c) => { submitted++; faction = f; issued = d; choice = c; return true; }));
            bool applied = Apply(own); DecisionPanel.Tick();
            check("Gameplay bridge: a guest sees its own faction demand through the native decision queue",
                applied && DecisionPanel.Current != null && DecisionPanel.Current.Options.Count == 3,
                "the host must not display or answer this guest's independent colony demand");
            bool selected = DecisionPanel.Choose(0);
            check("Gameplay bridge: choosing concession submits authority intent without changing local loyalty",
                selected && submitted == 1 && faction == (byte)Faction.Workers && issued == 9 && choice == 0
                    && Math.Abs(FactionControl.Loyalty(Faction.Workers) - 0.6f) < 0.001f,
                "the native choice forwards faction + original demand day + answer to the host");
            bool duplicate = Apply(own); DecisionPanel.Tick();
            check("Gameplay bridge: periodic copies of an answered pending demand do not create duplicate prompts",
                duplicate && DecisionPanel.Pending == 0 && submitted == 1, "state may arrive again before the command result");
            bool rejected = !Apply(foreign);
            check("Gameplay bridge: another colony's state cannot replace the local guest's politics",
                rejected && Math.Abs(FactionControl.Loyalty(Faction.Workers) - 0.6f) < 0.001f && DecisionPanel.Pending == 0,
                "recipient ownership is checked before any state or decision mutation");
            Call("Disconnect"); Apply(own); DecisionPanel.Tick();
            int pending = DecisionPanel.Pending;
            byte[] truncated = own == null || own.Payload.Length == 0 ? new byte[0] : new byte[own.Payload.Length - 1];
            if (own != null && truncated.Length > 0) Array.Copy(own.Payload, truncated, truncated.Length);
            bool malformed = !Apply(new NetMessage(28, truncated));
            check("Gameplay bridge: a truncated state is rejected before disturbing a valid visible demand",
                pending == 1 && malformed && DecisionPanel.Pending == 1, "decode and validate the entire packet before applying it");
            Call("Disconnect");
            check("Gameplay bridge: disconnect retires native guest decisions from the previous link",
                pending == 1 && DecisionPanel.Pending == 0, "a stale native button must not submit into the next room");
            Controllers.Time.TimeController.Day = 13;
            bool expired = Apply(own); DecisionPanel.Tick();
            check("Gameplay bridge: delayed authoritative state cannot reopen a demand after its deadline",
                expired && DecisionPanel.Pending == 0, "only the host settles expiry; an old guest card must remain closed");
            Controllers.Time.TimeController.Day = 9; Call("Disconnect");
            SessionDispatch(check, own);
            SetGuest(false); Persistence(check, cfg);
        }
        finally
        {
            Call("Disconnect"); FactionPatches.RemoveAll(); DecisionPanel.Reset();
            if (Bridge != null) Bridge.GetField("SubmitFaction").SetValue(null, oldSubmit);
            foreach (var entry in saved) entry.Key.SetValue(null, entry.Value);
            Controllers.Time.TimeController.Day = day;
        }
    }

    private static void SessionDispatch(Action<string, bool, string> check, NetMessage state)
    {
        FieldInfo sessionField = typeof(NetPatches).GetField("_session", Hidden);
        object oldSession = sessionField.GetValue(null);
        var link = new ConnectionJourneyRegressionTests.Link();
        try
        {
            using (var guest = new NetSession(NetRole.Client, "gameplay-bridge")
                { ClientKey = "gameplay-bridge", Diagnostic = true })
            {
                typeof(NetPatches).GetMethod("Wire", Hidden).Invoke(null, new object[] { guest });
                guest.OnActivated = null; sessionField.SetValue(null, guest); SetGuest(true);
                guest.JoinOn(link, 42); guest.Tick(0.01f);
                SignedHandshake.Welcome(guest, link.Incoming, new NetMessage(NetMsg.Welcome,
                    new NetWriter().I32(42).Text("host").I32(0).I32(0).I32(0).Text("p1").Build()));
                guest.Tick(0.01f);
                Call("Disconnect");
                link.Incoming.Enqueue(state); guest.Tick(0.01f); DecisionPanel.Tick();
                check("Gameplay bridge transport: authenticated guest dispatch reaches its native decision",
                    guest.Active && DecisionPanel.Pending == 1 && DecisionPanel.Current != null,
                    "the production NetSession dispatcher and NetPatches wire must both carry GameplayState");
                Call("Disconnect");
            }
            var hostLink = new ConnectionJourneyRegressionTests.Link();
            using (var host = new NetSession(NetRole.Host, "gameplay-bridge") { Diagnostic = true })
            {
                int injected = 0; host.OnGameplayState = delegate { injected++; };
                host.SeatFor = delegate { return "p1"; };
                SignedHandshake.AutoHostOn(host, hostLink, 42);
                hostLink.Incoming.Enqueue(new NetMessage(NetMsg.Hello, new NetWriter().I32(NetSession.ProtoVersion)
                    .Text("gameplay-bridge").Text("guest").Text("").Text("").Text("gameplay-bridge-attack").Build()));
                host.Tick(0.01f); hostLink.Incoming.Enqueue(state); host.Tick(0.01f);
                check("Gameplay bridge transport: a guest state packet cannot overwrite host authority",
                    host.Active && injected == 0, "only client intent crosses into the host simulation");
            }
        }
        finally { sessionField.SetValue(null, oldSession); }
    }

    private static void Persistence(Action<string, bool, string> check, ModPackConfig cfg)
    {
        string directory = Path.Combine(Path.GetTempPath(), "ifz-owner-politics-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(directory);
            var saved = new GameplayProgress { Infection = new InfectionProgress(), Veterancy = new VeteranProgress(),
                Specialization = new SpecializationProgress(), Faction = FactionControl.CaptureFor("p0"),
                FactionColonies = FactionControl.CaptureAll() };
            File.WriteAllText(Path.Combine(directory, "gameplay.json"), JsonConvert.SerializeObject(saved));
            FactionControl.ResolveFor("p1", Faction.Workers, 9, 1, cfg.Faction);
            bool loaded = GameplayPersistence.Load(directory, new object[0], 100f, 9, cfg);
            FactionProgress host = FactionControl.CaptureFor("p0"), guest = FactionControl.CaptureFor("p1");
            check("Owner politics persistence: every colony restores its own loyalty and pending demand",
                loaded && Math.Abs(host.Factions[0].Loyalty - 0.48f) < 0.001f
                    && Math.Abs(guest.Factions[0].Loyalty - 0.6f) < 0.001f
                    && guest.DemandFaction == (int)Faction.Workers && guest.LastDemandDay == 9,
                "capturing a save freezes per-owner ledgers rather than one global faction dictionary");
            saved.FactionColonies = null;
            File.WriteAllText(Path.Combine(directory, "gameplay.json"), JsonConvert.SerializeObject(saved));
            loaded = GameplayPersistence.Load(directory, new object[0], 100f, 9, cfg);
            guest = FactionControl.CaptureFor("p1");
            check("Owner politics persistence: an older single-ledger save restores only the host",
                loaded && Math.Abs(FactionControl.Loyalty(Faction.Workers) - 0.48f) < 0.001f
                    && guest.Factions.Count == 0 && guest.DemandFaction == 0,
                "legacy host politics must not be cloned into every retained colony");
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }
}
