using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace IFZ.ModPack
{
    /// <summary>
    /// The native adapter owns WebRTC signalling and ICE. The core boundary is
    /// the reliable ordered byte-message channel; a second unordered partial-
    /// reliability channel is optional and falls back to the core.
    /// </summary>
    public interface IWebRtcDataChannel : IDisposable
    {
        int MaxMessageSize { get; }
        int BufferedAmount { get; }
        bool IsOpen { get; }
        bool TrySend(byte[] buffer, int offset, int count);
        event Action<byte[], int> Message;
        event Action<string> ClosedEvent;
        void Close();
    }

    /// <summary>Optional main-thread pump for native channel implementations.</summary>
    public interface IWebRtcDataChannelPump
    {
        void Tick();
    }

    /// <summary>
    /// Moves the existing game frames over a WebRTC DataChannel. libdatachannel limits one
    /// native message, so each frame is split into self-describing chunks and reassembled
    /// with hard byte/count budgets. Native callbacks only copy bytes into a bounded queue;
    /// Tick performs all protocol and game-facing work on the Unity thread.
    /// </summary>
    public sealed class WebRtcDataChannelLink : INetLink, INetBackpressureLink,
        INetReceiveProgress, INetTransportInfo, INetOrderedInbox, INetLatency
    {
        public const int MaxFrameBytes = 8 * 1024 * 1024;
        public const ulong ProtocolEpoch = 0x49465A5745425231UL;
        internal const int ChunkHeader = 13;
        internal const int FastChunkHeader = ChunkHeader + 12;
        private const int MaxChunkPayloadBytes = 16 * 1024;
        private const int MaxFastMessageBytes = 48 * 1024;
        private const int MaxQueuedMessages = 1024;
        private const int MaxQueuedMessageBytes = 16 * 1024 * 1024;
        private const int MaxPendingIncomingChunks = 4096;
        private const int MaxPendingIncomingBytes = 16 * 1024 * 1024;
        private const int MaxAssemblies = 64;
        private const int MaxBufferedBytes = 16 * 1024 * 1024;
        private const int MaxQueuedFrames = 256;
        private const int MaxQueuedBytes = 16 * 1024 * 1024;
        private const int ControlReserveFrames = 8;
        private const int ControlReserveBytes = 2048;
        private const int MaxChunksPerTick = 32;
        private int _remainingChunks = MaxChunksPerTick;
        private int _incomingLeft;
        private const float PingInterval = 1f;
        private const float ReassemblyTimeout = 15f;
        private const float FastReassemblyTimeout = 0.25f;
        private const int CloseFlushTimeoutMs = 1000;
        private const int CloseDeliveryGraceMs = 150;
        private const int CloseFlushPollMs = 20;

        private sealed class Incoming
        {
            public byte[] Bytes;
            public int Count;
            public bool Fast;
            public long ReceivedAt;
        }

        private sealed class Outgoing
        {
            public NetMessage Message;
            public byte StreamId;
            public int Index;
            public int Chunks;
            public int FrameBytes;
            public bool Fast;
            public uint Sequence;
            public ulong Timestamp;
        }

        private sealed class Assembly
        {
            public int Count;
            public int Have;
            public int Bytes;
            public byte[][] Chunks;
            public float Idle;
            public bool Progressed;
            public bool Fast;
            public uint Sequence;
            public ulong Timestamp;
            public long FirstAt;
        }

        private readonly IWebRtcDataChannel _channel;
        private volatile IWebRtcDataChannel _fastChannel;
        private readonly ulong _epoch;
        private readonly int _chunkPayloadBytes;
        private int _fastChunkPayloadBytes;
        private volatile string _candidateType;
        private readonly Queue<Incoming> _incoming = new Queue<Incoming>();
        private readonly Queue<Outgoing> _outgoing = new Queue<Outgoing>();
        private readonly Queue<Outgoing> _urgentOutgoing = new Queue<Outgoing>();
        private readonly Queue<Outgoing> _fastOutgoing = new Queue<Outgoing>();
        private readonly Dictionary<ushort, Assembly> _assemblies = new Dictionary<ushort, Assembly>();
        private readonly ConcurrentQueue<NetMessage> _inbox = new ConcurrentQueue<NetMessage>();
        private readonly ConcurrentDictionary<ushort, long> _pings =
            new ConcurrentDictionary<ushort, long>();
        private readonly object _gate = new object();
        private readonly object _nativeGate = new object();
        private readonly byte[] _sendPacket;
        private byte[] _fastSendPacket;
        private int _pendingIncomingBytes;
        private int _assemblyBytes;
        private int _bufferedBytes;
        private int _queuedMessageBytes;
        private int _queuedMessages;
        private int _queuedSendBytes;
        private int _receiveRevision;
        private byte _nextReliableStreamId = 1;
        private byte _nextFastStreamId = 1;
        private float _pingElapsed;
        private ushort _pingId;
        private bool _pingQueued;
        private uint _nextFastSequence = 1;
        private uint _lastFastSequence;
        private uint _groupsFastWatermark;
        private uint _unitsFastWatermark;
        private readonly NetLatencySamples _roundTrips = new NetLatencySamples();
        NetLatencySamples INetLatency.RoundTrips { get { return _roundTrips; } }
        private volatile bool _closed;
        private volatile bool _draining;
        private volatile string _lastError = "";
        private bool _dropNotified;
        private int _disposed;
        private int _closing;
        private int _closeAfterFlushStarted;
        private Timer _closeTimer;
        private long _closeFlushStartedAt;
        private long _closeFlushSentAt;
        private Action<string> _onDropped;

        public event Action<WebRtcDataChannelLink> Released;

        public WebRtcDataChannelLink(IWebRtcDataChannel channel, string candidateType, ulong epoch)
            : this(channel, null, candidateType, epoch) { }

        public WebRtcDataChannelLink(IWebRtcDataChannel channel, IWebRtcDataChannel fastChannel,
            string candidateType, ulong epoch)
        {
            if (channel == null) throw new ArgumentNullException("channel");
            if (epoch == 0UL) throw new ArgumentException("WebRTC connection epoch must be non-zero", "epoch");
            if (ReferenceEquals(channel, fastChannel))
                throw new ArgumentException("WebRTC fast and reliable channels must be distinct", "fastChannel");
            _channel = channel;
            _epoch = epoch;
            _candidateType = NormalizeCandidateType(candidateType);
            _chunkPayloadBytes = Math.Min(MaxChunkPayloadBytes, channel.MaxMessageSize - ChunkHeader);
            _sendPacket = _chunkPayloadBytes > 0 ? new byte[ChunkHeader + _chunkPayloadBytes] : null;
            if (_chunkPayloadBytes <= 0)
            {
                _lastError = "WebRTC channel message size is too small";
                _closed = true;
                _dropNotified = true;
            }
            _channel.Message += OnChannelMessage;
            _channel.ClosedEvent += OnChannelClosed;
            if (fastChannel != null) AttachFast(fastChannel);
        }

        public bool FastAvailable
        {
            get
            {
                lock (_gate)
                {
                    if (_closed || _fastChannel == null) return false;
                    try { return _fastChannel.IsOpen; }
                    catch (Exception) { return false; }
                }
            }
        }

        /// <summary>
        /// Attach the optional unordered channel. A peer that only offers the
        /// original reliable channel stays fully compatible and keeps using it
        /// for every message. The fast channel can arrive before or after the
        /// reliable one and may disappear without dropping the session.
        /// </summary>
        public void AttachFast(IWebRtcDataChannel fastChannel)
        {
            if (fastChannel == null || ReferenceEquals(fastChannel, _channel)) return;
            lock (_gate)
            {
                if (_closed || Volatile.Read(ref _disposed) != 0) return;
                if (ReferenceEquals(_fastChannel, fastChannel)) return;
                if (_fastChannel != null) return;
                _fastChannel = fastChannel;
                int max = 16 * 1024;
                try
                {
                    int advertised = fastChannel.MaxMessageSize;
                    if (advertised >= 1024) max = advertised;
                }
                catch (Exception) { }
                _fastChunkPayloadBytes = Math.Min(MaxFastMessageBytes, max) - FastChunkHeader;
                _fastSendPacket = _fastChunkPayloadBytes > 0
                    ? new byte[FastChunkHeader + _fastChunkPayloadBytes] : null;
                fastChannel.Message += OnFastChannelMessage;
                fastChannel.ClosedEvent += OnFastChannelClosed;
            }
        }

        private static string NormalizeCandidateType(string candidateType)
        {
            string value = (candidateType ?? "").Trim().ToLowerInvariant();
            return value == "host" || value == "srflx" || value == "prflx" || value == "relay"
                ? value : "unknown";
        }

        public string TransportKind
        {
            get
            {
                if (_candidateType == "relay") return "webrtc-relay";
                if (_candidateType == "unknown") return "webrtc-unknown";
                return "webrtc-p2p";
            }
        }
        public string CandidateType { get { return _candidateType; } }
        public void UpdateCandidateType(string candidateType)
        {
            string normalized = NormalizeCandidateType(candidateType);
            if (normalized != "unknown") _candidateType = normalized;
        }
        public string LastError { get { return _lastError; } }
        public float RttMs { get { return _roundTrips.SmoothedMs; } }
        public bool Connected
        {
            get
            {
                lock (_gate)
                    if (_closed || Volatile.Read(ref _closing) != 0
                        || Volatile.Read(ref _disposed) != 0) return false;
                try { return _channel.IsOpen; }
                catch (Exception) { return false; }
            }
        }
        public bool HasPendingMessages { get { return _draining || !_inbox.IsEmpty; } }
        public int PendingFrameCount
        {
            get { lock (_gate) return _outgoing.Count + _urgentOutgoing.Count + _fastOutgoing.Count; }
        }
        public int ReceiveRevision { get { return Volatile.Read(ref _receiveRevision); } }
        int INetReceiveProgress.ReceiveRevision { get { return ReceiveRevision; } }

        public event Action<string> OnDropped
        {
            add
            {
                string failure;
                lock (_gate)
                {
                    failure = _lastError;
                    if (string.IsNullOrEmpty(failure) && Volatile.Read(ref _disposed) != 0)
                        failure = "WebRTC link disposed";
                    if (string.IsNullOrEmpty(failure)) { _onDropped += value; return; }
                }
                if (value != null) value(failure);
            }
            remove { lock (_gate) _onDropped -= value; }
        }

        public void Send(NetMessage message)
        {
            QueueFrame(message, true);
        }

        public bool TrySend(NetMessage message)
        {
            return QueueFrame(message, false);
        }

        private bool QueueFrame(NetMessage message, bool disconnectOnOverflow)
        {
            if (message == null) return false;
            bool accepted = false;
            lock (_gate)
            {
                if (_closed || Volatile.Read(ref _closing) != 0
                    || _epoch == 0UL || _chunkPayloadBytes <= 0)
                { }
                else
                {
                    int payloadBytes = message.Payload == null ? 0 : message.Payload.Length;
                    long frameLong = 1L + payloadBytes;
                    if (frameLong > MaxFrameBytes)
                        MarkClosedLocked("WebRTC send frame exceeds the hard byte cap", true);
                    else
                    {
                        int frameBytes = (int)frameLong;
                        bool control = IsControlMessage(message.Type);
                        bool ping = message.Type == NetMsg.Ping && payloadBytes == 2;
                        bool heartbeat = ping || (message.Type == NetMsg.Pong && payloadBytes == 2);
                        if (ping && _pingQueued) return false;
                        bool fast = message.PreferFast && !control
                            && FastChannelOpenLocked()
                            && frameLong <= _fastChunkPayloadBytes;
                        bool barrier = !fast && (_fastChannel != null || _lastFastSequence != 0U)
                            && (message.Type == NetMsg.Groups || message.Type == NetMsg.Units);
                        int barrierBytes = barrier ? 5 : 0;
                        int additions = barrier ? 2 : 1;
                        int chunkPayload = fast ? _fastChunkPayloadBytes : _chunkPayloadBytes;
                        long chunksLong = (frameLong + chunkPayload - 1L) / chunkPayload;
                        if (chunksLong > ushort.MaxValue)
                            MarkClosedLocked("WebRTC send frame has too many chunks", true);
                        else
                        {
                            // Leave room for short controls without increasing either hard cap.
                            bool reserved = control && frameBytes <= ControlReserveBytes;
                            int frameLimit = reserved ? MaxQueuedFrames : MaxQueuedFrames - ControlReserveFrames;
                            int byteLimit = reserved ? MaxQueuedBytes : MaxQueuedBytes - ControlReserveBytes;
                            int framesQueued = _outgoing.Count + _urgentOutgoing.Count + _fastOutgoing.Count;
                            bool overflow = framesQueued + additions > frameLimit
                                || frameBytes + barrierBytes > byteLimit - _queuedSendBytes;
                            // Fast state is newest-wins. Under congestion discard the
                            // oldest unsent position state instead of disconnecting
                            // the reliable command/resource channel.
                            while (fast && overflow && _fastOutgoing.Count > 0)
                            {
                                Outgoing discarded = _fastOutgoing.Dequeue();
                                _queuedSendBytes -= discarded.FrameBytes;
                                framesQueued--;
                                overflow = framesQueued + additions > frameLimit
                                    || frameBytes + barrierBytes > byteLimit - _queuedSendBytes;
                            }
                            if (overflow)
                            {
                                if (fast) accepted = true; // deliberately dropped, never retried
                                else if (disconnectOnOverflow && !heartbeat)
                                    MarkClosedLocked("WebRTC send queue limit exceeded", true);
                            }
                            else
                            {
                                if (barrier) EnqueueFastBarrierLocked(message.Type);
                                Outgoing queued = new Outgoing
                                {
                                    Message = message,
                                    Index = 0,
                                    Chunks = (int)chunksLong,
                                    FrameBytes = frameBytes,
                                    Fast = fast,
                                    Sequence = fast ? NextFastSequenceLocked() : 0U,
                                    Timestamp = fast ? unchecked((ulong)Stopwatch.GetTimestamp()) : 0UL
                                };
                                if (fast) _fastOutgoing.Enqueue(queued);
                                else if (control) _urgentOutgoing.Enqueue(queued);
                                else _outgoing.Enqueue(queued);
                                _queuedSendBytes += frameBytes;
                                if (ping) _pingQueued = true;
                                accepted = true;
                            }
                        }
                    }
                }
            }
            FlushDropNotification();
            return accepted;
        }

        private static ushort AssemblyKey(byte streamId, bool fast)
        {
            return (ushort)((fast ? 0x100 : 0) | streamId);
        }

        private byte NextStreamIdLocked(bool fast)
        {
            // IDs belong to frames that have started sending, not queued frames.
            // This keeps all 256 queue slots usable with a 255-value wire ID.
            for (int attempt = 0; attempt < byte.MaxValue; attempt++)
            {
                byte value;
                if (fast)
                {
                    value = _nextFastStreamId++;
                    if (_nextFastStreamId == 0) _nextFastStreamId = 1;
                }
                else
                {
                    value = _nextReliableStreamId++;
                    if (_nextReliableStreamId == 0) _nextReliableStreamId = 1;
                }
                if (fast ? !UsesStreamId(_fastOutgoing, value)
                    : !UsesStreamId(_outgoing, value) && !UsesStreamId(_urgentOutgoing, value))
                    return value;
            }
            throw new InvalidOperationException("WebRTC outgoing stream id space exhausted");
        }

        private static bool UsesStreamId(Queue<Outgoing> queue, byte value)
        {
            foreach (Outgoing frame in queue)
                if (frame.StreamId == value) return true;
            return false;
        }

        private void EnqueueFastBarrierLocked(byte domain)
        {
            byte type = domain == NetMsg.Groups
                ? NetMsg.FastBarrierGroups : NetMsg.FastBarrierUnits;
            byte[] payload = new NetWriter().I32(unchecked((int)_lastFastSequence)).Build();
            Outgoing barrier = new Outgoing
            {
                Message = new NetMessage(type, payload),
                Index = 0,
                Chunks = 1,
                FrameBytes = 5,
                Fast = false
            };
            _outgoing.Enqueue(barrier);
            _queuedSendBytes += barrier.FrameBytes;
        }

        private uint NextFastSequenceLocked()
        {
            uint value = _nextFastSequence++;
            if (value == 0U || _nextFastSequence == 0U)
            {
                if (_nextFastSequence == 0U) _nextFastSequence = 1U;
                if (value == 0U) value = _nextFastSequence++;
            }
            _lastFastSequence = value;
            return value;
        }

        private static bool IsControlMessage(byte type)
        {
            return type == NetMsg.Hello || type == NetMsg.Welcome
                || type == NetMsg.IdentityChallenge || type == NetMsg.IdentityProof
                || type == NetMsg.Command || type == NetMsg.CmdResult
                || type == NetMsg.Chat || type == NetMsg.ChatReceipt
                || type == NetMsg.Ping || type == NetMsg.Pong
                || type == NetMsg.Bye || type == NetMsg.SaveNotice
                || type == NetMsg.WorldReady;
        }

        // A click may arrive after the session's regular Update. Spend one of
        // this frame's remaining sends without pumping the inbox or bulk stream.
        internal void FlushPlayerInput(int chunks = 1)
        {
            FlushOutgoing(true, chunks, controlOnly: true);
        }

        // HostBroadcast queues state after FinishTick. Send it with this frame's
        // remaining slots, still choosing a late receipt before any world data.
        internal void FlushLateInput(int limit)
        {
            FlushOutgoing(true, limit);
        }

        private void FlushOutgoing(bool frameBudget = false, int limit = MaxChunksPerTick,
            bool controlOnly = false, bool reserveLate = false)
        {
            bool skipBlockedUrgent = false;
            while (limit-- > 0)
            {
                Outgoing frame = null;
                Queue<Outgoing> queue = null;
                IWebRtcDataChannel channel = null;
                byte[] packet = null;
                int packetLength = 0;
                bool fastFrame = false;
                bool sent = false;
                long pingSentAt = 0;
                string sendError = null;
                string fastFailure = null;
                lock (_nativeGate)
                {
                    lock (_gate)
                    {
                        if (_closed || _sendPacket == null) return;
                        if (frameBudget && _remainingChunks <= 0) return;
                        if (controlOnly && _urgentOutgoing.Count == 0) return;
                        bool fastOpen = FastChannelOpenLocked();
                        if (!fastOpen && _fastOutgoing.Count > 0) DropFastOutgoingLocked();
                        if (_urgentOutgoing.Count > 0 && !skipBlockedUrgent)
                        {
                            queue = _urgentOutgoing; channel = _channel;
                        }
                        else if (fastOpen && _fastOutgoing.Count > 0)
                        {
                            queue = _fastOutgoing; channel = _fastChannel;
                        }
                        else
                        {
                            queue = _outgoing; channel = _channel;
                        }
                        if (queue.Count == 0) return;
                        if (reserveLate && _remainingChunks == 1 && queue != _urgentOutgoing) return;
                        if (frameBudget) _remainingChunks--;
                        frame = queue.Peek();
                        fastFrame = frame.Fast;
                        if (frame.StreamId == 0) frame.StreamId = NextStreamIdLocked(fastFrame);
                        int chunkPayload = fastFrame ? _fastChunkPayloadBytes : _chunkPayloadBytes;
                        int header = fastFrame ? FastChunkHeader : ChunkHeader;
                        packet = fastFrame ? _fastSendPacket : _sendPacket;
                        if (chunkPayload <= 0 || packet == null) return;
                        int offset = frame.Index * chunkPayload;
                        int payloadLength = frame.FrameBytes - 1;
                        int take = Math.Min(chunkPayload, frame.FrameBytes - offset);
                        packetLength = header + take;
                        packet[0] = frame.StreamId;
                        packet[1] = (byte)(frame.Index >> 8);
                        packet[2] = (byte)frame.Index;
                        packet[3] = (byte)(frame.Chunks >> 8);
                        packet[4] = (byte)frame.Chunks;
                        for (int i = 0; i < 8; i++)
                            packet[ChunkHeader - 8 + i] = (byte)(_epoch >> ((7 - i) * 8));
                        if (fastFrame)
                        {
                            for (int i = 0; i < 8; i++)
                                packet[ChunkHeader + i] = (byte)(frame.Timestamp >> ((7 - i) * 8));
                            for (int i = 0; i < 4; i++)
                                packet[ChunkHeader + 8 + i] = (byte)(frame.Sequence >> ((3 - i) * 8));
                        }
                        if (offset == 0)
                        {
                            packet[header] = messageType(frame.Message);
                            int copy = Math.Min(take - 1, payloadLength);
                            if (copy > 0)
                                Buffer.BlockCopy(frame.Message.Payload, 0, packet, header + 1, copy);
                        }
                        else
                        {
                            int copy = Math.Min(take, payloadLength - (offset - 1));
                            if (copy > 0)
                                Buffer.BlockCopy(frame.Message.Payload, offset - 1,
                                    packet, header, copy);
                        }
                    }
                    bool open = false;
                    int buffered = 0;
                    if (channel != null)
                        try
                        {
                            open = channel.IsOpen;
                            if (open) buffered = channel.BufferedAmount;
                        }
                        catch (Exception e)
                        {
                            if (fastFrame) fastFailure = "fast channel status: " + e.Message;
                            else sendError = "WebRTC status: " + e.Message;
                        }
                    if (sendError == null && fastFailure == null && !open)
                    {
                        if (fastFrame)
                        {
                            lock (_gate) DropFastOutgoingLocked();
                            continue;
                        }
                        return;
                    }
                    if (sendError == null && fastFailure == null && buffered >= 512 * 1024)
                    {
                        if (fastFrame)
                        {
                            lock (_gate) DropFastOutgoingLocked();
                            continue;
                        }
                        bool canSkipBlockedUrgent = false;
                        lock (_gate)
                            canSkipBlockedUrgent = !controlOnly && queue == _urgentOutgoing
                                && _fastOutgoing.Count > 0 && FastChannelOpenLocked();
                        if (canSkipBlockedUrgent)
                        {
                            skipBlockedUrgent = true;
                            continue;
                        }
                        return;
                    }
                    if (sendError == null && fastFailure == null && packet != null)
                        try
                        {
                            if (frame.Message.Type == NetMsg.Ping && frame.FrameBytes == 3
                                && frame.Index + 1 == frame.Chunks)
                                pingSentAt = Stopwatch.GetTimestamp();
                            sent = channel.TrySend(packet, 0, packetLength);
                        }
                        catch (Exception e)
                        {
                            if (fastFrame) fastFailure = "fast channel send: " + e.Message;
                            else sendError = "WebRTC send: " + e.Message;
                        }
                    if (sendError == null && sent)
                        lock (_gate)
                        {
                            if (_closed || queue.Count == 0) return;
                            Outgoing current = queue.Peek();
                            if (!ReferenceEquals(current, frame)) return;
                            if (++frame.Index >= frame.Chunks)
                            {
                                queue.Dequeue();
                                _queuedSendBytes -= frame.FrameBytes;
                                if (pingSentAt != 0)
                                {
                                    byte[] payload = frame.Message.Payload;
                                    ushort id = (ushort)(payload[0] | (payload[1] << 8));
                                    long expired;
                                    _pings.TryRemove(unchecked((ushort)(id - 16)), out expired);
                                    _pings[id] = pingSentAt;
                                    _pingQueued = false;
                                }
                            }
                        }
                }
                if (fastFailure != null)
                {
                    ModPackLog.Warn("WebRTC fast channel disabled: " + fastFailure);
                    OnFastChannelClosed(fastFailure);
                    continue;
                }
                if (sendError != null) { MarkClosed(sendError, true); return; }
                if (!sent)
                {
                    if (fastFrame)
                    {
                        lock (_gate) DropFastOutgoingLocked();
                        continue;
                    }
                    return;
                }
            }
        }

        private bool FastChannelOpenLocked()
        {
            if (_fastChannel == null || _fastSendPacket == null || _fastChunkPayloadBytes <= 0)
                return false;
            try { return _fastChannel.IsOpen; }
            catch (Exception) { return false; }
        }

        private void DropFastOutgoingLocked()
        {
            while (_fastOutgoing.Count > 0)
                _queuedSendBytes -= _fastOutgoing.Dequeue().FrameBytes;
        }

        private static byte messageType(NetMessage message)
        {
            return (byte)message.Type;
        }

        private void OnChannelMessage(byte[] bytes, int count)
        {
            EnqueueIncoming(bytes, count, false);
        }

        private void OnFastChannelMessage(byte[] bytes, int count)
        {
            EnqueueIncoming(bytes, count, true);
        }

        private void EnqueueIncoming(byte[] bytes, int count, bool fast)
        {
            if (bytes == null || count <= 0 || count > bytes.Length) return;
            lock (_gate)
            {
                if (_closed) return;
                if (_incoming.Count >= MaxPendingIncomingChunks
                    || count > MaxPendingIncomingBytes - _pendingIncomingBytes)
                {
                    if (!fast) MarkClosedLocked("WebRTC receive queue limit exceeded", true);
                    return;
                }
                byte[] copy = new byte[count];
                Buffer.BlockCopy(bytes, 0, copy, 0, count);
                var native = (fast ? _fastChannel : _channel) as LibDataChannelDataChannel;
                long receivedAt = native == null ? 0 : native.MessageReceivedAt;
                _incoming.Enqueue(new Incoming { Bytes = copy, Count = count, Fast = fast,
                    ReceivedAt = receivedAt != 0 ? receivedAt : Stopwatch.GetTimestamp() });
                _pendingIncomingBytes += count;
            }
            FlushDropNotification();
        }

        private void OnChannelClosed(string reason)
        {
            string detail = string.IsNullOrEmpty(reason)
                ? "WebRTC data channel closed" : "WebRTC data channel closed: " + reason;
            var native = _channel as LibDataChannelDataChannel;
            lock (_gate) MarkClosedLocked(detail, native != null && native.Faulted);
            // A synchronous drop handler can join the worker that needs _nativeGate
            // to dispose this channel. PumpIncoming notifies after releasing it.
            if (native == null || !Monitor.IsEntered(_nativeGate)) FlushDropNotification();
        }

        private void OnFastChannelClosed(string reason)
        {
            IWebRtcDataChannel fast;
            lock (_gate)
            {
                fast = _fastChannel;
                _fastChannel = null;
                _fastSendPacket = null;
                _fastChunkPayloadBytes = 0;
                while (_fastOutgoing.Count > 0)
                {
                    Outgoing frame = _fastOutgoing.Dequeue();
                    _queuedSendBytes -= frame.FrameBytes;
                }
                foreach (KeyValuePair<ushort, Assembly> entry in _assemblies)
                {
                    if (entry.Value == null || !entry.Value.Fast) continue;
                    _assemblyBytes -= entry.Value.Bytes;
                    _bufferedBytes -= entry.Value.Bytes;
                }
                var expired = new List<ushort>();
                foreach (KeyValuePair<ushort, Assembly> entry in _assemblies)
                    if (entry.Value != null && entry.Value.Fast) expired.Add(entry.Key);
                for (int i = 0; i < expired.Count; i++) _assemblies.Remove(expired[i]);
            }
            if (fast != null)
            {
                try { fast.Message -= OnFastChannelMessage; } catch (Exception) { }
                try { fast.ClosedEvent -= OnFastChannelClosed; } catch (Exception) { }
                try { fast.Dispose(); } catch (Exception) { }
            }
        }

        public void Tick(float unscaledDt)
        {
            PumpIncoming();
            FinishTick(unscaledDt);
        }

        // NetSession dispatches between these two phases, so a command can be
        // received and acknowledged without waiting for another Unity update.
        internal void PumpIncoming() { PumpIncoming(0, beginFrame: true); }

        // Only the first poll replenishes the budgets. Input windows poll the
        // reliable channel; the regular poll also drives the fast channel once.
        internal void PumpIncoming(int inputLimit, bool beginFrame = false)
        {
            if ((_closed && !_draining) || Volatile.Read(ref _disposed) != 0) return;
            if (beginFrame)
            {
                _remainingChunks = MaxChunksPerTick;
                _incomingLeft = 256;
            }
            else if (_incomingLeft <= 0) return;
            IWebRtcDataChannelPump pump = _channel as IWebRtcDataChannelPump;
            if (!_closed && pump != null)
            {
                lock (_nativeGate)
                {
                    if (_closed || Volatile.Read(ref _disposed) != 0) return;
                    if (pump is LibDataChannelDataChannel native)
                    {
                        if (beginFrame) native.BeginFrame();
                        native.DrainEvents(inputLimit > 0 ? inputLimit : _incomingLeft);
                    }
                    else pump.Tick();
                }
                if (_closed) FlushDropNotification();
            }
            if (inputLimit > 0 || _closed)
            {
                DrainIncoming(inputLimit > 0 ? inputLimit : _incomingLeft);
                return;
            }
            IWebRtcDataChannel fastPump;
            lock (_gate) fastPump = _fastChannel;
            IWebRtcDataChannelPump fast = fastPump as IWebRtcDataChannelPump;
            if (fast != null)
                lock (_nativeGate)
                {
                    if (_closed || Volatile.Read(ref _disposed) != 0
                        || !ReferenceEquals(_fastChannel, fastPump)) return;
                    fast.Tick();
                }
            if (_closed) return;
            DrainIncoming(_incomingLeft);
        }

        internal void FinishTick(float unscaledDt, bool reserveLate = false)
        {
            if (_closed || Volatile.Read(ref _disposed) != 0) return;
            ExpireAssemblies(unscaledDt);
            if (NetCadence.Due(ref _pingElapsed, unscaledDt, PingInterval))
            {
                ushort id = unchecked((ushort)(_pingId + 1));
                if (TrySend(NetMessage.Ping(id))) _pingId = id;
            }
            FlushOutgoing(true, reserveLate: reserveLate);
        }

        private void DrainIncoming(int limit)
        {
            while (_incomingLeft > 0 && limit-- > 0)
            {
                Incoming packet;
                lock (_gate)
                {
                    if (_incoming.Count == 0) break;
                    // A live burst can decode faster than NetSession dispatches it.
                    // Leave chunks in the bounded input queue until a whole frame fits.
                    if (_queuedMessages >= MaxQueuedMessages
                        || _queuedMessageBytes > MaxQueuedMessageBytes - MaxFrameBytes) break;
                    packet = _incoming.Dequeue();
                    _pendingIncomingBytes -= packet.Count;
                }
                _incomingLeft--;
                bool keepGoing = ConsumeChunk(packet.Bytes, packet.Count, packet.Fast, packet.ReceivedAt);
                FlushDropNotification();
                if (!keepGoing) break;
            }
            if (_draining)
                lock (_gate)
                    if (_incoming.Count == 0) ClearFragmentsLocked();
        }

        private bool ConsumeChunk(byte[] packet, int length, bool fast, long receivedAt)
        {
            int header = fast ? FastChunkHeader : ChunkHeader;
            int chunkPayload = fast ? _fastChunkPayloadBytes : _chunkPayloadBytes;
            if (length <= header || chunkPayload <= 0)
            {
                if (fast) return true;
                MarkClosed("WebRTC fragment is missing its chunk header or body", true);
                return false;
            }
            ulong epoch = 0;
            for (int i = 5; i < ChunkHeader; i++)
                epoch = (epoch << 8) | packet[i];
            if (epoch != _epoch)
            {
                if (fast) return true;
                MarkClosed("WebRTC connection epoch mismatch", true);
                return false;
            }
            ulong timestamp = 0UL;
            uint sequence = 0U;
            if (fast)
            {
                for (int i = ChunkHeader; i < ChunkHeader + 8; i++)
                    timestamp = (timestamp << 8) | packet[i];
                for (int i = ChunkHeader + 8; i < FastChunkHeader; i++)
                    sequence = (sequence << 8) | packet[i];
                if (timestamp == 0UL || sequence == 0U) return true;
            }
            byte streamId = packet[0];
            int index = (packet[1] << 8) | packet[2];
            int count = (packet[3] << 8) | packet[4];
            int maxChunks = (int)Math.Min(ushort.MaxValue,
                (MaxFrameBytes + (long)chunkPayload - 1L) / chunkPayload);
            if (streamId == 0 || count <= 0 || count > maxChunks || index < 0 || index >= count)
            {
                if (fast) return true;
                MarkClosed("WebRTC chunk index/count is invalid", true);
                return false;
            }
            int take = length - header;
            if (take > chunkPayload
                || (index < count - 1 && take != chunkPayload)
                || (fast && count != 1))
            {
                if (fast) return true;
                MarkClosed("WebRTC chunk size is invalid", true);
                return false;
            }
            ushort assemblyKey = AssemblyKey(streamId, fast);

            bool result = true;
            lock (_gate)
            {
                if (_closed && !_draining) result = false;
                else
                {
                Assembly assembly;
                if (!_assemblies.TryGetValue(assemblyKey, out assembly))
                {
                    if (_assemblies.Count >= MaxAssemblies)
                    {
                        if (!fast)
                        {
                            MarkClosedLocked("WebRTC reassembly count limit exceeded", true);
                            result = false;
                            assembly = null;
                        }
                        else if (!EvictOldestFastAssemblyLocked())
                        {
                            result = false;
                            assembly = null;
                        }
                        else
                        {
                            assembly = new Assembly
                            {
                                Count = count, Chunks = new byte[count][], Fast = true,
                                Sequence = sequence, Timestamp = timestamp, FirstAt = Stopwatch.GetTimestamp()
                            };
                            _assemblies.Add(assemblyKey, assembly);
                        }
                    }
                    else
                    {
                        assembly = new Assembly
                        {
                            Count = count, Chunks = new byte[count][], Fast = fast,
                            Sequence = sequence, Timestamp = timestamp, FirstAt = Stopwatch.GetTimestamp()
                        };
                        _assemblies.Add(assemblyKey, assembly);
                    }
                }
                else if (assembly.Count != count || assembly.Fast != fast
                    || assembly.Sequence != sequence || assembly.Timestamp != timestamp)
                {
                    if (fast)
                    {
                        RemoveAssemblyLocked(assemblyKey, assembly);
                        result = false;
                        assembly = null;
                    }
                    else
                    {
                        MarkClosedLocked("WebRTC chunk count changed for an active frame", true);
                        result = false;
                        assembly = null;
                    }
                }
                if (result && assembly.Chunks[index] != null) result = true;
                else if (result && (take > MaxFrameBytes - assembly.Bytes
                    || take > MaxBufferedBytes - _assemblyBytes))
                {
                    if (fast) RemoveAssemblyLocked(assemblyKey, assembly);
                    else MarkClosedLocked("WebRTC reassembly byte limit exceeded", true);
                    result = false;
                }
                else if (result)
                {
                    byte[] slice = new byte[take];
                    Buffer.BlockCopy(packet, header, slice, 0, take);
                    assembly.Chunks[index] = slice;
                    assembly.Bytes += take;
                    assembly.Have++;
                    assembly.Idle = 0f;
                    assembly.Progressed = true;
                    _assemblyBytes += take;
                    _bufferedBytes += take;
                    unchecked { _receiveRevision++; }
                    if (assembly.Have < assembly.Count) result = true;
                    else if (assembly.Chunks[0] == null || assembly.Bytes < 1
                        || assembly.Bytes > MaxFrameBytes)
                    {
                        if (fast) RemoveAssemblyLocked(assemblyKey, assembly);
                        else MarkClosedLocked("WebRTC completed frame is invalid", true);
                        result = false;
                    }
                    else if (_queuedMessages >= MaxQueuedMessages
                        || assembly.Bytes > MaxQueuedMessageBytes - _queuedMessageBytes)
                    {
                        if (fast) RemoveAssemblyLocked(assemblyKey, assembly);
                        else MarkClosedLocked("WebRTC receive queue limit exceeded", true);
                        result = false;
                    }
                    else
                    {
                        byte type = assembly.Chunks[0][0];
                        byte[] payload = new byte[assembly.Bytes - 1];
                        int at = 0;
                        for (int i = 0; i < assembly.Chunks.Length; i++)
                        {
                            byte[] part = assembly.Chunks[i];
                            if (part == null)
                            {
                                if (fast) RemoveAssemblyLocked(assemblyKey, assembly);
                                else MarkClosedLocked("WebRTC reassembly is incomplete", true);
                                result = false;
                                break;
                            }
                            int skip = i == 0 ? 1 : 0;
                            int copy = part.Length - skip;
                            if (copy > 0) Buffer.BlockCopy(part, skip, payload, at, copy);
                            at += copy;
                        }
                        if (result)
                        {
                            _assemblies.Remove(assemblyKey);
                            _assemblyBytes -= assembly.Bytes;
                            NetMessage message = new NetMessage(type, payload);
                            if (type == NetMsg.Command || type == NetMsg.CmdResult || type == NetMsg.Clock || type == NetMsg.Pong)
                                message.ReceivedAt = receivedAt;
                            bool deliver = true;
                            if (assembly.Fast)
                            {
                                if (type == NetMsg.FastBarrierGroups
                                    || type == NetMsg.FastBarrierUnits)
                                {
                                    _bufferedBytes -= assembly.Bytes;
                                    deliver = false;
                                }
                                else
                                {
                                    message.FastSequence = assembly.Sequence;
                                    message.FastTimestamp = assembly.Timestamp;
                                }
                            }
                            else if (type == NetMsg.FastBarrierGroups || type == NetMsg.FastBarrierUnits)
                            {
                                if (payload.Length != 4)
                                {
                                    MarkClosedLocked("WebRTC fast barrier is malformed", true);
                                    result = false;
                                    deliver = false;
                                }
                                else
                                {
                                    uint watermark = unchecked((uint)new NetReader(payload).I32());
                                    if (type == NetMsg.FastBarrierGroups) _groupsFastWatermark = watermark;
                                    else _unitsFastWatermark = watermark;
                                    _bufferedBytes -= assembly.Bytes;
                                    deliver = false;
                                }
                            }
                            else if (type == NetMsg.Groups || type == NetMsg.Units)
                            {
                                message.FastWatermark = type == NetMsg.Groups
                                    ? _groupsFastWatermark : _unitsFastWatermark;
                            }
                            if (deliver)
                            {
                                _inbox.Enqueue(message);
                                _queuedMessages++;
                                _queuedMessageBytes += assembly.Bytes;
                            }
                        }
                    }
                }

                }
            }
            FlushDropNotification();
            return result;
        }

        private void FlushDropNotification()
        {
            Action<string> handler = null;
            string reason = "";
            lock (_gate)
            {
                if (!_closed || _dropNotified) return;
                _dropNotified = true;
                handler = _onDropped;
                _onDropped = null;
                reason = _lastError;
            }
            if (handler != null) handler(reason);
        }

        private void ExpireAssemblies(float unscaledDt)
        {
            List<ushort> expired = null;
            lock (_gate)
            {
                if (_assemblies.Count == 0) return;
                long now = Stopwatch.GetTimestamp();
                foreach (KeyValuePair<ushort, Assembly> entry in _assemblies)
                {
                    Assembly assembly = entry.Value;
                    if (assembly.Fast)
                    {
                        if (now - assembly.FirstAt
                            < (long)(FastReassemblyTimeout * (double)Stopwatch.Frequency)) continue;
                        if (expired == null) expired = new List<ushort>();
                        expired.Add(entry.Key);
                        continue;
                    }
                    if (assembly.Progressed) { assembly.Progressed = false; continue; }
                    assembly.Idle += unscaledDt;
                    if (assembly.Idle < ReassemblyTimeout) continue;
                    if (expired == null) expired = new List<ushort>();
                    expired.Add(entry.Key);
                }
                if (expired == null) return;
                for (int i = 0; i < expired.Count; i++)
                {
                    Assembly assembly;
                    if (!_assemblies.TryGetValue(expired[i], out assembly)) continue;
                    _assemblies.Remove(expired[i]);
                    _assemblyBytes -= assembly.Bytes;
                    _bufferedBytes -= assembly.Bytes;
                }
            }
        }

        private void RemoveAssemblyLocked(ushort assemblyKey, Assembly assembly)
        {
            if (assembly == null) return;
            Assembly current;
            if (!_assemblies.TryGetValue(assemblyKey, out current)
                || !ReferenceEquals(current, assembly)) return;
            _assemblies.Remove(assemblyKey);
            _assemblyBytes -= assembly.Bytes;
            _bufferedBytes -= assembly.Bytes;
        }

        private bool EvictOldestFastAssemblyLocked()
        {
            ushort oldestId = 0;
            Assembly oldest = null;
            foreach (KeyValuePair<ushort, Assembly> entry in _assemblies)
            {
                Assembly candidate = entry.Value;
                if (candidate == null || !candidate.Fast) continue;
                if (oldest == null || candidate.FirstAt < oldest.FirstAt)
                {
                    oldest = candidate;
                    oldestId = entry.Key;
                }
            }
            if (oldest == null) return false;
            RemoveAssemblyLocked(oldestId, oldest);
            return true;
        }

        bool INetOrderedInbox.TryPeek(out NetMessage message) { return _inbox.TryPeek(out message); }

        public bool TryReceive(out NetMessage message)
        {
            lock (_gate)
            {
                if (!_inbox.TryDequeue(out message)) return false;
                int bytes = (message.Payload == null ? 0 : message.Payload.Length) + 1;
                _queuedMessages--;
                _queuedMessageBytes -= bytes;
                _bufferedBytes -= bytes;
            }
            if (message.Type == NetMsg.Pong) _roundTrips.ReceivePong(_pings, message);
            return true;
        }

        public void OnPong(ushort id)
        {
            _roundTrips.RecordPong(_pings, id, Stopwatch.GetTimestamp());
        }

        public void Abort(string reason)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            MarkClosed(reason ?? "WebRTC transport aborted", true);
            lock (_nativeGate)
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                try { _channel.Close(); } catch (Exception) { }
                IWebRtcDataChannel fast = _fastChannel;
                if (fast != null) try { fast.Close(); } catch (Exception) { }
            }
        }

        /// <summary>
        /// Send the queued Bye ahead of older game traffic, then close only after the
        /// native channel has had a short bounded opportunity to transmit it.
        /// </summary>
        public void CloseAfterFlush()
        {
            if (Interlocked.Exchange(ref _closeAfterFlushStarted, 1) != 0) return;
            if (Volatile.Read(ref _disposed) != 0) return;

            bool hasBye = false;
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                if (_closed)
                {
                    // Fall through to immediate disposal outside the lock.
                }
                else
                {
                    Outgoing bye = null;
                    foreach (Outgoing frame in _outgoing)
                        if (frame.Message != null && frame.Message.Type == NetMsg.Bye) bye = frame;
                    foreach (Outgoing frame in _urgentOutgoing)
                        if (frame.Message != null && frame.Message.Type == NetMsg.Bye) bye = frame;
                    _outgoing.Clear();
                    _urgentOutgoing.Clear();
                    _fastOutgoing.Clear();
                    _queuedSendBytes = 0;
                    if (bye != null)
                    {
                        _urgentOutgoing.Enqueue(bye);
                        _queuedSendBytes = bye.FrameBytes;
                        hasBye = true;
                    }
                    Volatile.Write(ref _closing, 1);
                    _closeFlushStartedAt = Stopwatch.GetTimestamp();
                }
            }

            if (!hasBye)
            {
                Dispose();
                return;
            }

            // A control frame is small enough for this first pass in normal operation.
            // A bounded timer finishes larger/backpressured queues without blocking Unity.
            FlushOutgoing();
            bool disposeNow = false;
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                if (_closed)
                {
                    disposeNow = true;
                }
                else
                {
                    if (_outgoing.Count == 0 && _urgentOutgoing.Count == 0)
                        _closeFlushSentAt = Stopwatch.GetTimestamp();
                    try
                    {
                        _closeTimer = new Timer(ContinueCloseAfterFlush, null,
                            CloseFlushPollMs, CloseFlushPollMs);
                    }
                    catch (Exception) { disposeNow = true; }
                }
            }
            if (disposeNow)
            {
                Dispose();
                return;
            }
        }

        private void ContinueCloseAfterFlush(object state)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            FlushOutgoing();

            bool dispose = false;
            long now = Stopwatch.GetTimestamp();
            lock (_gate)
            {
                if (_closed)
                {
                    dispose = true;
                }
                else if (_outgoing.Count == 0 && _urgentOutgoing.Count == 0)
                {
                    if (_closeFlushSentAt == 0L)
                        _closeFlushSentAt = now;
                    long graceTicks = CloseDeliveryGraceMs * Stopwatch.Frequency / 1000;
                    dispose = now - _closeFlushSentAt >= graceTicks;
                }
                else
                {
                    long timeoutTicks = CloseFlushTimeoutMs * Stopwatch.Frequency / 1000;
                    dispose = now - _closeFlushStartedAt >= timeoutTicks;
                }
            }
            if (dispose) Dispose();
        }

        public static byte[] BuildTestChunk(byte streamId, ushort index, ushort count,
                                             ulong epoch, byte[] body)
        {
            int bodyLength = body == null ? 0 : body.Length;
            byte[] packet = new byte[ChunkHeader + bodyLength];
            packet[0] = streamId;
            packet[1] = (byte)(index >> 8);
            packet[2] = (byte)index;
            packet[3] = (byte)(count >> 8);
            packet[4] = (byte)count;
            for (int i = 0; i < 8; i++)
                packet[ChunkHeader - 8 + i] = (byte)(epoch >> ((7 - i) * 8));
            if (bodyLength > 0) Buffer.BlockCopy(body, 0, packet, ChunkHeader, bodyLength);
            return packet;
        }

        private void MarkClosed(string reason, bool discardPending)
        {
            lock (_gate) MarkClosedLocked(reason, discardPending);
            FlushDropNotification();
        }

        private void MarkClosedLocked(string reason, bool discardPending)
        {
            if (!_closed)
            {
                _closed = true;
                _lastError = reason ?? "WebRTC link closed";
                _outgoing.Clear();
                _urgentOutgoing.Clear();
                _fastOutgoing.Clear();
                _queuedSendBytes = 0;
            }
            else if (!discardPending) return;
            // Native Message and Closed callbacks may be delivered in one pump.
            // Notify immediately, but keep fragments preceding a clean EOF in FIFO.
            _draining = !discardPending && _incoming.Count != 0;
            if (!_draining) ClearFragmentsLocked();
            if (discardPending)
            {
                NetMessage message;
                while (_inbox.TryDequeue(out message)) { }
                _queuedMessages = 0;
                _queuedMessageBytes = 0;
                _bufferedBytes = 0;
            }
        }

        private void ClearFragmentsLocked()
        {
            _draining = false;
            _assemblies.Clear();
            _assemblyBytes = 0;
            _incoming.Clear();
            _pendingIncomingBytes = 0;
            _bufferedBytes = _queuedMessageBytes;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Timer closeTimer;
            lock (_gate)
            {
                closeTimer = _closeTimer;
                _closeTimer = null;
                _closed = true;
                _outgoing.Clear();
                _urgentOutgoing.Clear();
                _fastOutgoing.Clear();
                _queuedSendBytes = 0;
                ClearFragmentsLocked();
                NetMessage message;
                while (_inbox.TryDequeue(out message)) { }
                _queuedMessages = 0;
                _queuedMessageBytes = 0;
                _bufferedBytes = 0;
                _onDropped = null;
            }
            IWebRtcDataChannel fast = _fastChannel;
            _fastChannel = null;
            try { _channel.Message -= OnChannelMessage; } catch (Exception) { }
            try { _channel.ClosedEvent -= OnChannelClosed; } catch (Exception) { }
            if (fast != null)
            {
                try { fast.Message -= OnFastChannelMessage; } catch (Exception) { }
                try { fast.ClosedEvent -= OnFastChannelClosed; } catch (Exception) { }
            }
            lock (_nativeGate)
            {
                try { _channel.Close(); } catch (Exception) { }
                try { _channel.Dispose(); } catch (Exception) { }
                if (fast != null)
                {
                    try { fast.Close(); } catch (Exception) { }
                    try { fast.Dispose(); } catch (Exception) { }
                }
            }
            if (closeTimer != null) closeTimer.Dispose();
            Action<WebRtcDataChannelLink> released = Released;
            if (released != null)
                try { released(this); }
                catch (Exception) { }
        }
    }
}
