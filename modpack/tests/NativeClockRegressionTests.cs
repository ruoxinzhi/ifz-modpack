using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;

internal static class NativeClockRegressionTests
{
    private sealed class NativeClock
    {
        public static int Day { get; set; }
        public static int Hour { get; set; }
        public static float Speed { get; set; }
        public int SpeedEvents;
        public void SetDay(int day) { Day = day; }
        public void SetHour(int hour) { Hour = hour; }
        public void SetSpeedMultiplier(float speed, bool playSound = true)
        { Speed = speed; SpeedEvents++; }
    }

    public static void Run(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        foreach (FieldInfo field in typeof(NetClock).GetFields(BindingFlags.Static | BindingFlags.NonPublic))
            if (!field.IsInitOnly && !field.IsLiteral) saved[field] = field.GetValue(null);
        try
        {
            var native = new NativeClock();
            Type fixture = typeof(NativeClock);
            Set("_bound", true);
            Set("_timeInstance", native);
            Set("_changerInstance", native);
            Set("_setDay", fixture.GetMethod("SetDay"));
            Set("_setHour", fixture.GetMethod("SetHour"));
            Set("_setSpeed", fixture.GetMethod("SetSpeedMultiplier"));
            Set("_day", fixture.GetProperty("Day"));
            Set("_hourInt", fixture.GetProperty("Hour"));
            Set("_speed", fixture.GetProperty("Speed"));
            NativeClock.Day = 2; NativeClock.Hour = 4; NativeClock.Speed = 3f;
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
        }
        finally
        {
            foreach (KeyValuePair<FieldInfo, object> entry in saved) entry.Key.SetValue(null, entry.Value);
        }
    }

    private static void Set(string name, object value)
    { typeof(NetClock).GetField(name, BindingFlags.Static | BindingFlags.NonPublic).SetValue(null, value); }
}
