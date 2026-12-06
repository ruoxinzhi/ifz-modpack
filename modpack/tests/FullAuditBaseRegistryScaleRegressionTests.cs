using System;
using System.Collections.Generic;
using System.Diagnostics;
using IFZ.ModPack;

internal static class FullAuditBaseRegistryScaleRegressionTests
{
    private sealed class Structure
    {
        public string Id;
        public string GetId() { return Id; }
    }

    internal static void Run(Action<string, bool, string> check)
    {
        List<NetBases.SaveData> saved = NetBases.Export();
        Dictionary<string, string> owned = NetCoop.ExportStructureOwners();
        try
        {
            // These are supported historical identities, independent of the eight live seats.
            var worlds = new[] { Records(500), Records(5000) };
            var misses = new Structure[4097];
            for (int i = 0; i < misses.Length; i++) misses[i] = new Structure { Id = "city-unclaimed-" + i };
            NetCoop.ImportStructureOwners(new Dictionary<string, string>());
            long small = Measure(worlds[0], misses), large = Measure(worlds[1], misses);
            check("Base registry scale: city ownership lookups do not multiply by historical headquarters",
                large < Math.Max(small * 4, Stopwatch.Frequency / 20),
                "4097 city lookups x 8; 500HQ ms=" + Ms(small) + "; 5000HQ ms=" + Ms(large));

            var native = new Structure { Id = "registry-live" };
            NetBases.Reset();
            NetBases.Base first = NetBases.Register(native.Id, "p1", 1f, 2f, native);
            NetBases.Base refreshed = NetBases.Register(native.Id, "p1", 3f, 4f, native);
            check("Base registry: refreshing a key preserves native identity and ownership",
                ReferenceEquals(first, refreshed) && ReferenceEquals(NetBases.Find(native.Id), first)
                    && NetCoop.OwnerOfStructure(native) == "p1" && first.X == 3f && NetBases.Count == 1, "");
            check("Base registry: another owner cannot overwrite the standing key",
                NetBases.Register(native.Id, "p2", 0f, 0f, new object()) == null
                    && ReferenceEquals(NetBases.Find(native.Id), first) && first.Owner == "p1", "");
            NetBases.Register("registry-replacement", "p1", 5f, 6f, new object());
            check("Base registry: moving headquarters preserves its old record and retires it",
                ReferenceEquals(NetBases.Find(native.Id), first) && !first.Alive && first.FallenDay == -1
                    && NetBases.Of("p1").Key == "registry-replacement", "");
            NetBases.Fallen("registry-replacement", 17);
            check("Base registry: fallen history stays addressable until an actual world reset",
                NetBases.Find("registry-replacement").FallenDay == 17 && NetBases.Find(null) == null, "");
            NetBases.Import(new List<NetBases.SaveData>
            {
                new NetBases.SaveData { Key = "restored-old", Owner = "p2", Alive = true },
                new NetBases.SaveData { Key = "restored-new", Owner = "p2", Alive = true },
                new NetBases.SaveData { Key = "restored-new", Owner = "p3", Alive = true },
                new NetBases.SaveData { Key = "restored-new", Owner = "p2", Alive = false, FallenDay = 8 },
                new NetBases.SaveData { Key = "restored-third", Owner = "p2", Alive = true },
                new NetBases.SaveData { Key = "restored-fourth", Owner = "p4", Alive = false, FallenDay = 9 },
            });
            check("Base registry import: duplicate/conflicting keys and retired headquarters preserve original restoration order",
                NetBases.Count == 4 && NetBases.Find(native.Id) == null
                    && !NetBases.Find("restored-old").Alive && NetBases.Find("restored-old").FallenDay == -1
                    && NetBases.Find("restored-new").Owner == "p2" && !NetBases.Find("restored-new").Alive
                    && NetBases.Find("restored-new").FallenDay == 8 && NetBases.Of("p2").Key == "restored-third"
                    && NetBases.Find("restored-fourth").FallenDay == 9, "");
            NetBases.Reset();
            check("Base registry reset: no prior room identity or owner lookup survives",
                NetBases.Find("restored-third") == null && NetBases.Count == 0 && NetBases.Of("p2") == null, "");
        }
        finally { NetBases.Import(saved); NetCoop.ImportStructureOwners(owned); }
    }

    private static List<NetBases.SaveData> Records(int count)
    {
        var records = new List<NetBases.SaveData>(count);
        for (int i = 0; i < count; i++)
            records.Add(new NetBases.SaveData { Key = "history-hq-" + i, Owner = "p" + i, Alive = i < 8, FallenDay = i < 8 ? -1 : 2 });
        return records;
    }
    private static long Measure(List<NetBases.SaveData> records, Structure[] misses)
    {
        NetBases.Import(records);
        foreach (Structure body in misses) NetCoop.OwnerOfStructure(body);
        long best = long.MaxValue;
        for (int sample = 0; sample < 3; sample++)
        {
            long start = Stopwatch.GetTimestamp();
            for (int pass = 0; pass < 8; pass++) foreach (Structure body in misses)
                if (NetCoop.OwnerOfStructure(body) != null) throw new InvalidOperationException("unclaimed city acquired an owner");
            best = Math.Min(best, Stopwatch.GetTimestamp() - start);
        }
        return best;
    }
    private static string Ms(long ticks)
    { return (1000d * ticks / Stopwatch.Frequency).ToString("F3", System.Globalization.CultureInfo.InvariantCulture); }
}
