using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;

internal static class BridgeClockRegressionTests
{
    private const string Controller = "Controllers.Time.TimeController";

    private static class Clock
    {
        public static float GameplayTime { get; set; }
        public static int HourInt { get; set; }
        public static int Day { get; set; }
        public static int HourLengthInGts { get; set; }
        public static int DayLengthInSeconds { get; set; }
        public static float SpeedMultiplier { get; set; }
        public static bool IsPaused { get { return SpeedMultiplier == 0f; } }
    }

    private static class AlternateClock
    {
        public static double GameplayTime { get { return 9.25; } }
        public static short HourInt { get { return 13; } }
        public static bool Unavailable;
        public static int Day { get { if (Unavailable) throw new InvalidOperationException(); return 2; } }
        public static float HourLengthInGts { get { return 12.5f; } }
        public static double DayLengthInSeconds { get { return 333.5; } }
        public static object IsPaused { get { return true; } }
    }

    public static void Run(Action<string, bool, string> check)
    {
        ResolveAcrossClocks(check);
        // Stand in for differently shaped versions at the same lookup boundary as the real game.
        var types = (Dictionary<string, Type>)typeof(ReflectionUtil)
            .GetField("Resolved", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
        Type original = ReflectionUtil.FindType(Controller);
        float wall = Time.time, real = Time.unscaledTime;
        try
        {
            GameBridge.Reset();
            Time.time = Time.unscaledTime = 100f;
            lock (types) types[Controller] = null;
            bool missing = !GameBridge.TimeKnown && GameBridge.Now == 0f && GameBridge.Day == 1
                && GameBridge.Hour == 0 && !GameBridge.Paused && GameBridge.HourSeconds == 60f
                && GameBridge.DaySeconds == 1440f;
            Clock.GameplayTime = 150f; Clock.HourInt = 23; Clock.Day = 12; Clock.SpeedMultiplier = 1;
            Clock.HourLengthInGts = 35; Clock.DayLengthInSeconds = 847;
            lock (types) types[Controller] = typeof(Clock);
            Time.unscaledTime = 104.99f;
            bool throttled = !GameBridge.TimeKnown;
            Time.unscaledTime = 105f;
            bool ready = GameBridge.TimeKnown && GameBridge.Now == 150f && GameBridge.Day == 12
                && GameBridge.Hour == 23 && !GameBridge.Paused && GameBridge.HourSeconds == 35f
                && GameBridge.DaySeconds == 847f;
            check("Clock retries after five seconds without passing wall time to gameplay",
                missing && throttled && ready, "missing=" + missing + " throttled=" + throttled + " ready=" + ready);

            Clock.GameplayTime = 0.5f; Clock.HourInt = 0; Clock.Day = 1; Clock.SpeedMultiplier = 0;
            Clock.HourLengthInGts = 0; Clock.DayLengthInSeconds = -1;
            bool rewound = GameBridge.Now == 0.5f && GameBridge.Hour == 0 && GameBridge.Day == 1
                && GameBridge.Paused && GameBridge.HourSeconds == 60f && GameBridge.DaySeconds == 1440f;
            Clock.HourLengthInGts = 15;
            check("Clock observes same-frame save rewind, pause and invalid period fallback",
                rewound && GameBridge.DaySeconds == 360f, "rewound=" + rewound + " daySeconds=" + GameBridge.DaySeconds);

            Clock.DayLengthInSeconds = 373;
            for (int i = 0; i < 64; i++) Read(i);
            long start = GC.GetAllocatedBytesForCurrentThread();
            int correct = 0;
            for (int i = 0; i < 2048; i++) if (Read(i)) correct++;
            long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
            check("Clock reads live values without boxing the six native properties after warmup",
                correct == 2048 && bytes == 0, "correct=" + correct + " bytes=" + bytes);

            GameBridge.Reset();
            lock (types) types[Controller] = typeof(AlternateClock);
            AlternateClock.Unavailable = true;
            bool degraded = GameBridge.TimeKnown && GameBridge.Day == 1;
            AlternateClock.Unavailable = false;
            check("Clock rebinds changed types on reload and retries failed reads without rounding periods",
                degraded && GameBridge.Day == 2 && GameBridge.Now == 9.25f && GameBridge.Hour == 13
                    && GameBridge.HourSeconds == 12.5f && GameBridge.DaySeconds == 333.5f && GameBridge.Paused,
                "degraded=" + degraded + " day=" + GameBridge.Day + " now=" + GameBridge.Now);
        }
        finally
        {
            lock (types) types[Controller] = original;
            Time.time = wall; Time.unscaledTime = real;
            GameBridge.Reset();
        }
    }

    private static void ResolveAcrossClocks(Action<string, bool, string> check)
    {
        float oldTime = Time.time, oldUnscaled = Time.unscaledTime;
        Type context = typeof(Zenject.SceneContext), stock = typeof(Controllers.StockroomsController);
        var scene = new Zenject.SceneContext();
        var previous = new Controllers.StockroomsController();
        var replacement = new Controllers.StockroomsController();
        bool hadScene = Resources.All.TryGetValue(context, out var original);
        try
        {
            GameBridge.ClearResolveCache();
            Resources.All[context] = new UnityEngine.Object[] { scene };
            Time.time = Time.unscaledTime = 10000f;
            scene.Container.Values[stock] = previous;
            bool first = ReferenceEquals(GameBridge.ResolveType(stock), previous);
            scene.Container.Values[stock] = replacement;
            Time.unscaledTime = 5f;
            check("Bridge cache: an unscaled time rewind cannot pin an older controller past its TTL",
                first && ReferenceEquals(GameBridge.ResolveType(stock), replacement), "rewind=10000->5");
            GameBridge.ClearResolveCache();
            scene.Container.Values.Clear();
            bool unavailable = GameBridge.Stockrooms() == null;
            scene.Container.Values[stock] = replacement;
            Time.unscaledTime = 12f;
            check("Bridge cache: an unavailable warehouse is resolved after the real retry delay while paused",
                unavailable && ReferenceEquals(GameBridge.Stockrooms(), replacement), "scaled clock stayed at 10000");
            GameBridge.ClearResolveCache();
            scene.Container.Values[stock] = previous;
            first = ReferenceEquals(GameBridge.Stockrooms(), previous);
            scene.Container.Values[stock] = replacement;
            GameBridge.Reset();
            check("Bridge cache: a reload drops both the captured and resolved warehouse in the same frame",
                first && ReferenceEquals(GameBridge.Stockrooms(), replacement), "unscaled clock stayed at 12");
        }
        finally
        {
            if (hadScene) Resources.All[context] = original; else Resources.All.Remove(context);
            Time.time = oldTime; Time.unscaledTime = oldUnscaled;
            GameBridge.ClearResolveCache();
        }
    }

    private static bool Read(int i)
    {
        Clock.GameplayTime = i;
        Clock.SpeedMultiplier = i & 1;
        return GameBridge.Now == i && GameBridge.Paused == ((i & 1) == 0) && GameBridge.Hour == 0
            && GameBridge.Day == 1 && GameBridge.HourSeconds == 15f && GameBridge.DaySeconds == 373f;
    }
}
