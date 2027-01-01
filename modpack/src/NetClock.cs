using System;
using System.Reflection;
using HarmonyLib;

namespace IFZ.ModPack
{
    /// <summary>
    /// One clock for both machines.
    ///
    /// The host already knows the true date, hour and speed; the guest must show the
    /// same ones. The game exposes official setters for exactly this:
    ///   TimeController.SetDay(int)   (TimeController.cs:235)
    ///   TimeController.SetHour(int)  (TimeController.cs:328)
    ///   TimeChangerController.SetSpeedMultiplier(float, bool)  (:34) - also pushes the
    ///   speed into the global shader, so the day/night look stays consistent.
    ///
    /// A guest that is not simulating still has to *show* the right time, so the clock
    /// is written from the host's values instead of being left to run on its own.
    /// </summary>
    public static class NetClock
    {
        private const string HarmonyId = "ifz.modpack.clockinput";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        public static Func<bool> GuestMode;
        public static Action<byte> SendRequest;

        public static void InstallInput()
        {
            Harmony.UnpatchAll(HarmonyId);
            Type setter = ReflectionUtil.FindType("UI.Clock.TimeSpeedSetter");
            if (setter == null) return;
            foreach (string name in new[] { "TrySetTimeSpeed", "ChangeGameplayPauseState", "PauseGame" })
            {
                MethodInfo target = setter.GetMethod(name, BindingFlags.Public | BindingFlags.Instance);
                if (target == null) continue;
                string prefix = name == "TrySetTimeSpeed" ? "SpeedPrefix"
                    : name == "PauseGame" ? "PausePrefix" : "TogglePrefix";
                Harmony.Patch(target, new HarmonyMethod(typeof(NetClock).GetMethod(prefix)), null);
            }
        }

        public static void RemoveInput()
        {
            Harmony.UnpatchAll(HarmonyId);
            GuestMode = null; SendRequest = null;
        }

        private static bool Request(byte speed)
        {
            if (GuestMode == null || !GuestMode()) return true;
            if (!NetHeadquarters.Selecting && SendRequest != null) SendRequest(speed);
            return false;
        }
        public static bool SpeedPrefix(object __0) { return Request(Convert.ToByte(__0)); }
        public static bool TogglePrefix() { return Request(HostSpeed <= 0f ? (byte)1 : (byte)0); }
        public static bool PausePrefix() { return Request(0); }

        public static string ApplyRequest(byte speed)
        {
            if (speed > 3) return "无效的时间速度";
            object setter = GameBridge.Resolve("UI.Clock.TimeSpeedSetter");
            if (setter == null) return "房主的时间控制尚未就绪";
            try
            {
                PropertyInfo locked = setter.GetType().GetProperty("IsGameplayTimeChangingLocked");
                if (locked != null && (bool)locked.GetValue(setter, null)) return "房主当前不能调整时间";
                PropertyInfo speedLocked = setter.GetType().GetProperty("IsSpeedChangingLocked");
                if (speed >= 2 && speedLocked != null && (bool)speedLocked.GetValue(setter, null))
                    return "房主当前锁定了加速";
                MethodInfo method = ReflectionUtil.FindMethod(setter.GetType(), "TrySetTimeSpeed");
                if (method == null) return "房主的时间接口不可用";
                Type type = method.GetParameters()[0].ParameterType;
                string name = new[] { "Pause", "Normal", "Medium", "Fast" }[speed];
                object applied = method.Invoke(setter, new[] { Enum.Parse(type, name) });
                // The current game reports refusals as bool. The two lock reasons
                // are checked above, so a remaining false means the host is already
                // at the requested speed; that is an idempotent success for a guest.
                if (applied is bool && !(bool)applied) return null;
                return null;
            }
            catch (Exception e) { return "调整时间失败：" + (e.InnerException ?? e).Message; }
        }
        /// <summary>How many hours of drift are tolerated before a correction.</summary>
        public static int HourTolerance = 3;

        private static Type _timeType;
        private static object _timeInstance;      // TimeController (instance, for SetDay/SetHour)
        private static MethodInfo _setDay;
        private static MethodInfo _setHour;
        private static PropertyInfo _day;
        private static PropertyInfo _hour;
        private static PropertyInfo _hourInt;
        private static PropertyInfo _speed;
        private static Type _changerType;
        private static MethodInfo _setSpeed;
        private static object _changerInstance;

        private static bool _bound;
        private static bool _following;
        private static bool _trackingRunningDay;
        private static string _why = "not bound";
        private static int _corrections;

        public static int HostDay { get; private set; }
        public static int HostHour { get; private set; }
        public static float HostSpeed { get; private set; }

        public static bool Bound { get { return _bound; } }
        public static bool Following { get { return _following; } }
        public static int Corrections { get { return _corrections; } }
        public static string Unavailable { get { return _why; } }

        public static bool Bind()
        {
            _trackingRunningDay = false;
            _why = "";
            try
            {
                _timeType = ReflectionUtil.FindType("Controllers.Time.TimeController");
                if (_timeType == null) { _why = "no TimeController"; return false; }
                _setDay = _timeType.GetMethod("SetDay", BindingFlags.Public | BindingFlags.Instance);
                _setHour = _timeType.GetMethod("SetHour", BindingFlags.Public | BindingFlags.Instance);
                _day = _timeType.GetProperty("Day", BindingFlags.Public | BindingFlags.Static);
                _hour = _timeType.GetProperty("Hour", BindingFlags.Public | BindingFlags.Static);
                _hourInt = _timeType.GetProperty("HourInt", BindingFlags.Public | BindingFlags.Static);
                _speed = _timeType.GetProperty("SpeedMultiplier", BindingFlags.Public | BindingFlags.Static);
                _timeInstance = GameBridge.Resolve("Controllers.Time.TimeController");

                _changerType = ReflectionUtil.FindType("Controllers.Time.TimeChangerController");
                if (_changerType != null)
                {
                    foreach (MethodInfo m in _changerType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                    {
                        ParameterInfo[] ps = m.GetParameters();
                        if (m.Name == "SetSpeedMultiplier" && ps.Length >= 1
                            && ps[0].ParameterType == typeof(float))
                        {
                            _setSpeed = m;
                            break;
                        }
                    }
                    _changerInstance = GameBridge.Resolve("Controllers.Time.TimeChangerController");
                }

                _bound = _setDay != null && _setHour != null && _day != null
                         && _hourInt != null && _timeInstance != null;
                _bound = _bound && _speed != null && _setSpeed != null && _changerInstance != null;
                if (!_bound) _why = "clock setters unavailable";
                return _bound;
            }
            catch (Exception e)
            {
                _why = e.Message;
                return false;
            }
        }

        public static void Unbind()
        {
            _bound = false;
            _following = false;
            _trackingRunningDay = false;
            _timeInstance = _changerInstance = null;
            _corrections = 0;
            _why = "unbound";
        }

        /// <summary>The host's reading for this second, straight off the wire.</summary>
        public static void Follow(int day, int hour, float speed)
        {
            if (day != HostDay || hour < HostHour || speed <= 0f) _trackingRunningDay = false;
            HostDay = day;
            HostHour = hour;
            HostSpeed = speed;
            _following = true;
        }

        /// <summary>
        /// Pull the guest's clock onto the host's. Speed is written every time it
        /// differs (so a host pause reaches the guest), the date/hour only when the
        /// drift would be visible.
        /// </summary>
        public static void Apply()
        {
            if (!_bound || !_following) return;
            try
            {
                ApplySpeed(HostSpeed);
                int localDay = Read(_day);
                // SetHour changes Hour immediately, but HourInt lags until CustomUpdate.
                // Baseline completion and the regular guest tick can both Apply before then.
                int localHour = _hour == null ? Read(_hourInt) : (int)Convert.ToSingle(_hour.GetValue(null, null));
                // While already following a running day, the guest can cross midnight
                // before the next host sample. Replaying yesterday would fire native
                // day changes twice more. The native clock can briefly show 24:00.
                if (_trackingRunningDay && localDay == HostDay + 1 && localHour >= 0
                    && HostHour <= 24 && 24 - HostHour + localHour < HourTolerance) return;
                if (ShouldCorrect(localDay, localHour, HostDay, HostHour))
                {
                    // Native SetDay raises OnDayChanged even when the date is unchanged.
                    if (localDay != HostDay) _setDay.Invoke(_timeInstance, new object[] { HostDay });
                    _setHour.Invoke(_timeInstance, new object[] { HostHour });
                    _corrections++;
                }
                _trackingRunningDay = HostSpeed > 0f;
            }
            catch (Exception e)
            {
                _why = e.Message;
            }
        }

        private static void ApplySpeed(float speed)
        {
            if (_setSpeed == null || _changerInstance == null) return;
            try
            {
                object current = _speed == null ? null : _speed.GetValue(null, null);
                if (current != null && Convert.ToSingle(current) == speed) return;
                ParameterInfo[] ps = _setSpeed.GetParameters();
                object[] args = ps.Length >= 2
                    ? new object[] { speed, false }        // no UI sound on a remote change
                    : new object[] { speed };
                _setSpeed.Invoke(_changerInstance, args);
            }
            catch (Exception) { }
        }

        /// <summary>Local readings, used by the host when it fills the heartbeat.</summary>
        public static int LocalDay() { return _bound ? Read(_day) : 0; }

        public static int LocalHour() { return _bound ? Read(_hourInt) : 0; }

        public static float LocalSpeed()
        {
            if (!_bound || _speed == null) return 1f;
            try
            {
                object v = _speed.GetValue(null, null);
                return v is float ? (float)v : 1f;
            }
            catch (Exception) { return 1f; }
        }

        private static int Read(PropertyInfo prop)
        {
            try
            {
                object v = prop.GetValue(null, null);
                return v == null ? -1 : Convert.ToInt32(v);
            }
            catch (Exception) { return -1; }
        }

        /// <summary>
        /// Correct only when it would be noticed: a different day, or hours apart.
        /// One hour of jitter is invisible; rewriting the clock every second is not.
        /// </summary>
        public static bool ShouldCorrect(int localDay, int localHour, int hostDay, int hostHour)
        {
            if (localDay != hostDay) return true;
            int diff = Math.Abs(localHour - hostHour);
            return diff >= HourTolerance;
        }

        /// <summary>Status line for the guest's bar.</summary>
        public static string Line()
        {
            if (!_following) return "";
            return "房主时间 第" + HostDay + "天 " + HostHour.ToString("00") + ":00"
                   + (HostSpeed <= 0f ? "（暂停）" : "");
        }
    }
}
