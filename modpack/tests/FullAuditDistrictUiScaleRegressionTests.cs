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

    private static List<string> DistrictOwners()
    { return NetRegions.SeatsIn(NetRegions.Districts[0]); }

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
        Populate(500); DistrictOwners(); NetRegions.TradeHintLine("p0");
        Sample smallDistricts = Measure(() => DistrictOwners().Count.ToString(CultureInfo.InvariantCulture));
        Sample smallTrade = Measure(() => NetRegions.TradeHintLine("p0"));
        Populate(5000);
        Sample largeDistricts = Measure(() => DistrictOwners().Count.ToString(CultureInfo.InvariantCulture));
        Sample largeTrade = Measure(() => NetRegions.TradeHintLine("p0"));
        // The UI requests only three partners. Keep its latency guard on that production
        // path; the full membership API is checked for correctness and allocation below.
        check("Full audit district UI: district membership allocation stays linear with retained history",
            largeDistricts.Bytes < smallDistricts.Bytes * 15 && largeDistricts.Bytes < 32L * 1024 * 1024,
            "four refreshes; 500: " + smallDistricts + "; 5000: " + largeDistricts);
        check("Full audit district UI: the adjacent trade hint scales below quadratic across historical headquarters",
            largeTrade.Ticks < smallTrade.Ticks * 25, "median of three, four hints; 500: " + smallTrade + "; 5000: " + largeTrade);
        check("Full audit district UI: a three-name trade hint keeps allocation bounded as retained history grows",
            largeTrade.Bytes < 16L * 1024 && largeTrade.Bytes <= smallTrade.Bytes * 1.5,
            "four hints; 500: " + smallTrade + "; 5000: " + largeTrade);
        List<string> owners = DistrictOwners();
        check("Full audit district UI: all 5000 historical headquarters retain their economic profiles with eight online seats",
            NetPeerRegistry.Count == 5000 && NetPeerRegistry.ActiveCount == 8
                && owners.Count == 4999 && owners[0] == "p1" && owners[4998] == "p4999"
                && NetRegions.Line("p0").Contains("油料区") && NetRegions.Line("p4999").Contains("农业区"),
            "the native player details and trade hint consume the same retained economic profiles");
        List<string> independent = DistrictOwners(); owners.Clear();
        check("Full audit district UI: full membership queries return independent snapshots",
            independent.Count == 4999 && DistrictOwners().Count == 4999,
            "a caller changing its result cannot corrupt another query or future membership");
    }

    private static void CheckFreshNames(Action<string, bool, string> check)
    {
        NetPeerRegistry.Of("p1").Name = " <b>A</b>\nB ";
        string hint = NetRegions.TradeHintLine("p0");
        check("Full audit district UI: a mutable offline display name appears on the next render with rich text escaped",
            hint.Contains("＜b＞A＜/b＞ B") && !hint.Contains("Colony00001")
                && NetPeerRegistry.NameOf("p1") == "＜b＞A＜/b＞ B",
            "offline owners and current name sanitization remain visible without a roster revision");
        NetPeerRegistry.Of("p1").Name = "";
        Bases.Insert(2, new NetBases.Base { Owner = "unregistered", X = 25, Z = 0 });
        Bases.Add(new NetBases.Base { Owner = "fallen", X = 25, Z = 0, Alive = false });
        hint = NetRegions.TradeHintLine("p0");
        check("Full audit district UI: missing names and unknown historical owners retain fallbacks while fallen headquarters stay excluded",
            hint.Contains("p1、unregistered、Colony00002") && !DistrictOwners().Contains("fallen"),
            "only standing headquarters contribute economic membership");
        NetPeerRegistry.ApplyRoster(new List<NetPeer> { new NetPeer { Owner = "p0", Name = "Other room", Active = true } });
        check("Full audit district UI: roster replacement cannot reuse a name from the previous room",
            NetPeerRegistry.NameOf("p0") == "Other room" && NetRegions.TradeHintLine("p0").Contains("p1、unregistered、p2")
                && !NetRegions.TradeHintLine("p0").Contains("Colony00002"),
            "same owner identifiers can acquire different names in a new room");
        NetPeerRegistry.Reset();
        check("Full audit district UI: registry reset removes all previous room display names",
            NetPeerRegistry.NameOf("p0") == "p0" && !NetRegions.TradeHintLine("p0").Contains("Other room"),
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
            "retained colony economic profiles remain inspectable; hint=" + hint);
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
        Bases.Add(new NetBases.Base { Owner = "p0", X = 0, Z = 0 });
        Bases.Add(new NetBases.Base { Owner = "p1", X = 25, Z = 0 });
        bool offlineVisible = NetRegions.TradeHintLine("p0").Contains("Guest1");
        NetPeer rejoined = NetPeerRegistry.Join("Returned guest", "key-1");
        check("Full audit district UI: leaving and rejoining preserve the historical identity and current display name under the eight-player cap",
            capped && offlineVisible && rejoined != null && rejoined.Owner == "p1"
                && NetPeerRegistry.Count == 8 && NetPeerRegistry.ActiveCount == 8
                && NetRegions.TradeHintLine("p0").Contains("Returned guest"),
            "no admission or stable-owner behavior changes");
    }
}
