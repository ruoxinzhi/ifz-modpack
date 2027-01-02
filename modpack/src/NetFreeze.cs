using System;
using System.Reflection;

namespace IFZ.ModPack
{
    /// <summary>
    /// FALLBACK ONLY. The guest's world is NOT normally frozen - it runs, with its clock
    /// pulled onto the host's every tick by NetClock.Follow, which is what keeps native
    /// walking, attacks and day/night alive on the guest screen. Freezing is what we do
    /// only when the clock cannot be bound at all: without a clock the copy would simulate
    /// on its own and drift, which reads as "we are playing together" while the two cities
    /// quietly become different cities.
    ///
    /// The switch is the game's own pause: TimeController.SpeedMultiplier == 0
    /// (TimeController.cs:64/100). Every gameplay system reads its delta from that clock
    /// while the camera and interface keep running, so nothing is left half-stopped.
    /// </summary>
    public static class NetFreeze
    {
        private static PropertyInfo _speed;
        private static bool _bound;
        private static bool _frozen;
        private static float _remembered = 1f;
        private static string _why = "not bound";

        public static bool Bound { get { return _bound; } }
        public static bool Frozen { get { return _frozen; } }
        public static string Unavailable { get { return _why; } }

        public static bool Bind()
        {
            _why = "";
            try
            {
                Type time = ReflectionUtil.FindType("Controllers.Time.TimeController");
                if (time == null) { _why = "no TimeController"; return false; }
                _speed = time.GetProperty("SpeedMultiplier",
                    BindingFlags.Public | BindingFlags.Static);
                if (_speed == null || !_speed.CanWrite)
                {
                    _why = "SpeedMultiplier is not writable";
                    return false;
                }
                _bound = true;
                return true;
            }
            catch (Exception e)
            {
                _why = e.Message;
                return false;
            }
        }

        public static void Unbind()
        {
            Thaw();
            _bound = false;
            _speed = null;
            _why = "unbound";
        }

        /// <summary>Pause the guest's own world, remembering the speed to restore.</summary>
        public static bool Freeze()
        {
            if (!_bound || _speed == null) return false;
            try
            {
                if (!_frozen)
                {
                    object current = _speed.GetValue(null, null);
                    _remembered = current is float ? (float)current : 1f;
                    if (_remembered <= 0f) _remembered = 1f;
                    _frozen = true;
                }
                _speed.SetValue(null, 0f, null);
                return true;
            }
            catch (Exception e)
            {
                _why = e.Message;
                return false;
            }
        }

        /// <summary>Give the guest's own world back its clock.</summary>
        public static void Thaw()
        {
            if (!_bound || _speed == null || !_frozen) return;
            try { _speed.SetValue(null, _remembered <= 0f ? 1f : _remembered, null); }
            catch (Exception e) { ModPackLog.Warn("guest world thaw failed: " + e.Message); }
            // Clearing the flag stops Guard() from re-freezing, so a rejected write still
            // leaves the player the native speed keys as a way out.
            _frozen = false;
        }

        /// <summary>
        /// Re-assert the pause once per frame: the guest can still press the game's
        /// speed keys, and a resumed copy would silently start drifting again.
        /// </summary>
        public static void Guard()
        {
            if (!_frozen || !_bound || _speed == null) return;
            try
            {
                object current = _speed.GetValue(null, null);
                if (current is float && (float)current > 0f) _speed.SetValue(null, 0f, null);
            }
            catch (Exception) { }
        }

        /// <summary>Line for the status bar.</summary>
        public static string Line()
        {
            if (!_frozen) return "";
            return "本机世界已暂停（一切以房主为准）";
        }
    }
}
