using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Gameplay.Units.Characters;
using IFZ.ModPack;

public static class PerformanceCadenceRegressionTests
{
    private const BindingFlags Public = BindingFlags.Public | BindingFlags.Static;

    public static void Run(Action<string, bool, string> check)
    {
        int oldFrame = UnityEngine.Time.frameCount;
        float oldDelta = UnityEngine.Time.unscaledDeltaTime;
        int oldSlots = UpdateFrameProvider.MaxFrames;
        float oldNow = Controllers.Time.TimeController.GameplayTime;
        try
        {
            FirstCall(check);
            NativeSlots(check, 4, 1);
            NativeSlots(check, 3, 2);
            NativeSlots(check, 3, 4);
            DenseCalls(check);
            FrameRewind(check);
            BudgetRecovery(check);
            LargeIntervals(check);
            WorldReset(check);
            WeakReferences(check);
            StaticCadence(check);
        }
        finally
        {
            PerformanceHooks.RemoveAll();
            UpdateFrameProvider.MaxFrames = oldSlots;
            UnityEngine.Time.frameCount = oldFrame;
            UnityEngine.Time.unscaledDeltaTime = oldDelta;
            Controllers.Time.TimeController.GameplayTime = oldNow;
        }
    }

    private static MethodInfo Configure(int interval, int scale, bool staticTarget = false)
    {
        Type type = staticTarget ? typeof(StaticTarget) : typeof(NativeSlotTarget);
        PerformanceHooks.Apply(new PerformanceSection
        {
            Enabled = true, LegacyTuning = true, AdaptiveFrameBudget = true, MinRepathIntervalGts = 1f,
            FrameSkips = new List<FrameSkipRule>
            {
                new FrameSkipRule { Type = type.FullName, Method = "CustomUpdate",
                    Interval = interval, Priority = 2 },
            },
        });
        FrameBudget.ForceScale(scale);
        return type.GetMethod("CustomUpdate", BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static);
    }

    private static bool Prefix(MethodInfo method, object instance)
    {
        MethodInfo prefix = typeof(PerformanceHooks).GetMethod("FrameSkipPrefix", Public);
        object[] args = prefix.GetParameters().Length == 1
            ? new object[] { method } : new object[] { method, instance };
        return (bool)prefix.Invoke(null, args);
    }

    private static void FirstCall(Action<string, bool, string> check)
    {
        MethodInfo method = Configure(10, 1);
        UnityEngine.Time.frameCount = 37;
        NativeSlotTarget first = new NativeSlotTarget(), second = new NativeSlotTarget();
        bool a = Prefix(method, first), b = Prefix(method, second);
        check("Performance cadence: every instance runs immediately on its first native call",
            a && b, "first=" + a + " second=" + b + " frame=37 interval=10");
    }

    private static void NativeSlots(Action<string, bool, string> check, int interval, int scale)
    {
        MethodInfo method = Configure(interval, scale);
        UpdateFrameProvider.MaxFrames = 20;
        Character[] residents = new Character[20];
        NativeSlotTarget[] targets = new NativeSlotTarget[20];
        bool allFirstCalls = true;
        for (int i = 0; i < residents.Length; i++)
        {
            residents[i] = new Character("Player") { CachedUpdateSlot = i };
            targets[i] = new NativeSlotTarget();
        }
        for (int frame = 1; frame <= 200; frame++)
        {
            UnityEngine.Time.frameCount = frame;
            for (int i = 0; i < residents.Length; i++)
            {
                if (!residents[i].AdvanceNativeUpdateFrame()) continue;
                bool run = Prefix(method, targets[i]);
                if (residents[i].NativeUpdateCount == 1 && !run) allFirstCalls = false;
                if (run) targets[i].CustomUpdate();
            }
        }
        int minimum = int.MaxValue, maximum = 0;
        foreach (NativeSlotTarget target in targets)
        { minimum = Math.Min(minimum, target.Calls); maximum = Math.Max(maximum, target.Calls); }
        check("Performance cadence: native 20-slot residents keep updating at interval " + interval + " scale " + scale,
            allFirstCalls && minimum == 10 && maximum == 10,
            "firstCalls=" + allFirstCalls + " minimum=" + minimum + " maximum=" + maximum
                + " residents=20 frames=200");
    }

    private static void DenseCalls(Action<string, bool, string> check)
    {
        MethodInfo method = Configure(4, 1);
        NativeSlotTarget first = new NativeSlotTarget(), later = new NativeSlotTarget();
        List<int> executions = new List<int>();
        bool laterFirst = false;
        for (int frame = 101; frame <= 112; frame++)
        {
            UnityEngine.Time.frameCount = frame;
            if (Prefix(method, first)) executions.Add(frame);
            if (frame == 103) laterFirst = Prefix(method, later);
        }
        check("Performance cadence: dense calls retain their own interval and instances cannot consume another budget",
            laterFirst && executions.Count == 3 && executions[0] == 101
                && executions[1] == 105 && executions[2] == 109,
            "frames=" + string.Join(",", executions.ConvertAll(v => v.ToString()).ToArray())
                + " laterFirst=" + laterFirst);
    }

    private static void FrameRewind(Action<string, bool, string> check)
    {
        MethodInfo method = Configure(10, 1);
        NativeSlotTarget target = new NativeSlotTarget();
        UnityEngine.Time.frameCount = 100; bool first = Prefix(method, target);
        UnityEngine.Time.frameCount = 101; bool waits = !Prefix(method, target);
        UnityEngine.Time.frameCount = 3; bool resumed = Prefix(method, target);
        UnityEngine.Time.frameCount = 4; bool reanchored = !Prefix(method, target);
        check("Performance cadence: a frame rewind resumes immediately and anchors the next interval",
            first && waits && resumed && reanchored,
            "first=" + first + " waits=" + waits + " resumed=" + resumed + " reanchored=" + reanchored);
    }

    private static void BudgetRecovery(Action<string, bool, string> check)
    {
        MethodInfo method = Configure(4, 1);
        var target = new NativeSlotTarget();
        UnityEngine.Time.unscaledDeltaTime = 0.050f;
        for (int i = 0; i < 120; i++)
        {
            UnityEngine.Time.frameCount = 60000 + i;
            FrameBudget.Sample();
        }
        int loaded = FrameBudget.EffectiveInterval(4, 2);
        UnityEngine.Time.unscaledDeltaTime = 0.005f;
        for (int i = 0; i <= 120; i++)
        {
            UnityEngine.Time.frameCount = i;
            FrameBudget.Sample();
        }
        bool first = Prefix(method, target);
        UnityEngine.Time.frameCount = 124;
        bool resumed = Prefix(method, target);
        check("Performance cadence: adaptive budget releases throttling after a frame rewind",
            loaded > 4 && first && resumed,
            "underLoad=" + loaded + " recovered=" + FrameBudget.EffectiveInterval(4, 2));
    }

    private static void LargeIntervals(Action<string, bool, string> check)
    {
        MethodInfo method = Configure(int.MaxValue, 2);
        var target = new NativeSlotTarget();
        UnityEngine.Time.frameCount = 1;
        bool first = Prefix(method, target);
        UnityEngine.Time.frameCount = 2;
        bool skipped = !Prefix(method, target);
        UnityEngine.Time.frameCount = 65;
        bool next = Prefix(method, target);
        check("Performance cadence: large intervals remain throttled when the budget scales up",
            first && skipped && next && FrameBudget.EffectiveInterval(int.MaxValue, 1) == 64,
            "normal=" + FrameBudget.EffectiveInterval(int.MaxValue, 1)
                + " cosmetic=" + FrameBudget.EffectiveInterval(int.MaxValue, 2));
    }

    private static void WorldReset(Action<string, bool, string> check)
    {
        MethodInfo method = Configure(10, 1);
        NativeSlotTarget target = new NativeSlotTarget();
        UnityEngine.Time.frameCount = 33; Prefix(method, target);
        UnityEngine.Time.frameCount = 34; bool waiting = !Prefix(method, target);
        object movement = new object();
        Controllers.Time.TimeController.GameplayTime = 100f;
        PerformanceHooks.RepathDebouncePrefix(movement);
        bool repathWaiting = !PerformanceHooks.RepathDebouncePrefix(movement);
        MethodInfo reset = typeof(PerformanceHooks).GetMethod("ResetSession", Public);
        if (reset != null) reset.Invoke(null, null);
        bool restarted = Prefix(method, target);
        bool repathRestarted = PerformanceHooks.RepathDebouncePrefix(movement);
        check("Performance cadence: world reset clears instance cadence and old path cooldowns while keeping hooks",
            reset != null && waiting && repathWaiting && restarted && repathRestarted
                && PerformanceHooks.AppliedCount == 1,
            "reset=" + (reset != null) + " waiting=" + waiting + " restarted=" + restarted
                + " repathWaiting=" + repathWaiting + " repathRestarted=" + repathRestarted);
    }

    private static void WeakReferences(Action<string, bool, string> check)
    {
        MethodInfo method = Configure(4, 1);
        UnityEngine.Time.frameCount = 11;
        Controllers.Time.TimeController.GameplayTime = 100f;
        WeakReference cadence = AddCadence(method), repath = AddRepath();
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        check("Performance cadence: throttling does not retain scene or movement instances after they are released",
            !cadence.IsAlive && !repath.IsAlive,
            "cadenceRetained=" + cadence.IsAlive + " repathRetained=" + repath.IsAlive);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference AddCadence(MethodInfo method)
    {
        NativeSlotTarget target = new NativeSlotTarget();
        Prefix(method, target);
        UnityEngine.Object.Destroy(target);
        return new WeakReference(target);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference AddRepath()
    {
        UnityEngine.Object movement = new UnityEngine.Object();
        PerformanceHooks.RepathDebouncePrefix(movement);
        UnityEngine.Object.Destroy(movement);
        return new WeakReference(movement);
    }

    private static void StaticCadence(Action<string, bool, string> check)
    {
        MethodInfo method = Configure(4, 1, true);
        UnityEngine.Time.frameCount = 11; bool first = Prefix(method, null);
        UnityEngine.Time.frameCount = 12; bool waits = !Prefix(method, null);
        UnityEngine.Time.frameCount = 15; bool next = Prefix(method, null);
        check("Performance cadence: static targets retain a separate bounded cadence",
            first && waits && next, "first=" + first + " waits=" + waits + " next=" + next);
    }

    public sealed class NativeSlotTarget : UnityEngine.Object
    {
        public int Calls;
        public void CustomUpdate() { Calls++; }
    }

    public static class StaticTarget
    {
        public static void CustomUpdate() { }
    }
}
