using System;
using System.Reflection;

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
        /// <summary>How many hours of drift are tolerated before a correction.</summary>
        public static int HourTolerance = 3;

        private static Type _timeType;
        private static object _timeInstance;      // TimeController (instance, for SetDay/SetHour)
        private static MethodInfo _setDay;
        private static MethodInfo _setHour;
        private static PropertyInfo _day;
        private static PropertyInfo _hourInt;
        private static PropertyInfo _speed;
        private static Type _changerType;
        private static MethodInfo _setSpeed;
        private static object _changerInstance;

        private static bool _bound;
        private static bool _following;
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
            _why = "";
            try
            {
                _timeType = ReflectionUtil.FindType("Controllers.Time.TimeController");
                if (_timeType == null) { _why = "no TimeController"; return false; }
                _setDay = _timeType.GetMethod("SetDay", BindingFlags.Public | BindingFlags.Instance);
                _setHour = _timeType.GetMethod("SetHour", BindingFlags.Public | BindingFlags.Instance);
                _day = _timeType.GetProperty("Day", BindingFlags.Public | BindingFlags.Static);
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
                _bound = _bound && _speed != null;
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
            _timeInstance = _changerInstance = null;
            _corrections = 0;
            _why = "unbound";
        }

        /// <summary>The host's reading for this second, straight off the wire.</summary>
        public static void Follow(int day, int hour, float speed)
        {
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
                int localHour = Read(_hourInt);
                if (!ShouldCorrect(localDay, localHour, HostDay, HostHour)) return;
                _setDay.Invoke(_timeInstance, new object[] { HostDay });
                _setHour.Invoke(_timeInstance, new object[] { HostHour });
                _corrections++;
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
