using System;
using System.Collections.Generic;
using IFZ.ModPack;

public static class MeshBatchRegressionTests
{
    private class Animator
    {
        internal readonly int Id;
        internal bool FailHash;
        internal Animator(int id) { Id = id; }
        public override int GetHashCode()
        {
            if (FailHash) throw new InvalidOperationException("test hash failure");
            return Id % 11;
        }
        public override bool Equals(object other) { return other is Animator a && a.Id == Id; }
    }

    private sealed class Foreign : Animator { internal Foreign(int id) : base(id) { } }

    public static void Run(Action<string, bool, string> check)
    {
        var random = new Random(1419);
        int passed = 0;
        for (int trial = 0; trial < 240; trial++)
        {
            int n = random.Next(128, 570), m = random.Next(4, 180);
            var active = new List<Animator>(n);
            var pending = new List<Animator>(m);
            for (int i = 0; i < n; i++) active.Add(new Animator(random.Next(n / 2)));
            for (int i = 0; i < m; i++)
            {
                Animator candidate = active[random.Next(n)];
                pending.Add(i % 5 == 1 ? new Animator(candidate.Id) : i % 7 == 1 ? new Animator(n + i) : candidate);
            }
            if (Equivalent(active, pending)) passed++;
        }
        check("Mesh batches preserve first-match removal and survivor identities under duplicates, missing entries and hash collisions",
              passed == 240, "passed=" + passed + "/240");

        var list = new List<Animator>();
        for (int i = 0; i < 512; i++) list.Add(new Animator(i));
        var burst = list.GetRange(400, 99);
        list.AddRange(burst); // Re-enabled before UpdateTick: only the first instance must be removed.
        bool block = Equivalent(list, burst);
        bool full = Equivalent(list, new List<Animator>(list));
        check("Mesh batches preserve same-tick reactivation, contiguous runs and complete unload", block && full,
              "block=" + block + " full=" + full);

        var survivors = new List<Animator>(list);
        var tooSmall = list.GetRange(0, 1);
        bool native = Declined(list, tooSmall) && Declined(list, list);
        burst[7] = null;
        bool nullRequest = Declined(list, burst);
        burst[7] = list[407];
        list[450] = new Foreign(450);
        bool unknown = Declined(list, burst);
        list[450] = survivors[450];
        list[446].FailHash = true;
        bool error = Declined(list, burst);
        list[446].FailHash = false;
        bool retry = Equivalent(list, burst);
        check("Mesh batches leave both lists untouched on fallback and clear scratch state before reuse",
              native && nullRequest && unknown && error && retry,
              "native=" + native + " null=" + nullRequest + " foreign=" + unknown + " error=" + error + " retry=" + retry);
    }

    private static bool Equivalent(List<Animator> source, List<Animator> requests)
    {
        var expected = new List<Animator>(source);
        var actual = new List<Animator>(source);
        var inputs = new List<Animator>(requests);
        foreach (var item in requests) expected.Remove(item);
        return MeshBatchOptimization.TryBatch<Animator, Animator>(actual, inputs)
            && Same(expected, actual) && Same(requests, inputs);
    }

    private static bool Declined(List<Animator> source, List<Animator> requests)
    {
        var expected = new List<Animator>(source);
        var inputs = new List<Animator>(requests);
        return !MeshBatchOptimization.TryBatch<Animator, Animator>(source, requests)
            && Same(expected, source) && Same(requests, inputs);
    }

    private static bool Same(List<Animator> a, List<Animator> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++) if (!ReferenceEquals(a[i], b[i])) return false;
        return true;
    }
}
