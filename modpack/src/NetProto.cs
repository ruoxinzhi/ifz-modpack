using System;
using System.IO;
using System.Text;

namespace IFZ.ModPack
{
    /// <summary>Frame payload types. One byte on the wire.</summary>
    public static class NetMsg
    {
        public const byte Hello = 1;        // version + role + display name
        public const byte Welcome = 2;      // map coordinates + mod version
        public const byte Snapshot = 3;     // full dynamic-state snapshot (join/reconnect)
        public const byte Delta = 4;        // per-tick moving-unit diff
        public const byte SlowState = 5;    // 1 Hz: resources, hold points, pact state
        public const byte Command = 6;      // client intent, executed by the host
        public const byte CmdResult = 7;    // host ack/failure for one command
        public const byte Chat = 8;         // short line, shown on the decision panel
        public const byte Ping = 9;
        public const byte Pong = 10;
        public const byte Bye = 11;         // graceful goodbye + reason
        public const byte SaveNotice = 12;  // host is writing a save; brief pause
        public const byte Buildings = 13;   // structure create / progress / complete / remove
        public const byte Units = 14;       // per-person position, ring-sampled
        public const byte Groups = 15;      // squad destinations + composition
        public const byte Wave = 16;        // host-rolled wave, rebuilt by the guest
        public const byte Roster = 17;      // who is seated: owner id, name, online
        public const byte Event = 18;       // named room event (raid, siege, capture...)
        public const byte Ending = 19;      // host's room verdict, shown to every seat
        public const byte Combat = 20;      // changed wounds/deaths, host-authoritative
        public const byte WorldReady = 21;  // guest scene loaded: request authoritative baseline again
        public const byte BaselineReady = 22; // ordered after the host's complete initial world state
        public const byte ReportState = 24; // authoritative room totals, outcome and ranking
        public const byte StructureState = 23; // host production and repair state, keyed by native structure id
        public const byte ChatReceipt = 25; // host acceptance or refusal, sent only to the submitting guest
        public const byte IdentityChallenge = 26; // world/opening-bound fresh nonce before seating
        public const byte IdentityProof = 27; // public key and RSA proof; never the private credential
        public const byte GameplayState = 28; // private colony rations, heating and faction decisions
        public const byte SightState = 29; // recipient-specific visible group identities
        public const byte AreaWorkState = 30; // native area work and changed map resources
        public const byte VehicleState = 31; // native vehicle and repair work state
        public const byte ConstructionState = 32; // native construction and adaptation state
        public const byte TradeState = 33; // private proposals and settlement feedback for each participant
        public const byte AssetSight = 34; // recipient-specific native task visibility lifecycle
        public const byte PersonState = 35; // private on-demand gameplay detail for an owned person
        public const byte PowerState = 36;  // host-authoritative electricity settings, grid and outputs
        public const byte FastBarrierGroups = 37; // reliable watermark before a reliable Groups state
        public const byte FastBarrierUnits = 38;  // reliable watermark before a reliable Units state
        public const byte BaselineProgress = 39;  // optional: zero opts in, positive ordered checkpoints are echoed after dispatch
        public const byte Clock = 40; // optional, ordered host sample of native simulation time
        public const byte LootState = 41; // private squad inventory, current search and visible ground items
    }

    /// <summary>Owns the wire bytes. Once constructed, do not mutate the payload:
    /// outbound queues share it until every connection finishes writing.</summary>
    public sealed class NetMessage
    {
        public readonly byte Type;
        public readonly byte[] Payload;
        // Local routing metadata only. A pre-filtered graph fragment must never be broadcast to another seat.
        internal readonly string Recipient;
        // Transport-only metadata. These fields never change the game payload and
        // are assigned by the receiving WebRTC fast channel before dispatch.
        internal bool PreferFast;
        internal uint FastSequence;
        internal ulong FastTimestamp;
        internal uint FastWatermark;
        internal bool HeartbeatHandled;
        internal long ReceivedAt; // Local Stopwatch ticks at receipt, never compared across machines.

        public NetMessage(byte type, byte[] payload) : this(type, payload, null) { }

        internal NetMessage(byte type, byte[] payload, string recipient)
        {
            Type = type;
            Payload = payload ?? new byte[0];
            Recipient = recipient;
        }

        public static NetMessage Ping(ushort id)
        {
            return new NetMessage(NetMsg.Ping, new NetWriter().U16(id).Build());
        }

        public static NetMessage Pong(ushort id)
        {
            return new NetMessage(NetMsg.Pong, new NetWriter().U16(id).Build());
        }
    }

    /// <summary>Compact binary encoder. UTF-8 strings start with an Int32 byte count.</summary>
    public sealed class NetWriter
    {
        private readonly MemoryStream _ms = new MemoryStream(64);
        private readonly BinaryWriter _w;
        [ThreadStatic] private static byte[] _scratch;

        public NetWriter()
        {
            _w = new BinaryWriter(_ms);
        }

        public NetWriter U8(byte v) { _w.Write(v); return this; }
        public NetWriter Bool(bool v) { _w.Write(v); return this; }
        public NetWriter U16(ushort v) { _w.Write(v); return this; }
        public NetWriter I32(int v) { _w.Write(v); return this; }
        public NetWriter F32(float v) { _w.Write(v); return this; }
        public NetWriter Var(uint v)
        {
            // hand-rolled LEB128: Unity's runtime mscorlib keeps the BinaryWriter
            // 7-bit pair internal to its own assembly, so we own the codec
            uint x = v;
            while (x >= 0x80)
            {
                _w.Write((byte)(x | 0x80));
                x >>= 7;
            }
            _w.Write((byte)x);
            return this;
        }
        public NetWriter Text(string s)
        {
            if (string.IsNullOrEmpty(s)) { _w.Write(0); return this; }
            // Encode straight into a per-thread scratch buffer. A roster or a units frame
            // carries hundreds of strings, and one throwaway array each was most of its
            // garbage and a large share of its time.
            int max = Encoding.UTF8.GetMaxByteCount(s.Length);
            byte[] scratch = _scratch;
            if (scratch == null || scratch.Length < max) scratch = _scratch = new byte[Math.Max(max, 1024)];
            int count = Encoding.UTF8.GetBytes(s, 0, s.Length, scratch, 0);
            _w.Write(count);
            _w.Write(scratch, 0, count);
            return this;
        }

        public byte[] Build()
        {
            _w.Flush();
            return _ms.ToArray();
        }
    }

    /// <summary>Decoder for one received payload. Reads mirror NetWriter.</summary>
    public sealed class NetReader
    {
        private readonly BinaryReader _r;
        [ThreadStatic] private static byte[] _scratch;

        public NetReader(byte[] payload)
        {
            _r = new BinaryReader(new MemoryStream(payload));
        }

        public byte U8() { return _r.ReadByte(); }
        public bool Bool() { return _r.ReadBoolean(); }
        public ushort U16() { return _r.ReadUInt16(); }
        public int I32() { return _r.ReadInt32(); }
        public float F32() { return _r.ReadSingle(); }
        public uint Var()
        {
            uint result = 0;
            int shift = 0;
            for (int index = 0; index < 5; index++)
            {
                byte b = _r.ReadByte();
                // A uint32 LEB128 value has at most five bytes.  The fifth
                // byte contributes only four payload bits; accepting more
                // would wrap the shift and turn malformed wire data into a
                // valid value.
                if (index == 4 && ((b & 0x80) != 0 || (b & 0x7F) > 0x0F))
                    throw new IOException("over-wide variable integer");
                result |= (uint)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) break;
                shift += 7;
            }
            return result;
        }
        public string Text()
        {
            int len = _r.ReadInt32();
            if (len < 0 || len > 64 * 1024) throw new IOException("bad string length " + len);
            if (len == 0) return "";
            // Read into a per-thread scratch buffer instead of allocating one array per
            // string; the decoded string itself is the only allocation left.
            byte[] scratch = _scratch;
            if (scratch == null || scratch.Length < len) scratch = _scratch = new byte[Math.Max(len, 1024)];
            Stream stream = _r.BaseStream;
            int read = 0;
            while (read < len)
            {
                int n = stream.Read(scratch, read, len - read);
                if (n <= 0) throw new EndOfStreamException("truncated string payload");
                read += n;
            }
            return Encoding.UTF8.GetString(scratch, 0, len);
        }

        public bool HasMore()
        {
            Stream s = _r.BaseStream;
            return s.Position < s.Length;
        }
    }

    /// <summary>
    /// World positions travel as centimetre integers: the playable map is about
    /// 950 m across, so int32 covers it with room to spare and avoids float
    /// binary drift between builds.
    /// </summary>
    public static class NetFixed
    {
        public static int FromMeters(float meters)
        {
            return (int)Math.Round(meters * 100f);
        }

        public static float ToMeters(int cm)
        {
            return cm / 100f;
        }
    }
}
