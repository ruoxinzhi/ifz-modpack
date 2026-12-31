using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Gameplay.GameResources;
using IFZ.ModPack;

internal static class FunctionalInfectionReportRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;
    private const BindingFlags AnyStatic = Hidden | BindingFlags.Public;
    private enum FailReason { Hunger }
    private sealed class NativeEnding { public bool IsGameOver { get; set; } }
    private sealed class Patient
    {
        public string Id;
        public object IGroup;
        public Gameplay.Units.Health Health = new Gameplay.Units.Health();
    }

    public static void Run(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        foreach (Type type in new[] { typeof(NetPatches), typeof(InfectionPatches), typeof(NetTreasury), typeof(GameBridge) })
            foreach (FieldInfo field in type.GetFields(AnyStatic))
                if (!field.IsLiteral && !field.IsInitOnly) saved[field] = field.GetValue(null);
        string owner = NetCoop.CurrentOwner;
        float time = Controllers.Time.TimeController.GameplayTime;
        int hourLength = Controllers.Time.TimeController.HourLengthInGts;
        try
        {
            BiteOutcome(check);
            TreatmentOwner(check);
            Report(check);
            ProtocolRefusal(check);
        }
        finally
        {
            InfectionControl.Reset(); NetCoop.ResetSaveState(); NetRoom.Reset();
            foreach (var field in saved) field.Key.SetValue(null, field.Value);
            NetCoop.Enter(owner);
            Controllers.Time.TimeController.GameplayTime = time;
            Controllers.Time.TimeController.HourLengthInGts = hourLength;
        }
    }

    private static void BiteOutcome(Action<string, bool, string> check)
    {
        float roll = UnityEngine.Random.Value;
        var tracked = (List<object>)typeof(GameBridge).GetField("Seen", Hidden).GetValue(null);
        object[] previous = tracked.ToArray();
        var guestReady = typeof(NetPatches).GetField("_guestReadySent", Hidden);
        object wasReady = guestReady.GetValue(null);
        try
        {
            Set(typeof(NetPatches), "_hosting", true);
            UnityEngine.Random.Value = 0f;
            var settings = new InfectionSection { BiteChancePerHit = 1f, SeverityPerBite = .25f };
            InfectionPatches.Apply(new ModPackConfig { Enabled = true, Infection = settings });
            check("Bite: both HP samples are registered on the actual victim's damage callback",
                HarmonyLib.Harmony.Active.Contains("ifz.modpack.infection|Gameplay.Units.Characters.Character.ReceiveDamage|True|True"), "");
            var source = new { Character = new { Type = "Infected" } };
            var weapon = new Gameplay.Units.Equipment.Weapon { IsMelee = true };
            var player = new Gameplay.Units.Characters.Character("Player");
            var protector = new Gameplay.Units.Characters.Character("Player");
            var npc = new Gameplay.Units.Characters.Character("Bandits");
            void Hit(Gameplay.Units.Characters.Character target, bool accepted, float loss, object applier)
            {
                InfectionPatches.ReceiveDamagePrefix(target, weapon, applier, out float before);
                target.Health.SetHp(target.Health.Hp - loss);
                InfectionPatches.ReceiveDamagePostfix(target, accepted, before);
            }
            Hit(player, false, 0f, source);
            check("Bite: group immunity and armor rejection cannot infect an unhurt colonist", InfectionControl.Count == 0, "cases=" + InfectionControl.Count);
            InfectionPatches.ReceiveDamagePrefix(player, weapon, source, out float original);
            Hit(protector, true, 10f, source);
            InfectionPatches.ReceiveDamagePostfix(player, true, original);
            check("Bite: a redirected wound infects the actual protector only once", InfectionControl.Get(player.Health) == null
                && InfectionControl.Get(protector.Health)?.Severity == .25f, "cases=" + InfectionControl.Count);
            Hit(protector, false, 0f, source);
            check("Bite: a blocked second hit does not deepen an existing infection", InfectionControl.Get(protector.Health)?.Severity == .25f, "severity=" + InfectionControl.Get(protector.Health)?.Severity);
            Hit(protector, true, 1f, source);
            check("Bite: a second real wound still increases severity", InfectionControl.Get(protector.Health)?.Severity == .5f, "severity=" + InfectionControl.Get(protector.Health)?.Severity);
            Hit(npc, true, 1f, source);
            Hit(player, true, 1f, new { Character = new { Type = "Human" } });
            weapon.IsMelee = false; Hit(player, true, 1f, source); weapon.IsMelee = true;
            Hit(player, true, player.Health.Hp, source);
            check("Bite: non-player victims, human attackers, ranged and lethal damage never create a case", InfectionControl.Count == 1, "cases=" + InfectionControl.Count);
            Set(typeof(NetPatches), "_hosting", false); guestReady.SetValue(null, true);
            Hit(protector, true, 1f, source);
            check("Bite: guest playback cannot independently worsen a host case", InfectionControl.Get(protector.Health)?.Severity == .5f, "severity=" + InfectionControl.Get(protector.Health)?.Severity);
        }
        finally
        {
            guestReady.SetValue(null, wasReady);
            tracked.Clear(); tracked.AddRange(previous);
            UnityEngine.Random.Value = roll; InfectionPatches.RemoveAll();
        }
    }

    private static void Set(Type type, string name, object value)
    { type.GetField(name, Hidden).SetValue(null, value); }
    private static object Call(string name, params object[] args)
    { return typeof(NetPatches).GetMethod(name, Hidden).Invoke(null, args); }
    private static object EndingCall(string name, params object[] args)
    { return typeof(NetEnding).GetMethod(name, AnyStatic)?.Invoke(null, args); }
    private static void NativeEnded(NativeEnding source, bool wasOver)
    {
        bool after = source.IsGameOver, before;
        source.IsGameOver = wasOver;
        NetEnding.NativeEndingPrefix(source, out before);
        source.IsGameOver = after;
        NetEnding.NativeEndedPostfix(source, FailReason.Hunger, before);
    }

    private static void AddPurse(string owner, Controllers.StockroomsController controller)
    {
        var purses = (IDictionary)typeof(NetTreasury).GetField("Purses", Hidden).GetValue(null);
        Type type = typeof(NetTreasury).GetNestedType("Seat", BindingFlags.NonPublic);
        object seat = Activator.CreateInstance(type, true);
        type.GetField("Native").SetValue(seat, true);
        type.GetField("Controller").SetValue(seat, controller);
        type.GetField("Container").SetValue(seat, controller.Container);
        purses[owner] = seat;
    }

    private static void Progress(Patient patient, InfectionSection settings)
    {
        InfectionControl.Reset();
        InfectionControl.Infect(patient.Health, patient, 0.5f, 0f, 0f, 60f, settings);
        Set(typeof(InfectionPatches), "_applied", true);
        Set(typeof(InfectionPatches), "_s", settings);
        Controllers.Time.TimeController.GameplayTime = 120f;
        Set(typeof(InfectionPatches), "_lastSample", 119f);
        Set(typeof(InfectionPatches), "_hourAccum", 60f);
        InfectionPatches.Tick();
    }

    private static void TreatmentOwner(Action<string, bool, string> check)
    {
        NetCoop.ResetSaveState(); NetPeerRegistry.Reset();
        NetPeerRegistry.StartHost("infection host", "infection-host");
        NetPeerRegistry.Join("infection guest", "infection-guest");
        var settings = new InfectionSection { DrugCheckHours = 0.5f, DrugCureSeverity = 0.4f,
            NaturalRecoveryChancePerHour = 0f, HpDrainPerHourFraction = 0f, HoursToDeath = 10f };
        var host = new Controllers.StockroomsController();
        var guest = new Controllers.StockroomsController();
        GameBridge.CaptureStockrooms(host);
        Type container = host.Container.GetType();
        Set(typeof(NetTreasury), "_resourceIdType", typeof(ResourceID));
        Set(typeof(NetTreasury), "_getQuantity", container.GetMethod("GetResourceQuantity"));
        Set(typeof(NetTreasury), "_tryRemove", container.GetMethod("TryRemoveResource"));
        Set(typeof(NetTreasury), "_typesResolved", false);
        AddPurse("p1", guest);
        Controllers.Time.TimeController.HourLengthInGts = 60;
        Set(typeof(NetPatches), "_hosting", true);
        Set(typeof(NetPatches), "_session", null);
        var patient = new Patient { Id = "infected-guest" };
        NetPopulation.Bind(patient, "p1");
        host.Container.Resources[ResourceID.res_drugs] = 3f;
        guest.Container.Resources[ResourceID.res_drugs] = 0f;
        NetCoop.Enter("p3"); Progress(patient, settings);
        check("Functional infection: a guest without medicine cannot consume the host's medicine",
            InfectionControl.DosesUsed == 0 && host.Container.GetResourceQuantity(ResourceID.res_drugs) == 3f
                && InfectionControl.Get(patient.Health)?.Severity > 0.59f,
            "doses=" + InfectionControl.DosesUsed + " host stock=" + host.Container.GetResourceQuantity(ResourceID.res_drugs));
        host.Container.Resources[ResourceID.res_drugs] = 0f;
        guest.Container.Resources[ResourceID.res_drugs] = 2f;
        Progress(patient, settings);
        check("Functional infection: guest treatment consumes its own medicine even when the host has none",
            InfectionControl.DosesUsed == 1 && guest.Container.GetResourceQuantity(ResourceID.res_drugs) == 1f
                && InfectionControl.Get(patient.Health)?.Severity < 0.21f
                && host.Container.GetResourceQuantity(ResourceID.res_drugs) == 0f,
            "doses=" + InfectionControl.DosesUsed + " guest stock=" + guest.Container.GetResourceQuantity(ResourceID.res_drugs));
        check("Functional infection: treatment restores both caller colony and purse",
            NetCoop.CurrentOwner == "p3" && NetTreasury.CurrentOwner == "p3",
            NetCoop.CurrentOwner + "/" + NetTreasury.CurrentOwner);
        var grouped = new Patient { Id = "infected-grouped", IGroup = new object() };
        NetCoop.NoteSquadOwner(NetHost.HandleOf(grouped.IGroup), "p1");
        Progress(grouped, settings);
        check("Functional infection: an attributed squad supplies an unregistered member's medicine",
            InfectionControl.DosesUsed == 1 && guest.Container.GetResourceQuantity(ResourceID.res_drugs) == 0f,
            "doses=" + InfectionControl.DosesUsed);
        host.Container.Resources[ResourceID.res_drugs] = 3f;
        Progress(new Patient { Id = "unattributed-patient" }, settings);
        check("Functional infection: unknown ownership refuses treatment instead of charging the host",
            InfectionControl.DosesUsed == 0 && host.Container.GetResourceQuantity(ResourceID.res_drugs) == 3f,
            "doses=" + InfectionControl.DosesUsed);
        Set(typeof(NetPatches), "_hosting", false);
        Progress(patient, settings);
        check("Functional infection: single-player treatment still uses native scene medicine",
            InfectionControl.DosesUsed == 1 && host.Container.GetResourceQuantity(ResourceID.res_drugs) == 2f
                && NetCoop.CurrentOwner == "p3" && NetTreasury.CurrentOwner == "p3",
            "doses=" + InfectionControl.DosesUsed);
    }

    private static void Dispatch(NetSession session, NetMessage packet)
    {
        if (packet != null) typeof(NetSession).GetMethod("Dispatch", BindingFlags.NonPublic | BindingFlags.Instance)
            .Invoke(session, new object[] { packet });
    }

    private static void ProtocolRefusal(Action<string, bool, string> check)
    {
        var link = new ConnectionJourneyRegressionTests.Link();
        using (var host = new NetSession(NetRole.Host, "1.3.6") { Diagnostic = true })
        {
            host.HostOn(link, 42);
            link.Incoming.Enqueue(new NetMessage(NetMsg.Hello, new NetWriter()
                .I32(5).Text("1.3.6").Text("old protocol guest").Build()));
            host.Tick(0.01f);
            NetMessage bye = link.Sent.Find(packet => packet.Type == NetMsg.Bye);
            string reason = bye == null ? "" : new NetReader(bye.Payload).Text();
            string visible = Call("PlainReason", "peer left: " + reason) as string;
            check("Functional protocol: equal mod versions with incompatible wire formats explain the protocol difference",
                host.Phase == NetPhase.Dropped && reason.Contains("version mismatch")
                    && reason.Contains("protocol") && reason.Contains("5") && reason.Contains(NetSession.ProtoVersion.ToString())
                    && visible != null && visible.Contains("协议") && visible.Contains("同一份"),
                "wire=" + reason + " visible=" + visible);
        }
    }

    private static void Report(Action<string, bool, string> check)
    {
        NetCoop.ResetSaveState(); NetRoom.Reset();
        NetPeerRegistry.StartHost("report host", "report-host");
        NetPeerRegistry.Join("report guest", "report-guest");
        NetWar.Award("p0", 4); NetWar.Award("p1", 35); NetEnding.Track(7, 3);
        Set(typeof(NetPatches), "_hosting", true);
        var link = new ConnectionJourneyRegressionTests.Link();
        NetMessage baseline;
        using (var host = new NetSession(NetRole.Host, "report") { Diagnostic = true })
        {
            SignedHandshake.AutoHostOn(host, link, 42);
            link.Incoming.Enqueue(new NetMessage(NetMsg.Hello, new NetWriter()
                .I32(NetSession.ProtoVersion).Text("report").Text("report guest")
                .Text("").Text("").Text("report-baseline-guest").Build()));
            host.Tick(0.01f); link.Sent.Clear();
            Call("SendInitialState", host);
            for (int tick = 0; tick < 1000 && host.SendingBaseline && host.Active; tick++) host.Tick(0f);
            baseline = link.Sent.Find(packet => packet.Type == 24);
            int reportAt = link.Sent.FindIndex(packet => packet.Type == 24);
            int readyAt = link.Sent.FindIndex(packet => packet.Type == NetMsg.BaselineReady);
            check("Functional report: a fresh guest receives the authoritative report before baseline ready",
                host.Active && host.WorldSynchronized && !host.SendingBaseline && reportAt >= 0 && readyAt > reportAt,
                "report=" + reportAt + " ready=" + readyAt + " active=" + host.Active);
        }
        NetEnding.Track(8, 4); NetWar.Award("p1", 5);
        NetMessage early = EndingCall("PollReport", 0.25f) as NetMessage;
        NetMessage update = EndingCall("PollReport", 0.75f) as NetMessage;
        NetMessage unchanged = EndingCall("PollReport", 1f) as NetMessage;
        check("Functional report: changed reports publish within one second and unchanged reports stay quiet",
            early == null && update != null && unchanged == null,
            "early=" + (early != null) + " changed=" + (update != null) + " unchanged=" + (unchanged != null));
        NativeEnded(new NativeEnding(), false);
        check("Functional report: a skipped native ending cannot declare the room ended",
            NetEnding.Running && string.IsNullOrEmpty(NetEnding.Current.Reason), NetEnding.Line());
        NetEnding.Current.Result = 0; NetEnding.Current.Reason = "";
        NativeEnded(new NativeEnding { IsGameOver = true }, true);
        check("Functional report: an already ended native controller cannot invent a new outcome",
            NetEnding.Running && string.IsNullOrEmpty(NetEnding.Current.Reason), NetEnding.Line());
        NetEnding.Current.Result = 0; NetEnding.Current.Reason = "";
        NativeEnded(new NativeEnding { IsGameOver = true }, false);
        NetMessage ended = EndingCall("Report") as NetMessage;
        check("Functional report: native ending records the actual outcome and reason without inventing a victory",
            !NetEnding.Running && NetEnding.Current.Result == 2 && NetEnding.Current.Reason.Contains("饥饿"),
            NetEnding.Line());
        NetEnding.Reset(); NetWar.Reset();
        Set(typeof(NetPatches), "_hosting", false);
        using (var guest = new NetSession(NetRole.Client, "report") { Diagnostic = true })
        using (var old = new NetSession(NetRole.Client, "report") { Diagnostic = true })
        {
            Call("Wire", guest); Call("Wire", old); Set(typeof(NetPatches), "_session", guest);
            Dispatch(guest, baseline);
            check("Functional report: the guest's real line and summary use host totals and ranking",
                NetEnding.Line().Contains("第 7 天") && NetEnding.Line().Contains("3 单")
                    && NetEnding.Summary().Contains("report guest 35")
                    && NetEnding.Summary().Contains("report host 4"), NetEnding.Summary());
            Dispatch(guest, update); Dispatch(guest, baseline);
            check("Functional report: an older report cannot roll guest totals or scores backward",
                NetEnding.Line().Contains("第 8 天") && NetEnding.Line().Contains("4 单")
                    && NetEnding.Summary().Contains("report guest 40"), NetEnding.Summary());
            Dispatch(guest, ended);
            check("Functional report: the guest sees the native outcome reason and final ranking",
                !NetEnding.Running && NetEnding.Current.Result == 2 && NetEnding.Current.Score == 4
                    && NetEnding.Summary().Contains("饥饿") && NetEnding.Summary().Contains("report guest 40"),
                NetEnding.Summary());
            Call("ResetRoomTransient", true); Dispatch(old, update);
            check("Functional report: leaving clears remote results and ignores an obsolete session callback",
                NetEnding.Current.Day == 0 && NetEnding.Current.Orders == 0
                    && !NetEnding.Summary().Contains("report guest 40"), NetEnding.Summary());
            Dispatch(guest, baseline);
            check("Functional report: a reconnect accepts its fresh lower revision baseline",
                NetEnding.Current.Day == 7 && NetEnding.Summary().Contains("report guest 35"), NetEnding.Summary());
            bool invalidRejected = false;
            try { Dispatch(guest, new NetMessage(24, new NetWriter().U8(1).I32(999).U8(2)
                .I32(-1).I32(0).I32(0).Text("bad").Text("bad ranking").Build())); }
            catch (TargetInvocationException e) { invalidRejected = e.InnerException is System.IO.InvalidDataException; }
            check("Functional report: malformed authoritative reports cannot partially replace the visible report",
                invalidRejected && NetEnding.Current.Day == 7 && NetEnding.Summary().Contains("report guest 35"),
                "rejected=" + invalidRejected + " day=" + NetEnding.Current.Day);
            var legacy = NetEnding.Encode(new NetEnding.State { Result = 2, Day = 9, Orders = 6, Score = 4, Reason = "HQ fallen" });
            Dispatch(guest, legacy);
            check("Functional report: legacy ending messages still update the report without replacing native game ending",
                !NetEnding.Running && NetEnding.Line().Contains("第 9 天") && NetEnding.Summary().Contains("HQ fallen"),
                NetEnding.Line());
            NetEnding.Reset(); Dispatch(guest, legacy); Call("ResetRoomTransient", true);
            check("Functional report: leaving a legacy-only room clears its remote result",
                NetEnding.Current.Day == 0 && NetEnding.Current.Orders == 0 && NetEnding.Running, NetEnding.Line());
            NetEnding.Import(new NetEnding.Paper { Day = 12, Orders = 8, Reason = "saved" });
            NetPatches.OnWorldInitializing();
            check("Functional report: world initialization discards the preceding world's report",
                NetEnding.Current.Day == 0 && NetEnding.Current.Orders == 0, NetEnding.Line());
        }
    }
}
