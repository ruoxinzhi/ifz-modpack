using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;
using ZenjectExtensions.Installers;

internal static class SceneFlagRegressionTests
{
    private static class Alternate
    {
        public static bool IsGameStarted;
        public static bool IsSceneSwitching;
    }

    public static void Run(Action<string, bool, string> check)
    {
        const BindingFlags hidden = BindingFlags.Static | BindingFlags.NonPublic;
        var field = typeof(ModPackRunner).GetField("_gameStartedField", hidden);
        object saved = field.GetValue(null);
        var types = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", hidden).GetValue(null);
        string gi = typeof(GameInitializer).FullName, sm = typeof(ScenesManager).FullName;
        Type originalGame = ReflectionUtil.FindType(gi), originalScenes = ReflectionUtil.FindType(sm);
        bool game = GameInitializer.IsGameStarted, switching = ScenesManager.IsSceneSwitching;
        try
        {
            lock (types) { types[gi] = typeof(GameInitializer); types[sm] = typeof(ScenesManager); }
            field.SetValue(null, null);
            for (int i = 0; i < 128; i++) Read(i);
            int correct = 0;
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 2048; i++) if (Read(i)) correct++;
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            check("Scene flags observe same-frame transitions without boxing after warmup",
                correct == 2048 && bytes == 0, "correct=" + correct + " bytes=" + bytes);

            GameInitializer.IsGameStarted = true;
            ScenesManager.IsSceneSwitching = false;
            Alternate.IsGameStarted = false;
            Alternate.IsSceneSwitching = true;
            field.SetValue(null, typeof(Alternate).GetField("IsGameStarted"));
            lock (types) types[sm] = typeof(Alternate);
            bool rebound = !ModPackRunner.GameStarted() && NetPatches.SceneSwitching();
            field.SetValue(null, null);
            lock (types) { types[gi] = null; types[sm] = null; }
            bool missing = ModPackRunner.GameStarted() && !NetPatches.SceneSwitching();
            GameInitializer.IsGameStarted = false;
            ScenesManager.IsSceneSwitching = true;
            lock (types) { types[gi] = typeof(GameInitializer); types[sm] = typeof(ScenesManager); }
            check("Scene flags rebind after replacement and recover from unavailable native types",
                rebound && missing && !ModPackRunner.GameStarted() && NetPatches.SceneSwitching(),
                "rebound=" + rebound + " missing=" + missing);
        }
        finally
        {
            field.SetValue(null, saved);
            lock (types) { types[gi] = originalGame; types[sm] = originalScenes; }
            GameInitializer.IsGameStarted = game;
            ScenesManager.IsSceneSwitching = switching;
        }
    }

    private static bool Read(int i)
    {
        bool started = (i & 1) == 0, switching = (i & 2) == 0;
        GameInitializer.IsGameStarted = started;
        ScenesManager.IsSceneSwitching = switching;
        return ModPackRunner.GameStarted() == started && NetPatches.SceneSwitching() == switching;
    }
}
