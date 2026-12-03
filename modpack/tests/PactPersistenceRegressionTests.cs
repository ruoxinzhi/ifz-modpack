using System;
using System.Reflection;
using IFZ.ModPack;

internal static class PactPersistenceRegressionTests
{
    public static void Run(Action<string, bool, string> check)
    {
        var peers = NetPeerRegistry.Snapshot();
        var wars = NetPact.ExportPairs();
        var alliances = NetPact.ExportAlliances();
        var offers = NetPact.ExportAllianceOffers();
        FieldInfo dirty = typeof(NetCoop).GetField("_worldDirty", BindingFlags.NonPublic | BindingFlags.Static);
        bool savedDirty = (bool)dirty.GetValue(null);
        try
        {
            NetPeerRegistry.Reset();
            NetPeerRegistry.Join("host", "pact-host");
            NetPeerRegistry.Join("guest", "pact-guest");
            NetPact.ImportPairs(null);
            dirty.SetValue(null, false);
            bool war = NetPact.SetTruce("p0", "p1", false);
            bool warDirty = (bool)dirty.GetValue(null);
            dirty.SetValue(null, false);
            bool repeatedWar = NetPact.SetTruce("p0", "p1", false);
            check("外交存档：宣战实际变更才标记待保存",
                war && warDirty && !repeatedWar && !(bool)dirty.GetValue(null),
                "首次宣战必须入存档，重复宣战不应产生新写入");

            dirty.SetValue(null, false);
            bool peace = NetPact.SetTruce("p0", "p1", true);
            bool peaceDirty = (bool)dirty.GetValue(null);
            dirty.SetValue(null, false);
            bool repeatedPeace = NetPact.SetTruce("p0", "p1", true);
            check("外交存档：停战实际变更才标记待保存",
                peace && peaceDirty && !repeatedPeace && !(bool)dirty.GetValue(null),
                "停战必须持久化，重复停战应幂等");

            string offer = NetPact.TryOfferAlliance("p0", "p1");
            bool offerDirty = (bool)dirty.GetValue(null);
            dirty.SetValue(null, false);
            string repeatedOffer = NetPact.TryOfferAlliance("p0", "p1");
            check("外交存档：同盟邀请实际变更才标记待保存",
                offer == null && offerDirty && repeatedOffer == null && !(bool)dirty.GetValue(null),
                "重复邀请不应制造持久化写入");

            dirty.SetValue(null, false);
            string accepted = NetPact.TryAcceptAlliance("p1", "p0");
            bool acceptedDirty = (bool)dirty.GetValue(null);
            dirty.SetValue(null, false);
            string repeatedAccept = NetPact.TryAcceptAlliance("p1", "p0");
            check("外交存档：双方确认同盟只保存一次实际变更",
                accepted == null && acceptedDirty && repeatedAccept != null && !(bool)dirty.GetValue(null),
                "重复确认不能改变状态");

            dirty.SetValue(null, false);
            int left = NetPact.LeaveAlliance("p1");
            bool leftDirty = (bool)dirty.GetValue(null);
            dirty.SetValue(null, false);
            int repeatedLeave = NetPact.LeaveAlliance("p1");
            check("外交存档：退出同盟实际变更才标记待保存",
                left == 1 && leftDirty && repeatedLeave == 0 && !(bool)dirty.GetValue(null),
                "退出必须持久化，重复退出应幂等");

            NetPact.SetTruce("p0", "p1", false);
            dirty.SetValue(null, false);
            int forgotten = NetPact.Forget("p1");
            bool forgottenDirty = (bool)dirty.GetValue(null);
            dirty.SetValue(null, false);
            int repeatedForget = NetPact.Forget("p1");
            check("外交存档：清除离房玩家战争关系也标记待保存",
                forgotten == 1 && forgottenDirty && repeatedForget == 0 && !(bool)dirty.GetValue(null),
                "不能依赖其他玩法碰巧把存档标脏");
        }
        finally
        {
            NetPeerRegistry.ApplyRoster(peers);
            NetPact.ImportPairs(wars); NetPact.ImportAlliances(alliances, offers);
            dirty.SetValue(null, savedDirty);
        }
    }
}
