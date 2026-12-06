using System;
using System.Collections.Generic;
using System.Diagnostics;
using IFZ.ModPack;

internal static class FullAuditWarPactRegressionTests
{
    public static void Run(Action<string, bool, string> check)
    {
        var peers = NetPeerRegistry.Snapshot();
        var wars = NetPact.ExportPairs();
        var alliances = NetPact.ExportAlliances();
        var offers = NetPact.ExportAllianceOffers();
        var snapshot = NetWar.Snapshot;
        var capture = NetWar.OnCapture;
        var score = NetWar.OnScore;
        bool enabled = NetPvp.Enabled;
        try
        {
            RetiredTarget(check, false);
            RetiredTarget(check, true);
            ChangedDefender(check);
            ReplacedBody(check);
            DisabledCapture(check);
            BuildingSiegeFeedback(check);
            RelationQueries(check);
        }
        finally
        {
            NetWar.Reset(); NetBases.Reset(); NetCoop.Reset();
            NetPeerRegistry.ApplyRoster(peers);
            NetPact.ImportPairs(wars); NetPact.ImportAlliances(alliances, offers);
            NetWar.Snapshot = snapshot; NetWar.OnCapture = capture; NetWar.OnScore = score;
            NetPvp.Enabled = enabled;
        }
    }

    private static void Room()
    {
        NetWar.Reset(); NetBases.Reset(); NetCoop.Reset(); NetPact.Reset(); NetPeerRegistry.Reset();
        for (int i = 0; i < 4; i++) NetPeerRegistry.Join("war-pact-" + i);
        NetPact.SetTruce("p1", "p2", false);
        NetPact.SetTruce("p3", "p2", false);
        NetCoop.NoteSquadOwner(7102, "p2");
        NetWar.OnCapture = null; NetWar.OnScore = null; NetPvp.Enabled = true;
        NetWar.Snapshot = () => new List<GroupState> { new GroupState { Handle = 7102, Members = 4 } };
    }

    private sealed class Building
    { public bool IsRuined { get; set; } }

    private static void RetiredTarget(Action<string, bool, string> check, bool headquarters)
    {
        Room();
        const string key = "retired-siege";
        var body = new Building();
        if (headquarters) NetBases.Register(key, "p1", 0f, 0f, body);
        else NetCoop.RegisterControlledStructure(key, "p1", 0f, 0f, body);
        NetWar.Tick(299f);
        bool started = NetWar.PressureOn(key) == 299f;
        if (headquarters) NetBases.Fallen(key, 4); else body.IsRuined = true;
        NetWar.Tick(1f);
        check("War lifecycle: retiring " + (headquarters ? "a headquarters" : "an ordinary building") + " removes its siege",
            started && NetWar.PressureOn(key) == 0f && NetWar.AttackerOn(key) == "",
            "pressure=" + NetWar.PressureOn(key) + " attacker=" + NetWar.AttackerOn(key));
        if (headquarters) NetBases.Register(key, "p1", 0f, 0f, null);
        else NetCoop.RegisterControlledStructure(key, "p1", 0f, 0f, null);
        int captures = NetWar.Tick(1f);
        check("War lifecycle: rebuilding " + (headquarters ? "a headquarters" : "an ordinary building") + " starts a fresh siege",
            captures == 0 && NetWar.PressureOn(key) == 1f && NetWar.Captures == 0,
            "captures=" + captures + " pressure=" + NetWar.PressureOn(key));
    }

    private static void ChangedDefender(Action<string, bool, string> check)
    {
        Room();
        const string key = "new-defender";
        NetCoop.RegisterControlledStructure(key, "p1", 0f, 0f, null);
        NetWar.Tick(299f);
        bool changed = NetCoop.TransferControlledStructure(key, "p3");
        int captures = NetWar.Tick(1f);
        check("War lifecycle: a different defender cannot inherit the previous owner's siege",
            changed && captures == 0 && NetCoop.StructureOwner(key) == "p3" && NetWar.PressureOn(key) == 1f,
            "captures=" + captures + " owner=" + NetCoop.StructureOwner(key) + " pressure=" + NetWar.PressureOn(key));
    }

    private static void ReplacedBody(Action<string, bool, string> check)
    {
        Room();
        const string key = "replaced-body";
        NetCoop.RegisterControlledStructure(key, "p1", 0f, 0f, new Building());
        NetWar.Tick(299f);
        NetCoop.RegisterControlledStructure(key, "p1", 0f, 0f, new Building());
        NetWar.Tick(1f);
        check("War lifecycle: replacing the native building starts a new siege even between ticks",
            NetWar.PressureOn(key) == 1f, "pressure=" + NetWar.PressureOn(key));
    }

    private static void DisabledCapture(Action<string, bool, string> check)
    {
        Room();
        const string key = "pvp-disabled";
        NetCoop.RegisterControlledStructure(key, "p1", 0f, 0f, null);
        NetWar.Tick(299f); NetWar.Award("p2", 7);
        NetPvp.Enabled = false;
        int samples = 0;
        NetWar.Snapshot = () => { samples++; return new List<GroupState> { new GroupState { Handle = 7102, Members = 4 } }; };
        int captures = NetWar.Tick(1f);
        check("War policy: disabling PvP stops occupation and clears pending pressure",
            captures == 0 && samples == 0 && NetWar.PressureOn(key) == 0f
                && NetCoop.StructureOwner(key) == "p1" && NetWar.ScoreOf("p2") == 7,
            "captures=" + captures + " samples=" + samples + " owner=" + NetCoop.StructureOwner(key));
        NetPvp.Enabled = true; NetWar.Tick(1f);
        check("War policy: enabling PvP requires a new full occupation",
            NetWar.PressureOn(key) == 1f && NetCoop.StructureOwner(key) == "p1",
            "pressure=" + NetWar.PressureOn(key));
    }

    private static void RelationQueries(Action<string, bool, string> check)
    {
        Room();
        var links = new List<string> { "p0|p1" };
        for (int i = 0; i < 1000; i++) links.Add("history-a" + i + "|history-b" + i);
        NetPact.ImportAlliances(links, null);
        bool correct = NetPact.CanFight("p0", "p2") && NetPact.CanFight("p2", "p1")
            && NetPact.AreAllied("p0", "p1") && !NetPact.CanFight("p0", "p1")
            && !NetPact.AreAllied("p0", "p3") && !NetPact.CanFight("p0", "unknown");
        long before = GC.GetAllocatedBytesForCurrentThread();
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < 1200; i++)
            correct &= NetPact.CanFight("p0", "p2") && NetPact.AreAllied("p0", "p1");
        watch.Stop();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Console.WriteLine("MEASURE diplomacy stable 2400 queries: bytes=" + bytes + " ms=" + watch.Elapsed.TotalMilliseconds.ToString("F3"));
        check("Diplomacy scale: stable targeting queries reuse the relation graph", correct && bytes < 4096,
            "bytes=" + bytes + " elapsedMs=" + watch.Elapsed.TotalMilliseconds.ToString("F3"));
        NetPact.SetTruce("p0", "p2", true);
        check("Diplomacy cache: peace immediately ends the complete coalition war",
            !NetPact.CanFight("p0", "p2") && !NetPact.CanFight("p1", "p2"), "no stale hostility after a peace operation");
        NetPact.SetTruce("p0", "p2", false); NetPact.LeaveAlliance("p0");
        check("Diplomacy cache: leaving an alliance immediately restores independent relations",
            !NetPact.AreAllied("p0", "p1") && NetPact.CanFight("p0", "p2") && !NetPact.CanFight("p1", "p2"),
            "the former ally must not stay in the attacker's coalition");
        NetPact.Forget("p0");
        check("Diplomacy cache: forgetting a player clears its war and coalition",
            !NetPact.CanFight("p0", "p2") && !NetPact.AreAllied("p0", "p1"), "removed relation edges cannot stay queryable");
        NetPact.ImportPairs(new List<string> { "p1|p2" });
        NetPact.ImportAlliances(new List<string> { "p0|p1" }, null);
        check("Diplomacy cache: imported sidecar and roster relations take effect immediately",
            NetPact.CanFight("p0", "p2") && NetPact.AreAllied("p0", "p1"), "imports replace the old graph");
        NetPact.Reset();
        check("Diplomacy cache: a new room has no relations from the prior world",
            !NetPact.CanFight("p0", "p2") && !NetPact.AreAllied("p0", "p1"), "reset removes all effective hostility");
        NetPact.TryOfferAlliance("p0", "p1"); NetPact.TryAcceptAlliance("p1", "p0");
        check("Diplomacy cache: a newly accepted alliance immediately participates in defense",
            NetPact.AreAllied("p0", "p1") && !NetPact.CanFight("p0", "p1"), "acceptance invalidates a previously empty graph");
    }

    private static void BuildingSiegeFeedback(Action<string, bool, string> check)
    {
        Room();
        NetCoop.RegisterControlledStructure("visible-siege", "p1", 0f, 0f, null);
        NetWar.Tick(120f);
        string defender = NetWar.SiegeLine("p1"), attacker = NetWar.SiegeLine("p2");
        check("War feedback: the owner can see an ordinary building under occupation",
            defender.Contains("建筑") && defender.Contains("120/300") && defender.Contains("war-pact-2"), defender);
        check("War feedback: the attacker can see progress on an ordinary building",
            attacker.Contains("建筑") && attacker.Contains("120/300") && attacker.Contains("war-pact-1"), attacker);
        check("War feedback: an unrelated player does not see another pair's siege as their own",
            NetWar.SiegeLine("p3") == "", "third-party summary stays empty");
    }
}
