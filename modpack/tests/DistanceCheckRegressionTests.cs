using System;
using IFZ.ModPack;
using UnityEngine;
using static IFZ.ModPack.DistanceCheckOptimization;

internal static class DistanceCheckRegressionTests
{
    public static void Run(Action<string, bool, string> check)
    {
        var game = new Guid("fb25902d-0a41-4387-a6de-431cdbdac50b");
        var unity = new Guid("d1993386-0053-4ca6-95aa-83f0db43ef43");
        check("3D distance requires known game and Unity modules",
            Supports(game, unity) && !Supports(game, Guid.Empty) && !Supports(Guid.Empty, unity),
            "unknown engines and games keep their own vector operations");

        var start = new Vector3(11f, -4f, 2f);
        var end = new Vector3(14f, 0f, 2f);
        check("3D distance includes altitude and the exact edge for either radius sign",
            InRange(start, end, 5f) && InRange(start, end, -5f) && !InRange(start, end, 4.9999995f)
            && InRange(start, start, 0f) && !InRange(start, new Vector3(11f, -4f, 3f), 0f),
            "3-4-5 triangle, adjacent smaller float, vertical and depth changes");

        // The native squared length rounds to 273.03515625. Reassociating the sum
        // gives 273.0351867675781 and incorrectly excludes the target.
        var point = new Vector3(-9.33036041f, -9.50224781f, -9.78196430f);
        check("3D distance preserves native float ordering at the visibility cutoff",
            InRange(point, Vector3.zero, 16.5237751f) && !InRange(point, Vector3.zero, 16.5237732f),
            "the native result at the boundary changes for double precision or y+z first");

        var inf = new Vector3(float.PositiveInfinity, 0f, 0f);
        check("3D distance preserves unordered and overflowing squared values",
            !InRange(start, end, float.NaN) && !InRange(inf, inf, float.PositiveInfinity)
            && InRange(start, inf, float.MaxValue) && !InRange(start, inf, 100f),
            "NaN comparisons fail, infinity <= infinity succeeds");
    }
}
