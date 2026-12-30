using System;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>
    /// Adaptive frame-budget scheduler. Fixed "every N frames" throttling is cheap but blind:
    /// it costs the same on a fast machine as on a struggling one. This reads the real frame
    /// time, keeps an EMA, and raises a single Scale factor when the frame budget is blown.
    /// Every throttled layer multiplies its interval by that scale, so the whole CPU side backs
    /// off together under load and returns to full fidelity when the machine catches up.
    ///
    /// Only non-simulation layers may consult this. Simulation code that accumulates
    /// Time.deltaTime must never be skipped - that would slow down game time, not just cost.
    /// </summary>
    public static class FrameBudget
    {
        private const float EmaAlpha = 0.08f;
        private const int MaxEffectiveInterval = 64;

        private static PerformanceSection _s;
        private static float _smoothMs;
        private static int _scale = 1;
        private static int _lastFrame = -1;
        private static int _lastAdjustFrame = -100000;
        private static long _samples;
        private static long _rewinds;
        private static long _framesSinceLog;

        public static int Scale { get { return _scale; } }
        public static float SmoothedFrameMs { get { return _smoothMs; } }
        public static long Samples { get { return _samples; } }
        public static long Rewinds { get { return _rewinds; } }

        public static void Configure(PerformanceSection section)
        {
            _s = section;
            Reset();
        }

        public static void Reset()
        {
            _smoothMs = 0f;
            _scale = 1;
            _lastFrame = -1;
            _lastAdjustFrame = -100000;
            _samples = 0;
            _rewinds = 0;
            _framesSinceLog = 0;
        }

        /// <summary>Test seam: pin the scale so the throttling rule can be asserted deterministically.</summary>
        public static void ForceScale(int scale)
        {
            _scale = Mathf.Clamp(scale, 1, 8);
        }

        private static float TargetMs
        {
            get { return _s != null && _s.BudgetTargetMs > 1f ? _s.BudgetTargetMs : 16.7f; }
        }

        private static int MaxScale
        {
            get { return _s != null ? Mathf.Clamp(_s.BudgetMaxScale, 1, 8) : 4; }
        }

        private static int AdjustFrames
        {
            get { return _s != null ? Mathf.Max(1, _s.BudgetAdjustFrames) : 30; }
        }

        private static bool Enabled
        {
            get { return _s != null && _s.UseLegacyTuning && _s.AdaptiveFrameBudget; }
        }

        /// <summary>Called once per frame from ModPackRunner.Update, before any throttled layer ticks.</summary>
        public static void Sample()
        {
            int frame = Time.frameCount;
            // A scene reload / save load can reset Time.frameCount. Re-anchor instead of
            // treating it as a stall; otherwise the scheduler would stay wedged (F-008 pattern).
            if (frame == _lastFrame) return;
            if (frame < _lastFrame)
            {
                _lastFrame = frame;
                _lastAdjustFrame = frame;
                _rewinds++;
                return;
            }
            _lastFrame = frame;
            _samples++;
            _framesSinceLog++;

            float dt = Time.unscaledDeltaTime;
            if (dt <= 0f || dt > 1f) return;    // paused, loading, or a multi-second hitch
            float ms = dt * 1000f;
            _smoothMs = _smoothMs <= 0f ? ms : _smoothMs + (ms - _smoothMs) * EmaAlpha;

            if (!Enabled)
            {
                if (_scale != 1) _scale = 1;
                return;
            }

            if ((long)frame - _lastAdjustFrame < AdjustFrames) return;
            _lastAdjustFrame = frame;

            // Hysteresis band: +/-25% around the target. Without it the scale would oscillate
            // every cooldown window and layers would visibly stutter.
            if (_smoothMs > TargetMs * 1.25f) _scale = Mathf.Min(MaxScale, _scale + 1);
            else if (_smoothMs < TargetMs * 0.85f) _scale = Mathf.Max(1, _scale - 1);

            if (_framesSinceLog >= 3600)
            {
                _framesSinceLog = 0;
                ModPackLog.Info(StatsLine());
            }
        }

        /// <summary>
        /// priority 0 = never back off (still honours its own interval),
        /// priority 1 = add the deficit, priority 2 = multiply (purely cosmetic layers).
        /// </summary>
        public static int EffectiveInterval(int interval, int priority)
        {
            // Clamp before scaling too: even valid positive config integers can overflow.
            int baseInterval = Mathf.Clamp(interval, 1, MaxEffectiveInterval);
            int effective;
            if (!Enabled || _scale <= 1 || priority <= 0) effective = baseInterval;
            else if (priority == 1) effective = baseInterval + (_scale - 1);
            else effective = baseInterval * _scale;
            return Mathf.Clamp(effective, 1, MaxEffectiveInterval);
        }

        public static bool ShouldRun(int interval, int priority, int frame)
        {
            int effective = EffectiveInterval(interval, priority);
            if (effective <= 1) return true;
            return frame % effective == 0;
        }

        public static string StatsLine()
        {
            // On-demand rendering may render only a subset of Update calls.
            float updateHz = _smoothMs > 0.01f ? 1000f / _smoothMs : 0f;
            return "perf budget | updateHz=" + updateHz.ToString("0.0")
                   + " frame=" + _smoothMs.ToString("0.0") + "ms"
                   + " target=" + TargetMs.ToString("0.0") + "ms"
                   + " scale=" + _scale
                   + " samples=" + _samples + " rewinds=" + _rewinds;
        }
    }
}
