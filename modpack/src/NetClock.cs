using System;
using System.Reflection;
using System.Diagnostics;
using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;

namespace IFZ.ModPack
{
    // Main-thread sampling can observe only one current world, even after a stall.
    // Keep ordinary overshoot so uneven frames do not stretch every period. If a
    // whole extra poll was missed, restart here instead of replaying old work.
    internal static class NetCadence
    {
        internal static bool Due(ref float elapsed, float dt, float period)
        {
            // A newly urgent poll can already be due without another time step.
            if (dt > 0f && !float.IsInfinity(dt)) elapsed += dt;
            if (elapsed < period) return false;
            elapsed = elapsed >= 2f * period ? 0f : elapsed - period;
            return true;
        }
    }

    /// <summary>
    /// Follow elapsed simulation since synchronization, not the host's process epoch.
    /// In CustomUpdate the guest corrects the native simulation step, then limits the
    /// calendar step separately so a pause or date correction cannot run twice.
    /// Legacy peers and unsupported native update methods use the coarse clock.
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
#if !IFZ_OFFLINE_HARNESS
            InstallStep();
            InstallSimulationInput();
#endif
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

#if !IFZ_OFFLINE_HARNESS
        private static bool _stepInstalled, _simulationInputInstalled;

        private static void InstallSimulationInput()
        {
            _simulationInputInstalled = false;
            try
            {
                var update = ReflectionUtil.FindType("GameManager")?.GetMethod("Update",
                    BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
                if (update != null && update.ReturnType == typeof(void))
                {
                    var patch = typeof(NetClock).GetMethod(nameof(SimulationInput), BindingFlags.Static | BindingFlags.NonPublic);
                    Harmony.Patch(update, null, null, new HarmonyMethod(patch));
                }
                if (!_simulationInputInstalled) ModPackLog.Warn("Native network window changed; using runner input only");
            }
            catch (Exception e) { ModPackLog.Warn("Native network window unavailable: " + e.Message); }
        }

        // Keep the game's scene, load and fatal-error guards. Process the queue
        // before RequestUpdate wakes the movement thread, and timestamp the
        // resulting clock before the rest of the controllers can stall.
        private static IEnumerable<CodeInstruction> SimulationInput(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            bool Call(CodeInstruction op, string type, string name) => op.operand is MethodInfo method
                && method.DeclaringType?.FullName == type && method.Name == name && method.ReturnType == typeof(void)
                && !method.IsStatic && method.GetParameters().Length == 0 && op.Calls(method);
            bool LoadsController(int at) => at >= 3 && code[at - 2].opcode == OpCodes.Ldarg_0
                && code[at - 1].opcode == OpCodes.Ldfld;
            int clock = code.FindIndex(op => Call(op, "Controllers.Time.TimeController", "CustomUpdate"));
            if (!LoadsController(clock)) return code;
            // 0.26.12.2 goes straight from LogLowFps to the clock. Newer builds
            // first wake the movement thread; never insert between those calls.
            int first = Call(code[clock - 3], "Gameplay.Units.Movements.MovementSimulator", "RequestUpdate")
                ? clock - 3 : clock;
            if (!LoadsController(first) || !(code[first - 3].operand is MethodInfo guard)
                || guard.DeclaringType?.FullName != "ApplicationUtility" || guard.Name != "LogLowFps"
                || !guard.IsStatic || guard.ReturnType != typeof(void) || !code[first - 3].Calls(guard)) return code;
            var before = typeof(NetPatches).GetMethod(nameof(NetPatches.BeforeSimulation));
            var after = typeof(NetPatches).GetMethod(nameof(NetPatches.AfterSimulationClock));
            if (code.Exists(op => op.Calls(before) || op.Calls(after))) return code;
            for (int i = first - 2; i <= clock; i++)
                if (code[i].labels.Count != 0 || code[i].blocks.Count != 0) return code;
            code.Insert(clock + 1, new CodeInstruction(OpCodes.Call, after));
            code.Insert(first - 2, new CodeInstruction(OpCodes.Call, before));
            _simulationInputInstalled = true;
            return code;
        }

        private static void InstallStep()
        {
            _stepInstalled = false;
            try
            {
                var timer = ReflectionUtil.FindType("Controllers.Time.TimeController");
                var tick = timer?.GetMethod("CustomUpdate", BindingFlags.Public | BindingFlags.Instance,
                    null, Type.EmptyTypes, null);
                if (tick == null || tick.ReturnType != typeof(void)) return;
                var patch = typeof(NetClock).GetMethod(nameof(ClockSteps), BindingFlags.Static | BindingFlags.NonPublic);
                Harmony.Patch(tick, null, null, new HarmonyMethod(patch));
                if (!_stepInstalled) ModPackLog.Warn("Native clock step changed; using legacy room clock");
            }
            catch (Exception e)
            {
                _stepInstalled = false;
                ModPackLog.Warn("Native clock step unavailable: " + e.Message);
            }
        }

        private static IEnumerable<CodeInstruction> ClockSteps(IEnumerable<CodeInstruction> instructions,
            MethodBase __originalMethod)
        {
            var code = new List<CodeInstruction>(instructions);
            var type = __originalMethod.DeclaringType;
            MethodInfo getter = type.GetProperty("SpeedMultiplier")?.GetGetMethod();
            MethodInfo setter = type.GetProperty("GameplayDeltaTime")?.GetSetMethod(true);
            if (getter == null || setter == null || getter.ReturnType != typeof(float)
                || !getter.IsStatic || !setter.IsStatic || setter.GetParameters()[0].ParameterType != typeof(float)) return code;
            int at = code.FindIndex(step => step.Calls(setter));
            if (at < 2 || !code[at - 2].Calls(getter) || code[at - 1].opcode != OpCodes.Mul
                || code[at].labels.Count != 0 || code[at].blocks.Count != 0
                || code.FindLastIndex(step => step.Calls(setter)) != at) return code;
            MethodInfo day = type.GetProperty("CurrentDayGameplaySeconds")?.GetGetMethod();
            MethodInfo delta = type.GetProperty("GameplayDeltaTime")?.GetGetMethod();
            int add = code.FindIndex(step => step.Calls(day)) + 2;
            if (day == null || delta == null || add <= at + 2 || add >= code.Count
                || !code[add - 1].Calls(delta) || code[add].opcode != OpCodes.Add
                || code[add].labels.Count != 0 || code[add].blocks.Count != 0) return code;
            code.Insert(add, new CodeInstruction(OpCodes.Call,
                typeof(NetClock).GetMethod(nameof(AdjustDayDelta))));
            code.Insert(at, new CodeInstruction(OpCodes.Call,
                typeof(NetClock).GetMethod(nameof(AdjustGuestDelta))));
            _stepInstalled = true;
            return code;
        }
#endif

        public static void RemoveInput()
        {
            Harmony.UnpatchAll(HarmonyId);
            ResetRoom();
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

        // The source and destination clocks never share a stopwatch epoch. Only the
        // local transport's arrival time and the local monotonic clock are compared.
        private static Func<int> _readDay, _length;
        private static Func<float> _seconds, _multiplier, _gameplay;
        private static float _sampleGameplay;
        private static double _guestEpoch, _hostEpoch;
        private static Action<float> _setSeconds;
        private static bool _precise, _fresh, _aligned;
        private static float _sampleSeconds, _transit;
        private static int _sampleLength;
        private static long _arrival, _nextSample;
        private static float _lastSpeed;
        private static int _lastDay;

        internal static void ResetRoom()
        {
            _following = _trackingRunningDay = _precise = _fresh = _aligned = false;
            _arrival = _nextSample = 0;
        }

        internal static void BindPrecision(Type type)
        {
            _readDay = _length = null;
            _gameplay = _seconds = _multiplier = null;
            _setSeconds = null;
            if (type == null) return;
            try
            {
                _readDay = Getter<int>(type, "Day");
                _multiplier = Getter<float>(type, "SpeedMultiplier");
                _length = Getter<int>(type, "DayLengthInSeconds");
                _gameplay = Getter<float>(type, "GameplayTime");
                _seconds = Getter<float>(type, "CurrentDayGameplaySeconds");
                var set = type.GetMethod("SetCurrentDayGts", BindingFlags.Static | BindingFlags.NonPublic
                    | BindingFlags.Public, null, new[] { typeof(float) }, null);
                if (set != null) _setSeconds = (Action<float>)set.CreateDelegate(typeof(Action<float>));
            }
            catch (Exception e) { _why = "precision clock unavailable: " + e.Message; }
        }

        private static Func<T> Getter<T>(Type type, string name)
        {
            var get = type.GetProperty(name, BindingFlags.Static | BindingFlags.Public).GetGetMethod();
            return (Func<T>)get.CreateDelegate(typeof(Func<T>));
        }

        private static bool Valid(int day, float seconds, int length, float speed, float elapsed)
        {
            return day > 0 && day < int.MaxValue && length >= 24 && length <= 86400
                && seconds >= 0 && seconds <= length && speed >= 0 && speed <= 100
                && elapsed >= 0 && elapsed < float.PositiveInfinity;
        }

        internal static NetMessage PollHost(long now)
        {
            if (!_bound || _seconds == null) return null;
            int day = _readDay();
            float speed = _multiplier();
            bool changed = speed != _lastSpeed || day != _lastDay;
            if (!changed && now < _nextSample) return null;
            long period = Stopwatch.Frequency / (speed > 0 ? 5 : 1);
            // Keep sub-frame remainder, discard missed samples. A pause or a new
            // day starts its own schedule, including while the host is saving.
            _nextSample = changed || now - _nextSample >= period ? now + period : _nextSample + period;
            _lastDay = day;
            _lastSpeed = speed;
            return Capture();
        }

        internal static NetMessage Capture()
        {
            if (!_bound || _seconds == null) return null;
            int day = _readDay(), length = _length();
            float seconds = _seconds(), speed = _multiplier();
            float elapsed = _gameplay();
            if (!Valid(day, seconds, length, speed, elapsed)) return null;
            return new NetMessage(NetMsg.Clock, new NetWriter().I32(day).F32(seconds).I32(length).F32(speed).F32(elapsed).Build());
        }

        internal static void Receive(NetMessage msg, float rttMs)
        {
            if (msg.Payload == null || msg.Payload.Length != 20) throw new InvalidOperationException("invalid clock size");
            var reader = new NetReader(msg.Payload);
            int day = reader.I32(); float seconds = reader.F32();
            int length = reader.I32(); float speed = reader.F32();
            float gameplay = reader.F32();
            if (!Valid(day, seconds, length, speed, gameplay)) throw new InvalidOperationException("invalid clock sample");
#if !IFZ_OFFLINE_HARNESS
            if (!_stepInstalled) return;
#endif
            if (!_bound || _setSeconds == null || _length() <= 0) return;
            // Reliable, ordered snapshots: a regression is a world reload, not jitter.
            // A normal midnight keeps GameplayTime increasing. Equal samples during
            // pause must preserve any simulation the guest still needs to catch up.
            if (_precise && (gameplay < _sampleGameplay || day < HostDay)) _aligned = false;
            long now = Stopwatch.GetTimestamp();
            _arrival = msg.ReceivedAt > 0 && msg.ReceivedAt <= now ? msg.ReceivedAt : now;
            _transit = rttMs > 0 ? Math.Min(.15f, rttMs * .0005f) : 0;
            _sampleGameplay = gameplay;
            _sampleSeconds = seconds;
            _sampleLength = length;
            HostDay = day;
            HostHour = (int)(seconds * (86400 / length) / 3600f);
            HostSpeed = speed;
            _following = _precise = _fresh = true;
        }

        private static float Project(long now)
        {
            float age = (float)((now - _arrival) / (double)Stopwatch.Frequency);
            // Never predict tomorrow, even when the guest is behind on simulation.
            // Already observed work remains payable after a calendar correction.
            return Math.Min(_sampleLength - _sampleSeconds,
                HostSpeed * Math.Min(.35f, Math.Max(0, age) + _transit));
        }

        private static float Target(long now)
        {
            float seconds = _sampleSeconds + Project(now);
            int length = _length();
            // Native rolls over on a strict greater-than. Scale after normalizing
            // so the end of every host day maps to the exact local day length.
            if (seconds >= _sampleLength) return length;
            return length == _sampleLength ? seconds : (float)((double)seconds * length / _sampleLength);
        }

        // Correct the single delta that drives both GameplayTime and the day clock.
        // Never rewrite the process-relative GameplayTime or change the speed seen
        // by native worker threads. The host alone opens the next day.
        public static float AdjustGuestDelta(float raw)
        {
            if (!_precise || !_aligned || !NetPatches.GuestCommandsReady) return raw;
            try { return Step(raw, Stopwatch.GetTimestamp()); }
            catch (Exception e)
            {
                ResetRoom();
                _setSeconds = null;
                ModPackLog.Warn("Guest simulation clock unavailable: " + e.Message);
                return raw;
            }
        }

        // The calendar may already have caught up on pause or rollover. Do not
        // consume the same debt twice, or emit a day change before the host.
        public static float AdjustDayDelta(float raw)
        {
            if (!_precise || !_aligned || !NetPatches.GuestCommandsReady || raw <= 0) return raw;
            return DayStep(raw, Stopwatch.GetTimestamp());
        }

        internal static float DayStep(float raw, long now)
        {
            float remaining = Target(now) - _seconds();
            return Math.Max(0f, Math.Min(remaining, raw * (_length() / (float)_sampleLength)));
        }

        internal static float Step(float raw, long now)
        {
            if (!_precise || !_aligned || !(raw > 0f)) return raw;
            if (HostSpeed <= 0f || LocalDay() != HostDay) return 0f;
            float observed = (float)((_sampleGameplay - _hostEpoch) - (_gameplay() - _guestEpoch));
            float remaining = observed + Project(now);
            if (remaining <= 0f) return 0f;
            // A proportional correction in real seconds, not a fraction per frame.
            // Stay within native's 100 ms step even when a long frame clips time.
            // A late clock may update HostSpeed between Apply and the next native
            // tick. raw was scaled by the multiplier actually in effect locally.
            float localSpeed = _multiplier();
            if (!(localSpeed > 0f)) return 0f;
            float dt = raw / localSpeed;
            float step = raw + (remaining - raw) * Math.Min(1f, dt * 5f);
            float limit = Math.Min(localSpeed, HostSpeed) * .1f;
            // Up to one extra tick can repay work already confirmed by the host.
            // Prediction alone must never push the old 1.5x correction any faster.
            float catchUp = Math.Max(raw * 1.5f, Math.Min(raw * 2f, observed));
            return Math.Min(remaining, Math.Min(step, Math.Min(catchUp, limit)));
        }

        internal static void ApplyFreshSample()
        {
            if (_precise && _fresh) Apply();
        }

        private static void ApplyPrecision()
        {
            if (!_fresh) return;
            _fresh = false;
            int day = LocalDay();
            long now = Stopwatch.GetTimestamp();
            if (!_aligned)
            {
                _hostEpoch = (double)_sampleGameplay + Project(now);
                _guestEpoch = _gameplay();
            }
            float target = Target(now);
            float error = target - _seconds();
            if (!_aligned || day != HostDay || HostSpeed == 0 || error > Math.Max(.45f, HostSpeed * .45f))
            {
                // SetDay reads the new time to initialize sunrise/sunset flags. Never
                // issue SetHour's manual event or repeat a day transition on a refresh.
                if (error != 0) _setSeconds(target);
                if (day != HostDay) _setDay.Invoke(_timeInstance, new object[] { HostDay });
                if (day != HostDay || error != 0) _corrections++;
            }
            _aligned = true;
        }

        public static bool Bind()
        {
            Unbind();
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
                if (_bound) BindPrecision(_timeType);
                else _why = "clock setters unavailable";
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
            ResetRoom();
            BindPrecision(null);
            _setSpeed = null;
            _timeInstance = _changerInstance = null;
            _corrections = 0;
            _why = "unbound";
        }

        /// <summary>The host's reading for this second, straight off the wire.</summary>
        public static void Follow(int day, int hour, float speed)
        {
            if (_precise) return;
            // Apply writes HostSpeed straight into the native speed setter, so a malformed
            // heartbeat must never get past this point with a non-finite or absurd value.
            if (float.IsNaN(speed) || float.IsInfinity(speed) || speed < 0f || speed > 100f) return;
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
                if (_precise) { ApplyPrecision(); return; }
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
                if (LocalSpeed() == speed) return;
                ParameterInfo[] ps = _setSpeed.GetParameters();
                object[] args = ps.Length >= 2
                    ? new object[] { speed, false }        // no UI sound on a remote change
                    : new object[] { speed };
                _setSpeed.Invoke(_changerInstance, args);
            }
            catch (Exception) { }
        }

        /// <summary>Local readings, used by the host when it fills the heartbeat.</summary>
        public static int LocalDay() { return !_bound ? 0 : _readDay != null ? _readDay() : Read(_day); }

        public static int LocalHour() { return _bound ? Read(_hourInt) : 0; }

        public static float LocalSpeed()
        {
            if (!_bound || _speed == null) return 1f;
            try
            {
                if (_multiplier != null) return _multiplier();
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
