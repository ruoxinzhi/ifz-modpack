using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using IFZ.ModPack;

internal static class MultiplayerJourneyRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;
    private static object Call(string name, params object[] args)
    { return typeof(NetPatches).GetMethod(name, Hidden).Invoke(null, args); }

    public static void Run(Action<string, bool, string> check)
    {
        IdentityHistory(check);
        LegacyRecovery(check);
    }

    private static void LegacyRecovery(Action<string, bool, string> check)
    {
        bool hosting = NetPatches.Hosting;
        int generation = (int)typeof(NetPatches).GetField("_roomGeneration", Hidden).GetValue(null);
        var popupState = new Dictionary<FieldInfo, object>();
        foreach (string name in new[] { "_popup", "_settingsType", "_popupShow", "_settingsText", "_settingsAction", "_bindFailures", "_bindRetryAt" })
        {
            FieldInfo field = typeof(DecisionPanel).GetField(name, Hidden); popupState[field] = field.GetValue(null);
        }
        List<NetRoom.Entry> sessions = NetRoom.Snapshot;
        NetRoom.Reset(); NetCoop.ResetSaveState();
        try
        {
            NetPeerRegistry.RestoreHistory(null, new[] { "p0", "p1" });
            NetPeerRegistry.StartHost("host", "legacy-host");
            NetBases.Register("legacy-home", "p1", 100, 200, new object());
            string returningKey = NetIdentity.PublicKey(SignedHandshake.DirectoryFor("legacy-player"), "signed-fixture-world");
            NetPeer returning = NetPeerRegistry.JoinAuthenticated("returning player", "legacy-player", returningKey, "");
            var link = new ConnectionJourneyRegressionTests.Link();
            using (var session = new NetSession(NetRole.Host, "legacy-test") { Diagnostic = true })
            {
                session.AuthenticatedSeatFor = delegate { return returning.Owner; }; SignedHandshake.AutoHostOn(session, link, 42);
                link.Incoming.Enqueue(new NetMessage(NetMsg.Hello, new NetWriter()
                    .I32(NetSession.ProtoVersion).Text("legacy-test").Text("returning player")
                    .Text("").Text("").Text("legacy-player").Build()));
                session.Tick(0.01f); NetRoom.Add(returning.Owner, session);
                MethodInfo restore = typeof(NetPatches).GetMethod("RestoreLegacyColony", Hidden);
                typeof(NetPatches).GetField("_hosting", Hidden).SetValue(null, true);
                var popup = new DecisionRecoveryRegressionTests.Popup();
                DecisionRecoveryRegressionTests.Bind(popup);
                Call("ShowLegacyRecovery", null, 0, generation);
                bool firstPage = popup.Title == "选择旧殖民地";
                popup.Click(0); bool recipientPage = popup.Title == "选择接收玩家";
                popup.Click(0); bool confirmation = popup.Title == "确认交还旧殖民地" && popup.Body.Contains("100, 200");
                Action stale = popup.Buttons == null ? null : popup.Buttons[0].Click;
                typeof(NetPatches).GetField("_roomGeneration", Hidden).SetValue(null, generation + 1);
                if (stale != null) stale();
                check("联机全流程：原生交还弹窗需要逐步确认且旧房间的迟到确认无效",
                    firstPage && recipientPage && confirmation && NetPeerRegistry.Of("p1").Key == "" && session.Active,
                    "native pages=" + firstPage + "/" + recipientPage + "/" + confirmation);
                Call("ShowLegacyRecovery", null, 0, generation + 1);
                popup.Click(0); popup.Click(0); popup.Click(0);
                string result = NetPeerRegistry.Of("p1").PublicKey == returningKey ? null : "native confirmation failed";
                NetPeer old = NetPeerRegistry.Of("p1");
                check("联机全流程：旧存档殖民地只经房主明确交还后绑定到原玩家身份",
                    result == null && old != null && old.PublicKey == returningKey && !old.Active
                    && string.IsNullOrEmpty(NetPeerRegistry.Of(returning.Owner).PublicKey) && !returning.Active
                    && NetBases.Of("p1")?.Key == "legacy-home" && link.Disposed,
                    "restore=" + result + " oldOwner=" + old?.Owner);
                NetPeer again = NetPeerRegistry.JoinAuthenticated("renamed after restoration", "legacy-player", returningKey, "");
                check("联机全流程：交还旧殖民地后重新入房恢复原总部且不混用新身份",
                    result == null && again != null && again.Owner == "p1" && NetBases.Of(again.Owner)?.Key == "legacy-home",
                    "rejoin owner=" + again?.Owner);
                if (restore != null)
                {
                    string extraKey = NetIdentity.PublicKey(SignedHandshake.DirectoryFor("legacy-other"), "signed-fixture-world");
                    NetPeer extra = NetPeerRegistry.JoinAuthenticated("other player", "legacy-other", extraKey, "");
                    using (var second = new NetSession(NetRole.Host, "legacy-test") { Diagnostic = true })
                    {
                        var secondLink = new ConnectionJourneyRegressionTests.Link();
                        second.AuthenticatedSeatFor = delegate { return extra.Owner; }; SignedHandshake.AutoHostOn(second, secondLink, 42);
                        secondLink.Incoming.Enqueue(new NetMessage(NetMsg.Hello, new NetWriter()
                            .I32(NetSession.ProtoVersion).Text("legacy-test").Text("other player")
                            .Text("").Text("").Text("legacy-other").Build()));
                        second.Tick(0.01f); NetRoom.Add(extra.Owner, second);
                        string twice = (string)restore.Invoke(null, new object[] { "p1", extra.Owner });
                        typeof(NetPatches).GetField("_hosting", Hidden).SetValue(null, false);
                        string nonhost = (string)restore.Invoke(null, new object[] { returning.Owner, extra.Owner });
                        check("联机全流程：旧弹窗不能重分配已有身份的殖民地且客人无交还权限",
                            twice != null && nonhost != null && NetPeerRegistry.Of("p1").PublicKey == returningKey && second.Active,
                            "both stale confirmation and non-host requests must fail closed");
                    }
                }
            }
        }
        finally
        {
            typeof(NetPatches).GetField("_hosting", Hidden).SetValue(null, hosting);
            typeof(NetPatches).GetField("_roomGeneration", Hidden).SetValue(null, generation);
            foreach (var field in popupState) field.Key.SetValue(null, field.Value);
            NetRoom.Reset(); foreach (NetRoom.Entry entry in sessions) NetRoom.Add(entry.Owner, entry.Session);
            NetCoop.ResetSaveState();
        }
    }

    private static void IdentityHistory(Action<string, bool, string> check)
    {
        string directory = Path.Combine(Path.GetTempPath(), "ifz-journey-" + Guid.NewGuid().ToString("N"));
        try
        {
            NetCoop.ResetSaveState(); NetPeerRegistry.Reset();
            NetPeerRegistry.Join("host", "journey-host");
            var guests = new List<NetPeer>();
            for (int i = 0; i < 7; i++) guests.Add(NetPeerRegistry.Join("guest-" + i, "journey-" + i));
            NetPeer old = guests[2];
            NetBases.Register("journey-old-home", old.Owner, 10, 20, new object());
            NetPeerRegistry.Leave(old.Owner);
            NetPeer newcomer = NetPeerRegistry.Join("newcomer", "journey-new");
            check("联机全流程：满员房有人离开后新玩家可用独立身份补位",
                newcomer != null && newcomer.Owner != old.Owner && NetPeerRegistry.ActiveCount == 8
                && NetBases.Of(old.Owner) != null && NetBases.Of(newcomer.Owner) == null,
                "new=" + (newcomer == null ? "refused" : newcomer.Owner) + " old=" + old.Owner);
            NetPeer excess = NetPeerRegistry.Join("old renamed", "journey-2");
            check("联机全流程：旧玩家回归也不能绕过八人同时在线上限",
                excess == null && NetPeerRegistry.ActiveCount <= 8, "historical identity is not an extra admission slot");
            if (excess != null) NetPeerRegistry.Leave(excess.Owner);
            if (newcomer != null) NetPeerRegistry.Leave(newcomer.Owner);
            NetPeer returned = NetPeerRegistry.Join("old renamed", "journey-2");
            check("联机全流程：有空位后原玩家回到原殖民地", returned != null
                && returned.Owner == old.Owner && NetBases.Of(returned.Owner)?.Key == "journey-old-home",
                "renaming cannot replace stable colony ownership");
            Call("RetireSeat", old.Owner, "left");
            check("联机全流程：主动退出和宽限结束保留玩家原有总部",
                NetBases.Of(old.Owner)?.Key == "journey-old-home", "offline colony remains owned by its original player");

            NetCoop.Save(directory); NetPeerRegistry.Reset(); NetCoop.Load(directory);
            NetPeerRegistry.Join("host renamed", "journey-host");
            NetPeer afterReload = NetPeerRegistry.Join("new after reload", "journey-after-reload");
            NetPeer savedOwner = NetPeerRegistry.Join("old renamed again", "journey-2");
            check("联机全流程：读档后新客人不能按进房顺序继承旧殖民地",
                afterReload != null && afterReload.Owner != old.Owner && savedOwner != null
                && savedOwner.Owner == old.Owner && NetBases.Of(savedOwner.Owner) != null,
                "save/load must preserve identity-to-colony mapping before admission");

            NetCoop.ResetSaveState(); NetPeerRegistry.Reset();
            NetPeerRegistry.Join("host", "history-host");
            var identities = new HashSet<string>(); NetPeer last = null; bool distinct = true;
            for (int i = 0; i < 300; i++)
            {
                NetPeer peer = NetPeerRegistry.Join("visitor-" + i, "history-" + i);
                if (peer == null) { distinct = false; break; }
                distinct &= identities.Add(peer.Owner); last = peer; NetPeerRegistry.Leave(peer.Owner);
            }
            check("联机全流程：长期房间三百位历史玩家不耗尽在线名额也不复用身份",
                distinct && identities.Count == 300 && NetPeerRegistry.ActiveCount == 1,
                "historical=" + identities.Count + " online=" + NetPeerRegistry.ActiveCount);
            List<NetPeer> decoded = NetCmd.DecRoster(NetCmd.EncRoster(NetPeerRegistry.Snapshot(), new List<string>()).Payload).Seats;
            bool allNames = decoded.Count == 301;
            if (last != null)
            {
                string id = last.Owner;
                GroupState group = NetCmd.DecGroups(NetCmd.EncGroups(new List<GroupState> {
                    new GroupState { Id = "history-group", Owner = id } }).Payload)[0];
                UnitState person = NetCmd.DecUnits(NetCmd.EncUnits(new List<UnitState> {
                    new UnitState { Id = "history-person", Owner = id } }).Payload)[0];
                var wave = new WaveState { Id = "history-wave" };
                wave.Groups.Add(new WaveGroup { HostGroupId = "history-enemy", TargetOwner = id });
                WaveState mirrored = NetCmd.DecWave(NetCmd.EncWave(wave).Payload);
                allNames &= group.Owner == id && person.Owner == id && mirrored.Groups[0].TargetOwner == id;
            }
            else allNames = false;
            check("联机全流程：超过字节范围的历史身份仍完整同步名单人物队伍和尸潮目标",
                allNames, "roster=" + decoded.Count + " expected=301");
        }
        finally
        {
            NetCoop.ResetSaveState(); NetPeerRegistry.Reset();
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }
}
