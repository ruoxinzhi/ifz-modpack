using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;

internal static class PlacementProtocolRegressionTests
{
    private static float Number(object value, string name)
    {
        FieldInfo field = value.GetType().GetField(name);
        return field == null ? float.NaN : (float)field.GetValue(value);
    }

    private static NetMessage Build(float rotation, float scale)
    {
        return new NetMessage(NetMsg.Command, new NetWriter().U16(321).U8(NetCmd.Build)
            .Text("wall-test").Text("wall").I32(1000).I32(2000).F32(rotation).F32(scale).Build());
    }

    private static bool Accepted(NetMessage result)
    {
        var reader = new NetReader(result.Payload); reader.U16(); return reader.Bool();
    }

    public static void Run(Action<string, bool, string> check)
    {
        FieldInfo bound = typeof(NetBuild).GetField("_bound", BindingFlags.Static | BindingFlags.NonPublic);
        object previousBound = bound.GetValue(null);
        try
        {
            NetCoop.Reset(); NetCoop.Arm(); NetCoop.Enter("p2");
            bound.SetValue(null, false);
            NetTreasury.Set("res_wood", 1000f); NetTreasury.Set("res_ammo", 1000f);
            var environment = new NetCmd.Env { Coop = new CoopEnv() };
            NetMessage order = NetCmd.EncBuild("wall-test", "wall", 1f, 2f, 321, 137f, 1.2f);
            var command = new NetReader(order.Payload);
            bool geometry = command.U16() == 321 && command.U8() == NetCmd.Build
                && command.Text() == "wall-test" && command.Text() == "wall"
                && command.I32() == NetFixed.FromMeters(1f) && command.I32() == NetFixed.FromMeters(2f)
                && Math.Abs(command.F32() - 137f) < 0.001f && Math.Abs(command.F32() - 1.2f) < 0.001f;
            check("Placement protocol: the build order retains the player's rotation and merged wall geometry",
                geometry, "the real command codec must retain geometry including valid merged segments above scale one");
            bool accepted = Accepted(NetCmd.Execute(order, environment));
            check("Placement protocol: an unready native build refuses the command without charging or queuing",
                !accepted && NetCoop.Jobs.Count == 0 && NetCoop.Balance("res_wood") == 1000f
                    && NetCoop.Balance("res_ammo") == 1000f,
                "a valid packet cannot authorize a shadow-only building when native construction is unavailable");

            int jobs = NetCoop.Jobs.Count; float wood = NetCoop.Balance("res_wood");
            bool refused = true;
            foreach (NetMessage invalid in new[] { Build(float.NaN, 1f), Build(float.PositiveInfinity, 1f),
                Build(90f, 0f), Build(90f, -1f), Build(90f, float.NaN), Build(90f, 1001f) })
                refused &= !Accepted(NetCmd.Execute(invalid, environment));
            check("Placement protocol: invalid geometry cannot spend resources or enqueue construction",
                refused && NetCoop.Jobs.Count == jobs && NetCoop.Balance("res_wood") == wood,
                "nonfinite angles and invalid wall lengths must fail before native creation or payment");

            var wall = new BuildingOp { Op = BuildingOp.OpCreate, Key = "wall-a", DraftId = "wall-test",
                X = 12f, Z = 18f, Rotation = 137f };
            FieldInfo scaleField = typeof(BuildingOp).GetField("ScaleX");
            if (scaleField != null) scaleField.SetValue(wall, 1.2f);
            var gate = new BuildingOp { Op = BuildingOp.OpCreate, Key = "gate-b", DraftId = "gate-test",
                X = 17f, Z = 19f, Rotation = 91f };
            List<BuildingOp> decoded = NetCmd.DecBuildings(NetCmd.EncBuildings(new List<BuildingOp>
                { wall, new BuildingOp { Op = BuildingOp.OpProgress, Key = "wall-a", Progress = 0.5f }, gate }).Payload);
            check("Placement protocol: a mixed building batch preserves every create's independent geometry",
                decoded.Count == 3 && decoded[1].Op == BuildingOp.OpProgress
                    && decoded[0].Rotation == 137f && Number(decoded[0], "ScaleX") == 1.2f
                    && decoded[2].Rotation == 91f && Number(decoded[2], "ScaleX") == 1f,
                "multiple creates and progress operations must stay aligned through the real wire codec");

            byte[] legacy = new NetWriter().U16(1).U8(BuildingOp.OpCreate).Text("legacy")
                .Text("wall-test").I32(100).I32(200).U16(400).Bool(false).Build();
            decoded = NetCmd.DecBuildings(legacy);
            check("Placement protocol: legacy building packets retain the original default orientation and scale",
                decoded.Count == 1 && decoded[0].Progress == 0.4f
                    && decoded[0].Rotation == 0f && Number(decoded[0], "ScaleX") == 1f,
                "packets without a geometry extension remain readable");

            bool badExtension = false;
            byte[] malicious = new NetWriter().U16(1).U8(BuildingOp.OpCreate).Text("invalid")
                .Text("wall-test").I32(0).I32(0).U16(0).Bool(false)
                .U16(1).Text("invalid").F32(float.NaN).F32(1f).Build();
            try { NetCmd.DecBuildings(malicious); } catch (Exception) { badExtension = true; }
            check("Placement protocol: malformed mirrored geometry is rejected before applying a building batch",
                badExtension, "a host packet with NaN geometry cannot poison the guest transform");
        }
        finally { NetCoop.Reset(); bound.SetValue(null, previousBound); }
    }
}
