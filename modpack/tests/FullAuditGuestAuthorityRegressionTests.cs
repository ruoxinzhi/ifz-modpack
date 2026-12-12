using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;

internal static class FullAuditGuestAuthorityRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;
    private static void Set(Type type, string name, object value)
    { type.GetField(name, Hidden).SetValue(null, value); }
    private static object Call(string method, params object[] args)
    { return typeof(NetPatches).GetMethod(method, Hidden).Invoke(null, args); }

    internal sealed class Fixture : IDisposable
    {
        internal readonly ConnectionJourneyRegressionTests.Link Link = new ConnectionJourneyRegressionTests.Link();
        internal readonly NetSession Session;
        private readonly Dictionary<FieldInfo, object> _saved = new Dictionary<FieldInfo, object>();
        private readonly HashSet<string> _patches = new HashSet<string>(HarmonyLib.Harmony.Active);
        internal string Owner { get { return Session.MyOwner; } }
        internal Fixture()
        {
            foreach (Type type in new[] { typeof(NetPatches), typeof(GameBridge), typeof(NetCombat), typeof(NetUnits), typeof(NetTreasury) })
                foreach (FieldInfo field in type.GetFields(Hidden | BindingFlags.Public))
                    if (!field.IsLiteral && !field.IsInitOnly) _saved[field] = field.GetValue(null);
            NetRoom.Reset(); NetPeerRegistry.Reset(); NetPact.Reset(); NetChat.Reset(); NetCoop.Reset(); NetBases.Reset();
            NetPeerRegistry.StartHost("authority-host", "authority-host-key"); NetCoop.EnsureWorldId();
            Set(typeof(NetPatches), "_hosting", true); Set(typeof(NetPatches), "_roomId", "authority-room");
            Set(typeof(NetPatches), "_s", new MultiplayerSection { PlayerName = "authority-host" });
            SignedHandshake.PrepareNativeWorld();
            Session = new NetSession(NetRole.Host, ModPackInfo.Version) { Diagnostic = true };
            Call("Wire", Session); Session.OnActivated = null;
            SignedHandshake.AutoHostOn(Session, Link, 42, "authority-guest");
            Link.Incoming.Enqueue(new NetMessage(NetMsg.Hello, new NetWriter().I32(NetSession.ProtoVersion)
                .Text(ModPackInfo.Version).Text("authority-guest").Text("").Text("").Text("authority-guest").Build()));
            Session.Tick(.01f);
            if (!Session.Active || string.IsNullOrEmpty(Owner)) throw new InvalidOperationException("Signed fixture admission failed: " + Session.Reason);
            NetRoom.Add(Owner, Session); Link.Sent.Clear();
        }
        internal void Synchronize()
        {
            if (!Session.SendingBaseline)
                Session.BeginBaseline(new[] { new NetMessage(NetMsg.BaselineReady, new byte[0]) });
            for (int i = 0; i < 1100 && !Session.WorldSynchronized; i++) Session.Tick(.001f);
            if (!Session.WorldSynchronized) throw new InvalidOperationException("Baseline did not finish");
            Link.Sent.Clear();
        }
        internal bool? Send(NetMessage command)
        {
            Link.Sent.Clear(); Link.Incoming.Enqueue(command); Session.Tick(.01f);
            NetMessage result = Link.Sent.FindLast(message => message.Type == NetMsg.CmdResult);
            if (result == null) return null;
            var reader = new NetReader(result.Payload); reader.U16(); return reader.Bool();
        }
        public void Dispose()
        {
            Session.Dispose(); NetRoom.Reset(); NetPeerRegistry.Reset(); NetPact.Reset(); NetChat.Reset();
            NetCoop.Reset(); NetBases.Reset(); NetCombat.Unbind(); NetUnits.Unbind(); NetTreasury.Unbind(); NetTreasury.Reset();
            foreach (var field in _saved) field.Key.SetValue(null, field.Value);
            HarmonyLib.Harmony.Active.Clear(); foreach (string id in _patches) HarmonyLib.Harmony.Active.Add(id);
            GameBridge.ClearResolveCache();
        }
    }

    internal static void Run(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture())
        {
            bool? early = fixture.Send(NetCmd.EncAlliance(NetCmd.OfferAlliance, "p0", 1));
            check("Guest authority: signed admission alone cannot mutate diplomacy before baseline",
                early == false && !NetPact.HasAllianceOffer(fixture.Owner, "p0"), "ack=" + early);
            fixture.Session.BeginBaseline(PendingBaseline());
            bool? during = fixture.Send(NetCmd.EncAlliance(NetCmd.OfferAlliance, "p0", 2));
            check("Guest authority: commands stay rejected while baseline streaming is incomplete",
                during == false && !fixture.Session.WorldSynchronized && !NetPact.HasAllianceOffer(fixture.Owner, "p0"), "ack=" + during);
            fixture.Synchronize();
            bool? ready = fixture.Send(NetCmd.EncAlliance(NetCmd.OfferAlliance, "p0", 3));
            check("Guest authority: synchronized guests can submit their own alliance offer",
                ready == true && NetPact.HasAllianceOffer(fixture.Owner, "p0"), "ack=" + ready);
            float tide = NetPact.Tide;
            bool? changed = fixture.Send(NetCmd.EncTide(3f, 4));
            check("Guest authority: a guest cannot change room-wide horde pressure",
                changed == false && NetPact.Tide == tide, "ack=" + changed + " tide=" + NetPact.Tide);
            bool truce = NetPact.Truce;
            bool? globalPeace = fixture.Send(NetCmd.EncPact(!truce, 5));
            check("Guest authority: the legacy global pact verb cannot bypass player diplomacy",
                globalPeace == false && NetPact.Truce == truce, "ack=" + globalPeace + " truce=" + NetPact.Truce);
            string hostResult = (string)Call("RunLocal", NetCmd.EncTide(2f, 6), "p0");
            check("Guest authority: the actual host retains room administration",
                hostResult == null && NetPact.Tide == 2f, "result=" + hostResult);
            NetRoom.Remove(fixture.Owner);
            bool? stale = fixture.Send(NetCmd.EncTide(3f, 7));
            check("Guest authority: a detached authenticated connection cannot execute room commands",
                stale != true && NetPact.Tide == 2f, "ack=" + stale);
        }
        using (var fixture = new Fixture())
        {
            fixture.Synchronize();
            var stockrooms = new Controllers.StockroomsController();
            stockrooms.Container.ForceAddResource(Gameplay.GameResources.ResourceID.res_food_rations, 50f, Gameplay.GameResources.ResourceAddReason.None);
            Set(typeof(GameBridge), "_stockrooms", stockrooms); Set(typeof(GameBridge), "_pContainer", null);
            Type seatType = typeof(NetTreasury).GetNestedType("Seat", BindingFlags.NonPublic);
            object purse = Activator.CreateInstance(seatType, true);
            seatType.GetField("Native").SetValue(purse, true); seatType.GetField("Controller").SetValue(purse, stockrooms);
            seatType.GetField("Container").SetValue(purse, stockrooms.Container);
            ((IDictionary)typeof(NetTreasury).GetField("Purses", Hidden).GetValue(null))["p0"] = purse;
            Type container = stockrooms.Container.GetType();
            Set(typeof(NetTreasury), "_resourceIdType", typeof(Gameplay.GameResources.ResourceID));
            Set(typeof(NetTreasury), "_getQuantity", container.GetMethod("GetResourceQuantity"));
            Set(typeof(NetTreasury), "_tryRemove", container.GetMethod("TryRemoveResource"));
            Set(typeof(NetTreasury), "_add", container.GetMethod("AddResource"));
            Set(typeof(NetTreasury), "_forceAdd", container.GetMethod("ForceAddResource"));
            NetCoop.Enter(fixture.Owner); NetTreasury.Set("res_food_rations", 20f); NetCoop.Exit();
            bool? theft = fixture.Send(NetCmd.EncGift("res_food_rations", 20f, true, 10));
            check("Guest authority: changing Gift direction cannot withdraw another player's resources",
                theft == false && GameBridge.ResourceQuantity("res_food_rations") == 50f
                    && NetCoop.Holdings(fixture.Owner, "res_food_rations") == 20f, "ack=" + theft);
            bool? gift = fixture.Send(NetCmd.EncGift("res_food_rations", 10f, false, 11));
            check("Guest authority: a guest may still give its own resources to the host",
                gift == true && GameBridge.ResourceQuantity("res_food_rations") == 60f
                    && NetCoop.Holdings(fixture.Owner, "res_food_rations") == 10f, "ack=" + gift);
            foreach (float amount in new[] { float.NaN, float.PositiveInfinity, -1f })
            {
                bool? invalid = fixture.Send(NetCmd.EncGift("res_food_rations", amount, false, 12));
                check("Guest authority: malformed gift amounts cannot alter either purse", invalid == false
                    && GameBridge.ResourceQuantity("res_food_rations") == 60f
                    && NetCoop.Holdings(fixture.Owner, "res_food_rations") == 10f, "amount=" + amount + " ack=" + invalid);
            }

            FieldInfo saveConfig = typeof(GameplayPersistence).GetField("_config", Hidden);
            object previousConfig = saveConfig.GetValue(null);
            try
            {
                saveConfig.SetValue(null, new ModPackConfig { Enabled = true });
                GameplayPersistence.NativeSavePrefix();
                bool savePending = GameplayPersistence.NativeSaveInProgress;
                float hostBeforeSaveGift = GameBridge.ResourceQuantity("res_food_rations");
                float guestBeforeSaveGift = NetCoop.Holdings(fixture.Owner, "res_food_rations");
                bool rewardDeferred = !NetCoop.GrantReward("p0", "res_food_rations", 5f);
                string localRefused = (string)Call("RunLocal", NetCmd.EncContribute(5f, 14), "p0");
                bool? duringSave = fixture.Send(NetCmd.EncGift("res_food_rations", 5f, false, 13));
                bool unchanged = GameBridge.ResourceQuantity("res_food_rations") == hostBeforeSaveGift
                    && NetCoop.Holdings(fixture.Owner, "res_food_rations") == guestBeforeSaveGift;
                GameplayPersistence.NativeSavedPostfix(false, null);
                check("Guest authority: an in-flight native save rejects resource-changing guest commands",
                    savePending && rewardDeferred && localRefused != null && duringSave == false && unchanged
                        && !GameplayPersistence.NativeSaveInProgress,
                    "savePending=" + savePending + " ack=" + duringSave + " unchanged=" + unchanged);
            }
            finally { saveConfig.SetValue(null, previousConfig); }
        }
    }

    private static IEnumerable<NetMessage> PendingBaseline()
    { for (int i = 0; i < 1000; i++) yield return null; yield return new NetMessage(NetMsg.BaselineReady, new byte[0]); }
}
