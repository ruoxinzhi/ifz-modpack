using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using IFZ.ModPack;

internal static class FullAuditDistrictUiScaleRegressionTests
{
    private static readonly List<NetBases.Base> Bases = (List<NetBases.Base>)typeof(NetBases)
        .GetField("Bases", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);

    private sealed class Sample
    {
        internal long Ticks, Bytes;
        internal int Characters;
        public override string ToString()
        { return "ms=" + (Ticks * 1000d / Stopwatch.Frequency).ToString("F3", CultureInfo.InvariantCulture)
            + " bytes=" + Bytes + " chars=" + Characters; }
    }

    internal static void Run(Action<string, bool, string> check)
    {
        List<NetPeer> peers = NetPeerRegistry.Peers.ToList();
        var bases = new List<NetBases.Base>(Bases);
        var state = new Dictionary<FieldInfo, object>();
        foreach (string name in new[] { "_clock", "_nextSlot" })
        {
            FieldInfo field = typeof(NetPeerRegistry).GetField(name, BindingFlags.Static | BindingFlags.NonPublic);
            state[field] = field.GetValue(null);
        }
        FieldInfo dirty = typeof(NetCoop).GetField("_worldDirty", BindingFlags.Static | BindingFlags.NonPublic);
        state[dirty] = dirty.GetValue(null);
        try
        {
            CheckScale(check);
            CheckFreshNames(check);
            CheckTradeHint(check);
            CheckAdmission(check);
        }
        finally
        {
            NetPeerRegistry.ApplyRoster(peers);
            Bases.Clear(); Bases.AddRange(bases);
            foreach (var item in state) item.Key.SetValue(null, item.Value);
        }
    }

    private static void Populate(int count)
    {
        var peers = new List<NetPeer>(count);
        Bases.Clear();
        for (int i = 0; i < count; i++)
        {
            peers.Add(new NetPeer { Owner = "p" + i, Name = "Colony" + i.ToString("D5"),
                Active = i == 0 || i >= count - 7, Key = "district-ui-" + i });
            Bases.Add(new NetBases.Base { Key = "district-hq-" + i, Owner = "p" + i,
                X = i == 0 ? 0 : 25, Z = 0 });
        }
        NetPeerRegistry.ApplyRoster(peers);
    }

    private static NetView.TacticalBoard Board()
    { return NetView.BuildBoard(null, true, 0, 0, true, 1, 10, Bases, "", "p0"); }

    private static Sample Measure(Func<string> render)
    {
        render();
        var samples = new List<Sample>();
        for (int trial = 0; trial < 3; trial++)
        {
            long bytes = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
            string value = "";
            for (int refresh = 0; refresh < 4; refresh++) value = render();
            samples.Add(new Sample { Ticks = Stopwatch.GetTimestamp() - start,
                Bytes = GC.GetAllocatedBytesForCurrentThread() - bytes, Characters = value.Length });
        }
        return samples.OrderBy(sample => sample.Ticks).ElementAt(1);
    }

    private static void CheckScale(Action<string, bool, string> check)
    {
        Populate(500); Board(); NetRegions.TradeHintLine("p0");
        Sample smallBoard = Measure(() => Board().ToString());
        Sample smallTrade = Measure(() => NetRegions.TradeHintLine("p0"));
        Populate(5000);
        Sample largeBoard = Measure(() => Board().ToString());
        Sample largeTrade = Measure(() => NetRegions.TradeHintLine("p0"));
        check("Full audit district UI: four refreshes scale below quadratic across 500 and 5000 historical headquarters",
            largeBoard.Ticks < smallBoard.Ticks * 25, "median of three; 500: " + smallBoard + "; 5000: " + largeBoard);
        check("Full audit district UI: full board allocation stays linear with retained history",
            largeBoard.Bytes < smallBoard.Bytes * 15 && largeBoard.Bytes < 32L * 1024 * 1024,
            "four refreshes; 500: " + smallBoard + "; 5000: " + largeBoard);
        check("Full audit district UI: the adjacent trade hint scales below quadratic across historical headquarters",
            largeTrade.Ticks < smallTrade.Ticks * 25, "median of three, four hints; 500: " + smallTrade + "; 5000: " + largeTrade);
        NetView.TacticalBoard board = Board();
        check("Full audit district UI: all 5000 historical headquarters retain their district details with eight online seats",
            NetPeerRegistry.Count == 5000 && NetPeerRegistry.ActiveCount == 8
                && board.Summary.Contains("图内 5000 ") && board.Footer.Count(c => c == '=') == 5000
                && board.Footer.Contains("Colony00000=油料区") && board.Footer.Contains("Colony04999=农业区"),
            "the local HQ is painted once and no offline district is hidden");
    }

    private static void CheckFreshNames(Action<string, bool, string> check)
    {
        NetPeerRegistry.Of("p4999").Name = " <b>A</b>\nB ";
        string footer = Board().Footer;
        check("Full audit district UI: a mutable offline display name appears on the next render with rich text escaped",
            footer.Contains("＜b＞A＜/b＞ B=农业区") && !footer.Contains("Colony04999")
                && NetPeerRegistry.NameOf("p4999") == "＜b＞A＜/b＞ B",
            "offline owners and current name sanitization remain visible without a roster revision");
        NetPeerRegistry.Of("p4999").Name = "";
        Bases.Add(new NetBases.Base { Owner = "unregistered", X = 25, Z = 0 });
        Bases.Add(new NetBases.Base { Owner = null, X = 25, Z = 0 });
        Bases.Add(new NetBases.Base { Owner = "fallen", X = 25, Z = 0, Alive = false });
        Bases.Add(new NetBases.Base { Owner = "invalid", X = float.NaN, Z = 0 });
        footer = Board().Footer;
        check("Full audit district UI: missing names and unknown owners retain fallbacks while invalid or fallen headquarters stay excluded",
            footer.Contains("p4999=农业区") && footer.Contains("unregistered=农业区")
                && footer.Contains("?=农业区") && !footer.Contains("fallen=") && !footer.Contains("invalid="),
            "only valid standing headquarters contribute district details");
        NetPeerRegistry.ApplyRoster(new List<NetPeer> { new NetPeer { Owner = "p0", Name = "Other room", Active = true } });
        footer = Board().Footer;
        check("Full audit district UI: roster replacement cannot reuse a name from the previous room",
            footer.Contains("Other room=油料区") && footer.Contains("p1=农业区") && !footer.Contains("Colony00001"),
            "same owner identifiers can acquire different names in a new room");
        NetPeerRegistry.Reset();
        check("Full audit district UI: registry reset removes all previous room display names",
            Board().Footer.Contains("p0=油料区") && !Board().Footer.Contains("Other room"),
            "no display-name cache survives the room table");
    }

    private static void CheckTradeHint(Action<string, bool, string> check)
    {
        Populate(5000);
        List<string> owners = NetRegions.SeatsIn(NetRegions.Districts[0]);
        string hint = NetRegions.TradeHintLine("p0");
        check("Full audit district UI: the full district membership and first three trade names keep their original order",
            owners.Count == 4999 && owners[0] == "p1" && owners[4998] == "p4999"
                && hint.EndsWith("Colony00001、Colony00002、Colony00003", StringComparison.Ordinal),
            "offline partner colonies remain eligible; hint=" + hint);
        Bases.Add(new NetBases.Base { Owner = "p2", X = 25, Z = 0 });
        check("Full audit district UI: repeated membership does not duplicate a partner identity",
            NetRegions.SeatsIn(NetRegions.Districts[0]).Count == 4999, "first appearance determines membership order");
        Bases[1].X = 0; NetPeerRegistry.Of("p2").Name = "Renamed partner";
        hint = NetRegions.TradeHintLine("p0");
        check("Full audit district UI: moving headquarters and renaming an offline partner refresh the trade hint immediately",
            hint.EndsWith("Renamed partner、Colony00003、Colony00004", StringComparison.Ordinal), "hint=" + hint);
    }

    private static void CheckAdmission(Action<string, bool, string> check)
    {
        NetPeerRegistry.Reset(); Bases.Clear();
        NetPeerRegistry.StartHost("Host", "host-key");
        for (int i = 1; i < 8; i++) NetPeerRegistry.Join("Guest" + i, "key-" + i);
        bool capped = NetPeerRegistry.Join("Ninth", "ninth-key") == null;
        NetPeerRegistry.Leave("p1");
        Bases.Add(new NetBases.Base { Owner = "p1", X = 25, Z = 0 });
        bool offlineVisible = Board().Footer.Contains("Guest1=农业区");
        NetPeer rejoined = NetPeerRegistry.Join("Returned guest", "key-1");
        check("Full audit district UI: leaving and rejoining preserve the historical identity and current display name under the eight-player cap",
            capped && offlineVisible && rejoined != null && rejoined.Owner == "p1"
                && NetPeerRegistry.Count == 8 && NetPeerRegistry.ActiveCount == 8
                && Board().Footer.Contains("Returned guest=农业区"),
            "no admission or stable-owner behavior changes");
    }
}
