using System;
using System.Collections.Generic;
using IFZ.ModPack;
using UnityEngine;

#if IFZ_OFFLINE_HARNESS
namespace cakeslice
{
    public abstract class Outline
    {
        public abstract IReadOnlyList<Renderer> Renderers { get; }
    }
}

namespace Cameras
{
    public class StructureOutline : cakeslice.Outline
    {
        internal readonly List<Renderer> Items = new List<Renderer> { null };
        public override IReadOnlyList<Renderer> Renderers => Items;
    }
}

public class BuildingOutline : Cameras.StructureOutline
{
    internal Renderer Visible;
    internal int Reads;
    public override IReadOnlyList<Renderer> Renderers
    {
        get { Reads++; Items[0] = Visible; return Items; }
    }
}

public static class OutlinePassRegressionTests
{
    private sealed class OtherOutline : BuildingOutline
    {
        public override IReadOnlyList<Renderer> Renderers
        {
            get { Reads++; return new[] { new Renderer() }; }
        }
    }

    public static void Run(Action<string, bool, string> check)
    {
        var first = new Renderer();
        var next = new Renderer();
        var building = new BuildingOutline { Visible = first };
        building.Items.Add(null);
        building.Items.Add(new Renderer());
        var pass = building.Renderers;
        var iterator = building.Items.GetEnumerator();
        var repeat = OutlinePassOptimization.Repeat(building, pass);
        bool invalidated = false;
        try { iterator.MoveNext(); }
        catch (InvalidOperationException) { invalidated = true; }
        building.Items.RemoveAt(1);
        var afterRemoval = OutlinePassOptimization.Repeat(building, pass);
        check("Outline pass preserves list identity, element writes and live prop removals",
            invalidated && ReferenceEquals(repeat, pass) && ReferenceEquals(afterRemoval, pass)
            && afterRemoval.Count == 2 && ReferenceEquals(afterRemoval[0], first) && building.Reads == 1,
            "reads=" + building.Reads + " count=" + afterRemoval.Count + " invalidated=" + invalidated);

        building.Visible = next;
        var fresh = OutlinePassOptimization.Repeat(building, building.Renderers);
        check("Outline pass observes a changed visible LOD on the next traversal",
            ReferenceEquals(fresh[0], next) && building.Reads == 2, "reads=" + building.Reads);

        var plain = new Cameras.StructureOutline();
        var ordinary = plain.Renderers;
        var stable = plain.Items.GetEnumerator();
        check("Ordinary structure outlines retain the live renderer list without spurious writes",
            ReferenceEquals(ordinary, OutlinePassOptimization.Repeat(plain, ordinary)) && stable.MoveNext(),
            "count=" + ordinary.Count);

        var other = new OtherOutline();
        var original = other.Renderers;
        var reread = OutlinePassOptimization.Repeat(other, original);
        check("Custom outlines keep every virtual getter call and its result",
            other.Reads == 2 && !ReferenceEquals(original[0], reread[0]), "reads=" + other.Reads);
    }
}
#endif
