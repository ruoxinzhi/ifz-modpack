using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace IFZ.ModPack
{
    /// <summary>
    /// Cheap timing for the sync hot paths, so "how much does hosting cost" is answered
    /// with numbers instead of a guess. Every sampler is a Call/Pair of floats; the report
    /// lands on the self-check page (Alt+J).
    ///
    /// Nothing here allocates per sample. A sample is one dictionary probe plus two float
    /// adds, measured with Unity's realtime clock (millisecond resolution is enough).
    /// </summary>
    public static class NetPerf
    {
        private sealed class Stat
        {
            public float TotalMs;
            public float PeakMs;
            public int Calls;
        }

        private static readonly Dictionary<string, Stat> Stats = new Dictionary<string, Stat>();
        private static float _windowStart;

        /// <summary>
        /// A start-timestamp stack instead of one shared stopwatch: the host tick now samples
        /// a subsystem inside another subsystem's sample, and a single stopwatch silently
        /// reported the outer key's elapsed time for the inner one. Reading the raw counter
        /// keeps a sample allocation-free, exactly like the stopwatch did.
        /// </summary>
        private const int MaxDepth = 8;
        // Not readonly: the regression harness restores static readonly collections by
        // Clear()/Add(), which a raw array refuses.
        private static long[] Started = new long[MaxDepth];
        private static int _depth;

        public static void Begin()
        {
            if (_depth < MaxDepth) Started[_depth] = Stopwatch.GetTimestamp();
            _depth++;
        }

        /// <summary>Close the sample opened by Begin() and attribute it to <paramref name="key"/>.</summary>
        public static void End(string key)
        {
            if (_depth > 0) _depth--;
            if (key == null || _depth >= MaxDepth) return;
            double ticks = Stopwatch.GetTimestamp() - Started[_depth];
            float ms = (float)(ticks * 1000d / Stopwatch.Frequency);
            if (ms < 0f) ms = 0f;
            Stat s;
            if (!Stats.TryGetValue(key, out s)) { s = new Stat(); Stats[key] = s; }
            s.TotalMs += ms;
            if (ms > s.PeakMs) s.PeakMs = ms;
            s.Calls++;
        }

        private static float Now()
        {
            return Environment.TickCount / 1000f;
        }

        public static void Reset()
        {
            Stats.Clear();
            _windowStart = Now();
            _depth = 0;
        }

        /// <summary>Average and peak milliseconds per call, for one key. Empty when unseen.</summary>
        public static string Line(string key)
        {
            Stat s;
            if (key == null || !Stats.TryGetValue(key, out s) || s.Calls == 0) return "";
            return key + " " + (s.TotalMs / s.Calls).ToString("0.00") + "ms"
                   + " 峰 " + s.PeakMs.ToString("0.00") + "ms"
                   + " ×" + s.Calls;
        }

        /// <summary>All sampled keys, joined for the self-check page.</summary>
        public static string Report()
        {
            if (Stats.Count == 0) return "还没测到";
            var parts = new List<string>();
            foreach (KeyValuePair<string, Stat> kv in Stats)
                parts.Add(kv.Key + " 均" + (kv.Value.TotalMs / kv.Value.Calls).ToString("0.00")
                          + "ms 峰" + kv.Value.PeakMs.ToString("0.00") + "ms");
            return string.Join(" · ", parts.ToArray());
        }

        /// <summary>Total sampled milliseconds per second, the number that matters.</summary>
        public static string Budget()
        {
            if (Stats.Count == 0) return "";
            float total = 0f;
            int calls = 0;
            foreach (KeyValuePair<string, Stat> kv in Stats)
            {
                total += kv.Value.TotalMs;
                calls += kv.Value.Calls;
            }
            return "累计 " + total.ToString("0.0") + "ms / " + calls + " 次";
        }
    }
}
