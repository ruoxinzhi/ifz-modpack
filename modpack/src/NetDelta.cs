using System;
using System.Collections.Generic;

namespace IFZ.ModPack
{
    /// <summary>One group-level entity that travels over the wire.</summary>
    public struct UnitSample
    {
        public int Id;
        public byte Kind;       // 0 = player squad, 1 = client-commanded faction, 2 = horde
        public float X, Z;      // metres, world space
        public byte Count;      // members still alive in the group
    }

    /// <summary>
    /// Host side: samples the world through a supplied delegate (so the net8 host
    /// can test the whole pipeline without Unity), diffs against the last send,
    /// and packs only what moved. Client side: applies deltas/snapshots and
    /// renders positions through a one-tick interpolation buffer with velocity
    /// extrapolation, so 10 Hz updates look smooth.
    /// </summary>
    public sealed class NetDelta
    {
        public const int SendHz = 10;                 // delta cadence
        public const float SendInterval = 1f / SendHz;
        public const int MoveEpsilonCm = 20;          // below this, a unit is "stationary"
        public const int RenderDelayTicks = 1;        // interpolation buffer
        public const int ExtrapolateTicks = 2;        // cap for guessing past the last sample

        private readonly Dictionary<int, UnitSample> _last = new Dictionary<int, UnitSample>();
        private readonly HashSet<int> _announced = new HashSet<int>();
        /// <summary>How often the per-unit history is purged of units that no longer exist.</summary>
        // 10 Hz -> every 3 s. This is also how often dead units are announced, and a
        // ghost marker used to sit on a guest's map for the rest of the session.
        public const int CompactEveryTicks = 30;
        /// <summary>Records dropped by the last Compact(), for the self-check page.</summary>
        public static int LastCompacted;
        private int _tick;                             // sender clock, one per SendInterval
        // Ids that left the world but have not been announced yet (capped per message).
        private readonly List<int> _goneBacklog = new List<int>();
        private const int GonePerMessage = 512;

        /// <summary>
        /// Hard ceiling on one delta. A hundred-group city plus a wave can otherwise build
        /// a packet bigger than any useful MTU and stall the socket for everybody.
        /// </summary>
        public int MaxUnitsPerMessage = 400;

        /// <summary>
        /// Units that must go out every tick (near a base, near a player's own squad).
        /// Everything else - a wave crossing the far side of the map - is sent every
        /// FarEveryTicks instead. Null means "send everything every tick", which is what
        /// the offline tests use.
        /// </summary>
        public Func<UnitSample, bool> Important;
        public int FarEveryTicks = 3;
        /// <summary>
        /// 中距离单位多久发一次。近处（Important）每 tick，中距离每 2 tick，
        /// 其余按 FarEveryTicks。三档比原来的两档更贴近「看得到的地方要顺」。
        /// </summary>
        public int MidEveryTicks = 2;
        /// <summary>
        /// 距离分档。null = 只有两档（Important / 其它），测试与旧调用保持原行为。
        /// 返回 0 必发、1 中距离、2 远距离。
        /// </summary>
        public Func<UnitSample, int> Tier;

        private int _cursor;                           // fairness cursor for the cap

        /// <summary>
        /// 按当前帧耗时调整发包强度。
        ///
        /// 基础频率保持 10 Hz 不动：接收端插值按固定 SendInterval 推算，改了间隔
        /// 会让预测抖成橡皮筋。能省的是「远处单位多久发一次」和「一包最多几个」，
        /// 这两项只影响单位集合，不影响时间轴。
        /// </summary>
        public void TuneForFrame(float frameMs)
        {
            if (frameMs <= 0f) return;
            if (frameMs > 33f) { FarEveryTicks = 8; MaxUnitsPerMessage = 220; }
            else if (frameMs > 25f) { FarEveryTicks = 5; MaxUnitsPerMessage = 300; }
            else if (frameMs > 20f) { FarEveryTicks = 4; MaxUnitsPerMessage = 360; }
            else { FarEveryTicks = 3; MaxUnitsPerMessage = 400; }
        }

        // ------------------------------------------------------- host side

        /// <summary>World sampler. Game code fills this; tests inject fixtures.</summary>
        public Func<List<UnitSample>> Source;

        /// <summary>Only groups that moved (or changed) are on the wire.</summary>
        public NetMessage BuildDelta()
        {
            List<UnitSample> current = Sample();
            _tick++;
            // _last only ever grew: every enemy that died stayed in it for the whole
            // run, so a couple of zombie waves left thousands of dead records behind.
            // Compacting against the live set is memory hygiene, not correctness.
            if (_tick % CompactEveryTicks == 0)
            {
                List<int> gone = Compact(current);
                if (gone != null && gone.Count > 0) _goneBacklog.AddRange(gone);
            }
            List<UnitSample> moved = new List<UnitSample>();
            int total = current.Count;
            int start = total == 0 ? 0 : _cursor % total;
            int cap = MaxUnitsPerMessage < 1 ? 1 : MaxUnitsPerMessage;
            int scanned = 0;
            for (; scanned < total; scanned++)
            {
                int i = (start + scanned) % total;
                UnitSample u = current[i];
                UnitSample prev;
                bool changed = !_last.TryGetValue(u.Id, out prev)
                               || Math.Abs(NetFixed.FromMeters(prev.X) - NetFixed.FromMeters(u.X)) > MoveEpsilonCm
                               || Math.Abs(NetFixed.FromMeters(prev.Z) - NetFixed.FromMeters(u.Z)) > MoveEpsilonCm
                               || prev.Count != u.Count || prev.Kind != u.Kind;
                if (!changed) continue;
                // Far-away units are still sent, just less often: the recipient keeps a
                // consistent world without paying full rate for a wave it cannot see.
                int every;
                Func<UnitSample, int> tier = Tier;
                if (tier != null)
                {
                    int t = tier(u);
                    every = t <= 0 ? 1 : (t == 1 ? MidEveryTicks : FarEveryTicks);
                }
                else
                {
                    Func<UnitSample, bool> important = Important;
                    every = important == null || FarEveryTicks <= 1 || important(u) ? 1 : FarEveryTicks;
                }
                if (every <= 0) every = 1;
                if ((_tick % every) != 0) continue;
                moved.Add(u);
                _last[u.Id] = u;
                _announced.Add(u.Id);
                if (moved.Count >= cap) { scanned++; break; }
            }
            _cursor = total == 0 ? 0 : (start + scanned) % total;
            NetWriter w = new NetWriter().I32(_tick).Var((uint)moved.Count);
            for (int i = 0; i < moved.Count; i++)
            {
                UnitSample u = moved[i];
                w.I32(u.Id).U8(u.Kind).I32(NetFixed.FromMeters(u.X))
                 .I32(NetFixed.FromMeters(u.Z)).U8(u.Count);
            }
            // Tail: units that no longer exist. Capped so one big wipe cannot build a
            // packet the socket cannot carry; the rest goes out on later ticks.
            int goneCount = _goneBacklog.Count;
            if (goneCount > GonePerMessage) goneCount = GonePerMessage;
            w.Var((uint)goneCount);
            for (int i = 0; i < goneCount; i++) w.I32(_goneBacklog[i]);
            if (goneCount > 0) _goneBacklog.RemoveRange(0, goneCount);
            return new NetMessage(NetMsg.Delta, w.Build());
        }

        /// <summary>Full state for a freshly joined or reconnected peer.</summary>
        public NetMessage BuildSnapshot()
        {
            List<UnitSample> current = Sample();
            NetWriter w = new NetWriter().I32(_tick).Var((uint)current.Count);
            for (int i = 0; i < current.Count; i++)
            {
                UnitSample u = current[i];
                _announced.Add(u.Id);
                w.I32(u.Id).U8(u.Kind).I32(NetFixed.FromMeters(u.X))
                 .I32(NetFixed.FromMeters(u.Z)).U8(u.Count);
            }
            return new NetMessage(NetMsg.Snapshot, w.Build());
        }

        private List<UnitSample> Sample()
        {
            Func<List<UnitSample>> s = Source;
            List<UnitSample> list = s == null ? new List<UnitSample>() : s();
            return list ?? new List<UnitSample>();
        }

        // ----------------------------------------------------- client side

        private sealed class Track
        {
            public byte Kind;
            public byte Count;
            public int Tick;
            public int PreviousTick;
            public float X, Z;          // metres at Tick
            public float Px, Pz;        // metres at Tick-1 (previous)
        }

        private readonly Dictionary<int, Track> _tracks = new Dictionary<int, Track>();
        private int _latestTick = -1;

        /// <summary>Units the client currently tracks (for marker cleanup).</summary>
        public IEnumerable<int> KnownIds { get { return _tracks.Keys; } }

        public void ApplyDelta(NetMessage msg)
        {
            NetReader r = new NetReader(msg.Payload);
            int tick = r.I32();
            if (tick <= _latestTick) return;
            _latestTick = tick;
            int moved = (int)r.Var();
            for (int i = 0; i < moved && r.HasMore(); i++)
            {
                int id = r.I32();
                byte kind = r.U8();
                float x = NetFixed.ToMeters(r.I32());
                float z = NetFixed.ToMeters(r.I32());
                byte count = r.U8();
                Apply(id, kind, x, z, count, tick);
            }
            // Units that left the world. An older host sends nothing here, which simply
            // means the marker lingers - exactly the behaviour before this tail existed.
            try
            {
                if (r.HasMore())
                {
                    int gone = (int)r.Var();
                    for (int i = 0; i < gone && r.HasMore(); i++) _tracks.Remove(r.I32());
                }
            }
            catch (Exception) { }
        }

        public void ApplySnapshot(NetMessage msg)
        {
            NetReader r = new NetReader(msg.Payload);
            int tick = r.I32();
            if (tick < _latestTick) return;
            int n = (int)r.Var();
            _tracks.Clear();
            for (int i = 0; i < n && r.HasMore(); i++)
            {
                int id = r.I32();
                byte kind = r.U8();
                float x = NetFixed.ToMeters(r.I32());
                float z = NetFixed.ToMeters(r.I32());
                byte count = r.U8();
                _tracks[id] = new Track
                {
                    Kind = kind,
                    Count = count,
                    Tick = tick,
                    PreviousTick = tick,
                    X = x,
                    Z = z,
                    Px = x,
                    Pz = z
                };
            }
            if (tick > _latestTick) _latestTick = tick;
        }

        private void Apply(int id, byte kind, float x, float z, byte count, int tick)
        {
            Track t;
            bool fresh = !_tracks.TryGetValue(id, out t);
            if (fresh)
            {
                // first sighting: no history, so the "previous" sample equals the
                // current one and interpolation can never drag it toward the origin
                t = new Track { Px = x, Pz = z, PreviousTick = tick };
            }
            else
            {
                t.Px = t.X;
                t.Pz = t.Z;
                t.PreviousTick = t.Tick;
            }
            t.X = x;
            t.Z = z;
            t.Tick = tick;
            t.Kind = kind;
            t.Count = count;
            _tracks[id] = t;
            if (tick > _latestTick) _latestTick = tick;
        }

        /// <summary>
        /// Smoothed position at the render clock: the latest sample minus the
        /// one-tick interpolation buffer, then blended between the last two
        /// samples. <paramref name="sinceArrival"/> is seconds since the newest
        /// delta landed. Beyond the current sample the velocity extrapolates,
        /// capped at ExtrapolateTicks - past that the unit counts as gone.
        /// </summary>
        public bool TryRender(int id, float sinceArrival, out float x, out float z)
        {
            x = z = 0f;
            Track t;
            if (!_tracks.TryGetValue(id, out t)) return false;
            float r = _latestTick - RenderDelayTicks + sinceArrival * SendHz;
            if (t.Tick >= _latestTick)
            {
                // blend inside the newest sample pair, then extrapolate
                int interval = Math.Max(1, t.Tick - t.PreviousTick);
                float alpha = (r - t.PreviousTick) / interval;
                if (alpha <= 0f) { x = t.Px; z = t.Pz; return true; }
                if (alpha <= 1f)
                {
                    x = t.Px + (t.X - t.Px) * alpha;
                    z = t.Pz + (t.Z - t.Pz) * alpha;
                    return true;
                }
                float ext = r - t.Tick;
                if (ext > ExtrapolateTicks) return false;
                x = t.X + (t.X - t.Px) * ext / interval;
                z = t.Z + (t.Z - t.Pz) * ext / interval;
                return true;
            }
            // no updates since: the unit is standing still where it was last seen
            x = t.X;
            z = t.Z;
            return true;
        }

        public byte KindOf(int id)
        {
            Track t;
            return _tracks.TryGetValue(id, out t) ? t.Kind : byte.MaxValue;
        }

        public byte CountOf(int id)
        {
            Track t;
            return _tracks.TryGetValue(id, out t) ? t.Count : (byte)0;
        }

        /// <summary>
        /// Drop history for units no longer in the world and return their ids, so the
        /// delta can tell peers to forget them. Without this a dead squad's marker stayed
        /// on every guest's map until the next full snapshot (which only happens on join).
        /// </summary>
        public List<int> Compact(List<UnitSample> current)
        {
            var keep = new HashSet<int>();
            for (int i = 0; i < current.Count; i++)
                keep.Add(current[i].Id);
            var gone = new List<int>();
            foreach (int id in _announced)
                if (!keep.Contains(id)) gone.Add(id);
            // 存活单位的基线只能在真正发出 delta 时前移，不能吞掉限额或降频留下的更新。
            for (int i = 0; i < gone.Count; i++)
            {
                _last.Remove(gone[i]);
                _announced.Remove(gone[i]);
            }
            LastCompacted = gone.Count;
            return gone;
        }

        public void Clear()
        {
            _tracks.Clear();
            _last.Clear();
            _announced.Clear();
            _goneBacklog.Clear();
            _latestTick = -1;
            _tick = 0;
        }
    }
}
