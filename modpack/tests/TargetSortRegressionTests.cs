using System;
using System.Collections.Generic;
using Gameplay.Units.Interfaces;
using IFZ.ModPack;
using UnityEngine;

public static class TargetSortRegressionTests
{
    private sealed class Candidate : IGroup
    {
        internal int Cost;
    }

    private sealed class Foreign : IGroup { }
    private static readonly Func<IGroup, Vector3, int> Key = (g, _) => g is Candidate c ? c.Cost : -1;

    public static void Run(Action<string, bool, string> check)
    {
        var storage = TargetSortOptimization.BindStorage();
        var random = new System.Random(157830);
        int cases = 0;
        foreach (int n in new[] { 32, 33, 39, 60, 64, 128, 257, 512, 2048 })
        {
            for (int trial = 0; trial < 24; trial++)
            {
                var groups = new List<IGroup>(n + 3);
                for (int i = 0; i < n; i++)
                {
                    groups.Add(i > 0 && i % 7 == 0 ? groups[i - 1]
                        : new Candidate { Cost = random.Next(1 + trial % 5) });
                }
                var expected = new List<IGroup>(groups);
                expected.Sort((a, b) => ((Candidate)a).Cost.CompareTo(((Candidate)b).Cost));
                var before = storage(groups);
                var enumerator = groups.GetEnumerator();
                if (!TargetSortOptimization.TryRank(groups, default(Vector3), Key, storage)
                    || !ReferenceEquals(before, storage(groups)) || !Same(expected, groups)) continue;
                try { enumerator.MoveNext(); }
                catch (InvalidOperationException) { cases++; }
            }
        }
        check("Target sorting keeps native tie order, duplicate identities, storage and enumerator invalidation",
            cases == 216, "matched=" + cases + "/216");

        var list = new List<IGroup>();
        for (int i = 0; i < 2049; i++) list.Add(new Candidate { Cost = 2050 - i });
        bool bounded = Declined(list.GetRange(0, 31), storage) && Declined(list, storage);
        list = list.GetRange(0, 64);
        var last = list[63];
        list[63] = null;
        bool missing = Declined(list, storage);
        list[63] = new Foreign();
        bool foreign = Declined(list, storage);
        list[63] = new Candidate { Cost = int.MinValue };
        bool overflow = Declined(list, storage);
        list[63] = last;
        bool retry = TargetSortOptimization.TryRank(list, default(Vector3), Key, storage) && ReferenceEquals(list[0], last);
        check("Target sorting leaves unsupported batches untouched, then sorts fresh data",
            bounded && missing && foreign && overflow && retry, "bounds=" + bounded + " null=" + missing
            + " foreign=" + foreign + " overflow=" + overflow + " retry=" + retry);

        var game = new Guid("fb25902d-0a41-4387-a6de-431cdbdac50b");
        var astar = new Guid("e8d6f1e5-43ad-48bb-a487-0536c59771b1");
        var legacy = new Guid("3069e76f-bad7-4bd7-b6af-5e0bf6cb2b1b");
        var mono = new Guid("321eb2db-7c6d-43ea-8fc3-9b54eaca3452");
        var unity = new Guid("d1993386-0053-4ca6-95aa-83f0db43ef43");
        bool supported = TargetSortOptimization.Supports(game, astar, mono, unity);
        bool mismatch = TargetSortOptimization.Supports(game, legacy, mono, unity)
            || TargetSortOptimization.Supports(Guid.Empty, astar, mono, unity)
            || TargetSortOptimization.Supports(game, astar, Guid.Empty, unity)
            || TargetSortOptimization.Supports(game, astar, mono, Guid.Empty);
        check("Target sorting is restricted to compatible game, pathfinding, Unity and Mono builds",
            supported && !mismatch, "current=" + supported + " mismatched=" + mismatch);
    }

    private static bool Declined(List<IGroup> groups, Func<List<IGroup>, IGroup[]> storage)
    {
        var before = new List<IGroup>(groups);
        var observer = groups.GetEnumerator();
        return !TargetSortOptimization.TryRank(groups, default(Vector3), Key, storage)
            && Same(before, groups) && observer.MoveNext() && ReferenceEquals(observer.Current, before[0]);
    }

    private static bool Same(List<IGroup> a, List<IGroup> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++) if (!ReferenceEquals(a[i], b[i])) return false;
        return true;
    }
}
