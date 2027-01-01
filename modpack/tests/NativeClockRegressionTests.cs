using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;

internal static class NativeClockRegressionTests
{
    private sealed class NativeClock
    {
        public static int Day { get; set; }
        public static float Hour { get; set; }
        // Native SetHour writes the continuous clock. CheckHourChanged copies it
        // to HourInt on the next CustomUpdate, after the two guest Apply calls.
        public static int HourInt { get; set; }
        public static float Speed { get; set; }
        public int SpeedEvents, DayEvents, HourEvents;
        public void SetDay(int day) { Day = day; DayEvents++; }
        public void SetHour(int hour) { Hour = hour; HourEvents++; }
        public void SetSpeedMultiplier(float speed, bool playSound = true)
        { Speed = speed; SpeedEvents++; }
    }
    private enum NativeTimeSpeed { Pause, Normal, Medium, Fast }
    private sealed class CurrentSetter
    {
        public bool IsGameplayTimeChangingLocked { get; set; }
        public bool IsSpeedChangingLocked { get; set; }
        public NativeTimeSpeed Current = NativeTimeSpeed.Pause;
        public int Calls;
        public bool TrySetTimeSpeed(NativeTimeSpeed speed)
        {
            Calls++;
            if (IsGameplayTimeChangingLocked) return false;
            if (IsSpeedChangingLocked && (speed == NativeTimeSpeed.Medium || speed == NativeTimeSpeed.Fast)) return false;
            if (Current == speed) return false;
            Current = speed; return true;
        }
    }
    private sealed class LegacySetter
    {
        public bool IsGameplayTimeChangingLocked { get; set; }
        public NativeTimeSpeed Current = NativeTimeSpeed.Pause;
        public int Calls;
        public void TrySetTimeSpeed(NativeTimeSpeed speed) { Calls++; if (!IsGameplayTimeChangingLocked) Current = speed; }
    }

    public static void Run(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        foreach (FieldInfo field in typeof(NetClock).GetFields(BindingFlags.Static | BindingFlags.NonPublic))
            if (!field.IsInitOnly && !field.IsLiteral) saved[field] = field.GetValue(null);
        try
        {
            CheckApplyRequests(check);
            var native = new NativeClock();
            Type fixture = typeof(NativeClock);
            Set("_bound", true);
            Set("_timeInstance", native);
            Set("_changerInstance", native);
            Set("_setDay", fixture.GetMethod("SetDay"));
            Set("_setHour", fixture.GetMethod("SetHour"));
            Set("_setSpeed", fixture.GetMethod("SetSpeedMultiplier"));
            Set("_day", fixture.GetProperty("Day"));
            Set("_hourInt", fixture.GetProperty("HourInt"));
            Set("_hour", fixture.GetProperty("Hour"));
            Set("_speed", fixture.GetProperty("Speed"));
            NativeClock.Day = 2; NativeClock.Hour = 4.9f; NativeClock.HourInt = 4; NativeClock.Speed = 3f;
            NetClock.Follow(2, 4, 3f);
            for (int i = 0; i < 100; i++) NetClock.Apply();
            check("原生时钟：相同房主速度不重复刷新草地着色器和时钟UI",
                native.SpeedEvents == 0, "native speed events=" + native.SpeedEvents);

            native.SpeedEvents = 0;
            NativeClock.Speed = 0f;
            NetClock.Apply(); NetClock.Apply();
            check("原生时钟：外部暂停偏离房主速度后只恢复一次",
                native.SpeedEvents == 1 && NativeClock.Speed == 3f,
                "events=" + native.SpeedEvents + " speed=" + NativeClock.Speed);

            native.SpeedEvents = 0;
            NetClock.Follow(2, 4, 0f);
            NetClock.Apply(); NetClock.Apply();
            check("原生时钟：房主新暂停立即生效且后续帧不重复触发事件",
                native.SpeedEvents == 1 && NativeClock.Speed == 0f,
                "events=" + native.SpeedEvents + " speed=" + NativeClock.Speed);

            NetClock.Follow(2, 7, 0f);
            NetClock.Apply(); NetClock.Apply();
            check("原生时钟：同一天补齐三小时偏差不重复触发换日事件",
                NativeClock.Day == 2 && NativeClock.Hour == 7 && native.DayEvents == 0 && native.HourEvents == 1,
                "day events=" + native.DayEvents + " hour events=" + native.HourEvents);
            native.DayEvents = native.HourEvents = 0;
            NativeClock.HourInt = (int)NativeClock.Hour;
            NetClock.Follow(3, 1, 0f);
            NetClock.Apply(); NetClock.Apply();
            check("原生时钟：跨日校准日期和小时各生效一次",
                NativeClock.Day == 3 && NativeClock.Hour == 1 && native.DayEvents == 1 && native.HourEvents == 1,
                "day events=" + native.DayEvents + " hour events=" + native.HourEvents);

            CheckMidnight(check, native);
        }
        finally
        {
            foreach (KeyValuePair<FieldInfo, object> entry in saved) entry.Key.SetValue(null, entry.Value);
        }
    }

    private static void CheckMidnight(Action<string, bool, string> check, NativeClock native)
    {
        foreach (int lastHour in new[] { 23, 24 })
        {
            // The native controller advances only after elapsed time exceeds the day length.
            // A host exactly at the boundary can still report the old day at hour 24.
            NativeClock.Day = 8; NativeClock.Hour = NativeClock.HourInt = lastHour;
            NetClock.Follow(8, lastHour, 7f); NetClock.Apply();
            native.DayEvents = native.HourEvents = 0;
            NativeClock.Hour = NativeClock.HourInt = 0;
            native.SetDay(9); // Guest CustomUpdate crosses first, before the host's next sample.
            NetClock.Apply();
            NetClock.Follow(8, lastHour, 7f); NetClock.Apply();
            NetClock.Follow(9, 0, 7f); NetClock.Apply();
            check("原生时钟：客机先过午夜，房主仍在 " + lastHour + " 点时不会来回换日",
                NativeClock.Day == 9 && NativeClock.Hour == 0 && native.DayEvents == 1 && native.HourEvents == 0,
                "day events=" + native.DayEvents + " hour events=" + native.HourEvents);
        }

        NativeClock.Day = 12; NativeClock.Hour = NativeClock.HourInt = 0;
        NetClock.Follow(11, 23, 1f); NetClock.Apply();
        check("原生时钟：房主切换日期后，首次读数即使仅隔午夜一小时也要对齐",
            NativeClock.Day == 11 && NativeClock.Hour == 23, "day=" + NativeClock.Day);
        NativeClock.Day = 12; NativeClock.Hour = NativeClock.HourInt = 0;
        NetClock.Follow(11, 23, 0f); NetClock.Apply();
        check("原生时钟：房主午夜前暂停仍立即校准日期和速度",
            NativeClock.Day == 11 && NativeClock.Hour == 23 && NativeClock.Speed == 0f,
            "day=" + NativeClock.Day + " speed=" + NativeClock.Speed);
        NetClock.Follow(11, 23, 3f); NetClock.Apply();
        NativeClock.Day = 12; NativeClock.Hour = NativeClock.HourInt = 2;
        NetClock.Apply();
        check("原生时钟：跨午夜满三小时的偏差仍要校准",
            NativeClock.Day == 11 && NativeClock.Hour == 23, "day=" + NativeClock.Day);
        NativeClock.Day = 12; NativeClock.Hour = NativeClock.HourInt = 0;
        NetClock.Follow(11, 22, 3f); NetClock.Apply();
        check("原生时钟：房主明确回拨一小时不当作延迟的旧读数",
            NativeClock.Day == 11 && NativeClock.Hour == 22, "day=" + NativeClock.Day);
    }

    private static void Set(string name, object value)
    { typeof(NetClock).GetField(name, BindingFlags.Static | BindingFlags.NonPublic).SetValue(null, value); }
    private static void CheckApplyRequests(Action<string, bool, string> check)
    {
        var current = new CurrentSetter { IsSpeedChangingLocked = true };
        string message = ApplyTimeRequest(current, 2);
        check("native clock: a speed-lock refusal is reported instead of claiming the new speed applied",
            message != null && current.Calls == 0 && current.Current == NativeTimeSpeed.Pause,
            "message=" + message + " calls=" + current.Calls);
        current.IsSpeedChangingLocked = false; current.Current = NativeTimeSpeed.Medium;
        message = ApplyTimeRequest(current, 2);
        check("native clock: requesting the speed already active on the host is an idempotent success",
            message == null && current.Current == NativeTimeSpeed.Medium,
            "message=" + message + " speed=" + current.Current);
        current.Current = NativeTimeSpeed.Pause;
        message = ApplyTimeRequest(current, 3);
        check("native clock: the current bool-returning setter is invoked with the requested enum",
            message == null && current.Current == NativeTimeSpeed.Fast,
            "message=" + message + " speed=" + current.Current);
        var legacy = new LegacySetter();
        message = ApplyTimeRequest(legacy, 1);
        check("native clock: the void setter remains supported on 0.26.12.2",
            message == null && legacy.Current == NativeTimeSpeed.Normal,
            "message=" + message + " speed=" + legacy.Current);
    }
    private static string ApplyTimeRequest(object setter, byte speed)
    {
        const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;
        var types = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", Hidden).GetValue(null);
        var instances = (IDictionary)typeof(GameBridge).GetField("Resolved", Hidden).GetValue(null);
        var times = (IDictionary)typeof(GameBridge).GetField("ResolvedAt", Hidden).GetValue(null);
        var oldTypes = new Dictionary<string, Type>(types);
        var oldInstances = new Dictionary<object, object>();
        var oldTimes = new Dictionary<object, object>();
        foreach (DictionaryEntry pair in instances) oldInstances[pair.Key] = pair.Value;
        foreach (DictionaryEntry pair in times) oldTimes[pair.Key] = pair.Value;
        try
        {
            typeof(ReflectionUtil).GetField("_assemblyCount", Hidden).SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
            types["UI.Clock.TimeSpeedSetter"] = setter.GetType();
            instances[setter.GetType()] = setter;
            times[setter.GetType()] = UnityEngine.Time.unscaledTime;
            return NetClock.ApplyRequest(speed);
        }
        finally
        {
            types.Clear(); foreach (var pair in oldTypes) types[pair.Key] = pair.Value;
            instances.Clear(); foreach (var pair in oldInstances) instances[pair.Key] = pair.Value;
            times.Clear(); foreach (var pair in oldTimes) times[pair.Key] = pair.Value;
        }
    }
}
