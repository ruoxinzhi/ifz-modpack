using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;

internal static class NativeClockRegressionTests
{
    internal sealed class NativeClock
    {
        public static int Day { get; set; }
        public static float Hour { get; set; }
        // Native SetHour writes the continuous clock. CheckHourChanged copies it
        // to HourInt on the next CustomUpdate, after the two guest Apply calls.
        public static int HourInt { get; set; }
        public static float Speed { get; set; }
        public static float SpeedMultiplier { get { return Speed; } }
        public static int DayLengthInSeconds { get; set; }
        public static float GameplayTime { get; set; }
        public static float CurrentDayGameplaySeconds { get; private set; }
        public static int Writes;
        public static void SetCurrentDayGts(float value)
        { CurrentDayGameplaySeconds = value; Hour = value * 24 / DayLengthInSeconds; Writes++; }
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
            CheckReplicaClock(check, native);
        }
        finally
        {
            foreach (KeyValuePair<FieldInfo, object> entry in saved) entry.Key.SetValue(null, entry.Value);
        }
    }

    private static void CheckReplicaClock(Action<string, bool, string> check, NativeClock native)
    {
        NativeClock.Day = 8; NativeClock.DayLengthInSeconds = 720; NativeClock.Speed = 7;
        NativeClock.SetCurrentDayGts(300); NativeClock.Writes = native.DayEvents = native.HourEvents = 0;
        NativeClock.GameplayTime = 14;
        var payload = new NetWriter().I32(8).F32(304.375f).I32(720).F32(0f).F32(4000).Build();
        NetClock.BindPrecision(typeof(NativeClock));
        NetClock.Receive(new NetMessage(NetMsg.Clock, payload), 140f);
        NetClock.Follow(8, 10, 7f);
        NetClock.Apply(); NetClock.Apply();
        check("精确校时：暂停落在房主日内秒，不被同批整点覆盖或重复触发事件",
            NativeClock.Speed == 0 && NativeClock.CurrentDayGameplaySeconds == 304.375f && NativeClock.Writes == 1
                && native.DayEvents == 0 && native.HourEvents == 0,
            "speed=" + NativeClock.Speed + " seconds=" + NativeClock.CurrentDayGameplaySeconds + " writes=" + NativeClock.Writes);
        CheckClockSteps(check);
        CheckDayLength(check, native);
    }

    private static void CheckDayLength(Action<string, bool, string> check, NativeClock native)
    {
        // The native day changes on > length. Rounding the 14/13 scale before
        // multiplying can turn a valid 24:00 snapshot into an early rollover.
        NativeClock.DayLengthInSeconds = 840;
        NativeClock.Day = 6;
        native.DayEvents = 0;
        var midnight = new NetWriter().I32(6).F32(780).I32(780).F32(0).F32(2500).Build();
        NetClock.Receive(new NetMessage(NetMsg.Clock, midnight), 80);
        NetClock.Apply();
        check("客机模拟：不同日长的 24:00 精确落在本机日末，不因浮点舍入提前换日",
            NativeClock.CurrentDayGameplaySeconds == 840 && NativeClock.Day == 6 && native.DayEvents == 0,
            "seconds=" + NativeClock.CurrentDayGameplaySeconds.ToString("R"));
        NetClock.ResetRoom();
    }

    private static void CheckClockSteps(Action<string, bool, string> check)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        long hz = System.Diagnostics.Stopwatch.Frequency;
        float Step(float raw, long t) => NetClock.Step(raw, t);
        void Sample(float seconds, float speed, int day = 8, float total = 4000)
        {
            var body = new NetWriter().I32(day).F32(seconds).I32(720).F32(speed).F32(total).Build();
            NetClock.Receive(new NetMessage(NetMsg.Clock, body) { ReceivedAt = now }, 0f);
            NetClock.Apply();
        }
        Sample(304.375f, 7);
        NativeClock.GameplayTime = 14.5f;
        NativeClock.SetCurrentDayGts(304.875f);
        float ahead = Step(.07f, now + hz / 100);
        NativeClock.GameplayTime = 13.625f;
        NativeClock.SetCurrentDayGts(304f);
        float behind = Step(.07f, now + hz / 100);
        check("客机模拟：领先时减速、落后时加速，单步不越过原生上限",
            ahead >= 0 && ahead < .07f && behind > .07f && behind <= .7f && Step(.7f, now + hz / 10) <= .7f,
            "ahead=" + ahead + " behind=" + behind);
        NativeClock.GameplayTime = 16.625f;
        NativeClock.SetCurrentDayGts(307);
        check("客机模拟：房主卡住或断流后不无限推演", Step(.07f, now + 4 * hz) == 0, "seconds=" + NativeClock.CurrentDayGameplaySeconds);
        Sample(719.9f, 7, 8, 4415.5f);
        NativeClock.GameplayTime = 429.585f;
        NativeClock.SetCurrentDayGts(719.96f);
        float beforeMidnight = Step(.7f, now + hz / 10);
        float calendar = NetClock.DayStep(beforeMidnight, now + hz / 10);
        check("客机模拟：房主未过午夜时，日历与推算的累计进度都不进入次日",
            NativeClock.CurrentDayGameplaySeconds + calendar <= 720 && calendar > 0
                && NativeClock.GameplayTime + beforeMidnight <= 429.601f,
            "seconds=" + NativeClock.CurrentDayGameplaySeconds + " dt=" + beforeMidnight + " day dt=" + calendar);
        Sample(2, 7, 9, 4418);
        float recover = Step(.07f, now + hz / 100);
        check("客机模拟：换日对齐以后仍追赶尚未执行的模拟，保持本机计时基准",
            NativeClock.Day == 9 && NativeClock.GameplayTime == 429.585f && recover > .07f && recover < .7f,
            "day=" + NativeClock.Day + " time=" + NativeClock.GameplayTime + " dt=" + recover);
        // A reload resets the host's process-relative GameplayTime even on the same day.
        Sample(1.125f, 0, 9, 0);
        Sample(1.125f, 7, 9, 0);
        float resumed = Step(.07f, now + hz / 50);
        check("客机模拟：同日读档累计归零后从新锚点恢复，不写本机累计值",
            NativeClock.GameplayTime == 429.585f && NativeClock.CurrentDayGameplaySeconds == 1.125f && resumed > 0 && resumed <= .1051f,
            "time=" + NativeClock.GameplayTime + " dt=" + resumed);
        Sample(643, 0, 6, 0);
        Sample(643, 7, 6, 0);
        check("客机模拟：回到旧日期后恢复模拟，暂停期间相等的累计值合法",
            NativeClock.Day == 6 && NativeClock.CurrentDayGameplaySeconds == 643 && Step(.07f, now + hz / 50) > 0,
            "day=" + NativeClock.Day + " time=" + NativeClock.GameplayTime);
        // Late input can deliver a faster clock after Apply. The next native step
        // still uses the old multiplier, even if it follows a long render stall.
        Sample(644, 1, 6, 1);
        var faster = new NetWriter().I32(6).F32(646).I32(720).F32(7).F32(3).Build();
        NetClock.Receive(new NetMessage(NetMsg.Clock, faster) { ReceivedAt = now }, 80);
        float waiting = Step(.1f, now + hz / 10);
        bool oldSpeed = NativeClock.Speed == 1;
        NetClock.Apply();
        float applied = Step(.7f, now + hz / 10);
        check("客机模拟：晚帧加速包到达但尚未应用时，卡顿补偿仍遵守本机旧倍速上限",
            oldSpeed && waiting > 0 && waiting <= .1f && NativeClock.Speed == 7 && applied > .1f && applied <= .7f,
            "before=" + waiting + " after=" + applied);
        NetClock.ResetRoom();
        check("客机模拟：换房后不沿用上个房间的进度", Step(.07f, now + hz) == .07f && !NetClock.Following, "");
        // One real second of work went missing on the guest at 7x. The host
        // continues at 7x, with a new observation every 200 ms. Changing just
        // the time of day cannot satisfy the cumulative simulation check.
        NativeClock.GameplayTime = 10f;
        NativeClock.SetCurrentDayGts(100);
        now = System.Diagnostics.Stopwatch.GetTimestamp() - 3 * hz;
        Sample(100, 0, 8, 6000); // Establish the epoch without projecting in-flight time.
        Sample(100, 7, 8, 6000);
        float speculative = Step(.07f, now + hz);
        bool bounded = speculative <= .1051f;
        long resume = now + hz;
        for (int frame = 0; frame < 90; frame++)
        {
            now = resume + frame * hz / 60;
            if (frame % 12 == 0) Sample(107 + frame * 7f / 60, 7, 8, 6007 + frame * 7f / 60);
            long tick = resume + (frame + 1) * hz / 60;
            float step = Step(7f / 60, tick);
            bounded &= step > 0 && step <= 14f / 60 && step <= .7f;
            NativeClock.GameplayTime += step;
            NativeClock.SetCurrentDayGts(NativeClock.CurrentDayGameplaySeconds + NetClock.DayStep(step, tick));
        }
        check("客机模拟：停顿一秒后在持续变动的房主进度下补完已观测工作，预测部分保持限速",
            bounded && NativeClock.GameplayTime >= 27.15f && NativeClock.GameplayTime <= 27.501f,
            "guest=" + NativeClock.GameplayTime + " target=27.5 prediction=" + speculative);
        NetClock.ResetRoom();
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
