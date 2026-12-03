using System;
using System.IO;
using IFZ.ModPack;

internal static class ObjectivePersistenceRegressionTests
{
    public static void Run(Action<string, bool, string> check)
    {
        string directory = Path.Combine(Path.GetTempPath(), "ifz-objective-save-" + Guid.NewGuid().ToString("N"));
        Action<NetObjective.State> complete = NetObjective.OnComplete;
        Action<string, float> contribute = NetObjective.OnContribute;
        try
        {
            NetCoop.ResetSaveState(); NetCoop.Arm();
            NetObjective.OnComplete = null; NetObjective.OnContribute = null;
            NetCoop.Enter("p2"); NetTreasury.Set("res_food_rations", 100f);
            NetObjective.Begin(100, 2, 0); NetObjective.Tick(100, 2);
            string refusal = NetObjective.Contribute("p2", 25f);
            string snapshot = NetCoop.CaptureSaveSnapshot();
            NetObjective.Contribute("p2", 10f);
            NetCoop.WriteSaveSnapshot(directory, snapshot);
            NetCoop.ResetSaveState(); NetObjective.Reset(); NetCoop.Load(directory);
            NetObjective.State restored = NetObjective.Current;
            check("Shared objective save: the frozen contribution and the matching purse restore together",
                refusal == null && restored != null && restored.Id == 0
                    && restored.Resource == "res_food_rations" && restored.Goal == 80f
                    && restored.Pool == 25f && restored.StartHour == 100 && restored.EndHour == 172
                    && !restored.Done && Math.Abs(NetCoop.Holdings("p2", "res_food_rations") - 75f) < 0.001f,
                "supplies already donated must retain their saved progress, without saving a later donation");

            int rolls = NetObjective.Tick(173, 2);
            int repeated = NetObjective.Tick(173, 2);
            check("Shared objective save: an expired loaded order rolls once from the restored order",
                rolls == 1 && repeated == 0 && NetObjective.Current != null
                    && NetObjective.Current.Id == 1 && NetObjective.Current.StartHour == 173
                    && NetObjective.Current.Pool == 0f,
                "loading after a deadline must advance the saved cycle once, without restarting order zero");

            NetObjective.Reset(); NetObjective.Begin(300, 1, 0); NetObjective.Tick(300, 1);
            refusal = NetObjective.Contribute("p2", 40f);
            NetCoop.WriteSaveSnapshot(directory, NetCoop.CaptureSaveSnapshot());
            NetCoop.ResetSaveState(); NetObjective.Reset(); NetCoop.Load(directory);
            int notices = 0; NetObjective.OnComplete = delegate { notices++; };
            NetObjective.Tick(301, 1);
            check("Shared objective save: completed orders retain their count without paying or notifying twice",
                refusal == null && NetObjective.Completed == 1 && NetObjective.Current != null
                    && NetObjective.Current.Done && NetObjective.Contribute("p2", 1f) != null && notices == 0,
                "completed progress feeds the cooperative ending and cannot be lost or claimed again on reload");

            NetCoop.ResetSaveState();
            string legacy = NetCoop.CaptureSaveSnapshot();
            NetObjective.Begin(500, 8, 3);
            NetCoop.WriteSaveSnapshot(directory, legacy); NetCoop.Load(directory);
            check("Shared objective save: loading a save without an order clears the previous world's order",
                NetObjective.Current == null && NetObjective.Completed == 0,
                "an absent saved objective represents no objective, rather than permission to retain another save's progress");
        }
        finally
        {
            NetCoop.ResetSaveState(); NetObjective.Reset();
            NetObjective.OnComplete = complete; NetObjective.OnContribute = contribute;
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }
}
