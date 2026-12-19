using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace IFZ.ModPack
{
    /// <summary>
    /// The native adapter owns WebRTC signalling and ICE. This boundary deliberately exposes
    /// only a reliable, ordered byte-message channel so transport state stays replaceable.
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
        INetReceiveProgress, INetTransportInfo
    {
        public const int MaxFrameBytes = 8 * 1024 * 1024;
        public const ulong ProtocolEpoch = 0x49465A5745425231UL;
        internal const int ChunkHeader = 13;
        private const int MaxChunkPayloadBytes = 16 * 1024;
        private const int MaxQueuedMessages = 1024;
        private const int MaxQueuedMessageBytes = 16 * 1024 * 1024;
        private const int MaxPendingIncomingChunks = 4096;
        private const int MaxPendingIncomingBytes = 16 * 1024 * 1024;
        private const int MaxAssemblies = 64;
        private const int MaxBufferedBytes = 16 * 1024 * 1024;
        private const int MaxQueuedFrames = 256;
        private const int MaxQueuedBytes = 16 * 1024 * 1024;
        private const int MaxChunksPerTick = 32;
        private const float PingInterval = 1f;
        private const float ReassemblyTimeout = 15f;
        private const int CloseFlushTimeoutMs = 1000;
        private const int CloseDeliveryGraceMs = 150;
        private const int CloseFlushPollMs = 20;

        private sealed class Incoming
        {
            public byte[] Bytes;
            public int Count;
        }

        private sealed class Outgoing
        {
            public NetMessage Message;
            public byte StreamId;
            public int Index;
            public int Chunks;
            public int FrameBytes;
        }

        private sealed class Assembly
        {
            public int Count;
            public int Have;
            public int Bytes;
            public byte[][] Chunks;
            public float Idle;
            public bool Progressed;
        }

        private readonly IWebRtcDataChannel _channel;
        private readonly ulong _epoch;
        private readonly int _chunkPayloadBytes;
        private volatile string _candidateType;
        private readonly Queue<Incoming> _incoming = new Queue<Incoming>();
        private readonly Queue<Outgoing> _outgoing = new Queue<Outgoing>();
        private readonly Queue<Outgoing> _urgentOutgoing = new Queue<Outgoing>();
        private readonly Dictionary<byte, Assembly> _assemblies = new Dictionary<byte, Assembly>();
        private readonly ConcurrentQueue<NetMessage> _inbox = new ConcurrentQueue<NetMessage>();
        private readonly ConcurrentDictionary<ushort, long> _pings =
            new ConcurrentDictionary<ushort, long>();
        private readonly object _gate = new object();
        private readonly object _nativeGate = new object();
        private readonly byte[] _sendPacket;
        private int _pendingIncomingBytes;
        private int _assemblyBytes;
        private int _bufferedBytes;
        private int _queuedMessageBytes;
        private int _queuedMessages;
        private int _queuedSendBytes;
        private int _receiveRevision;
        private byte _nextStreamId = 1;
        private float _pingCountdown;
        private ushort _pingId;
        private float _rttMs = -1f;
        private volatile bool _closed;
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
        {
            if (channel == null) throw new ArgumentNullException("channel");
            if (epoch == 0UL) throw new ArgumentException("WebRTC connection epoch must be non-zero", "epoch");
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
            _pingCountdown = PingInterval;
            _channel.Message += OnChannelMessage;
            _channel.ClosedEvent += OnChannelClosed;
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
        public float RttMs { get { return _rttMs; } }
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
        public bool HasPendingMessages { get { return !_inbox.IsEmpty || HasCompletedAssembly(); } }
        public int PendingFrameCount { get { lock (_gate) return _outgoing.Count + _urgentOutgoing.Count; } }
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
                        long chunksLong = (frameLong + _chunkPayloadBytes - 1L) / _chunkPayloadBytes;
                        if (chunksLong > ushort.MaxValue)
                            MarkClosedLocked("WebRTC send frame has too many chunks", true);
                        else
                        {
                            bool overflow = _outgoing.Count + _urgentOutgoing.Count >= MaxQueuedFrames
                                || (_queuedSendBytes > 0 && frameBytes > MaxQueuedBytes - _queuedSendBytes);
                            if (overflow)
                            {
                                if (disconnectOnOverflow)
                                    MarkClosedLocked("WebRTC send queue limit exceeded", true);
                            }
                            else
                            {
                                byte id;
                                do
                                {
                                    id = _nextStreamId++;
                                    if (_nextStreamId == 0) _nextStreamId = 1;
                                } while (_assemblies.ContainsKey(id));
                                Outgoing queued = new Outgoing
                                {
                                    Message = message,
                                    StreamId = id,
                                    Index = 0,
                                    Chunks = (int)chunksLong,
                                    FrameBytes = frameBytes
                                };
                                if (IsControlMessage(message.Type)) _urgentOutgoing.Enqueue(queued);
                                else _outgoing.Enqueue(queued);
                                _queuedSendBytes += frameBytes;
                                accepted = true;
                            }
                        }
                    }
                }
            }
            FlushDropNotification();
            return accepted;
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

        private void FlushOutgoing()
        {
            int chunks = 0;
            while (chunks < MaxChunksPerTick)
            {
                Outgoing frame = null;
                Queue<Outgoing> queue = null;
                byte[] packet = null;
                int packetLength = 0;
                bool sent = false;
                string sendError = null;
                lock (_nativeGate)
                {
                    bool open = false;
                    int buffered = 0;
                    try
                    {
                        open = _channel.IsOpen;
                        if (open) buffered = _channel.BufferedAmount;
                    }
                    catch (Exception e) { sendError = "WebRTC status: " + e.Message; }
                    if (sendError == null && (!open || buffered >= 512 * 1024)) return;
                    if (sendError == null)
                    {
                        lock (_gate)
                        {
                            if (_closed || _sendPacket == null) return;
                            queue = _urgentOutgoing.Count > 0 ? _urgentOutgoing : _outgoing;
                            if (queue.Count == 0) return;
                            frame = queue.Peek();
                            int offset = frame.Index * _chunkPayloadBytes;
                            int payloadLength = frame.FrameBytes - 1;
                            int take = Math.Min(_chunkPayloadBytes, frame.FrameBytes - offset);
                            packetLength = ChunkHeader + take;
                            packet = _sendPacket;
                            packet[0] = frame.StreamId;
                            packet[1] = (byte)(frame.Index >> 8);
                            packet[2] = (byte)frame.Index;
                            packet[3] = (byte)(frame.Chunks >> 8);
                            packet[4] = (byte)frame.Chunks;
                            for (int i = 0; i < 8; i++)
                                packet[ChunkHeader - 8 + i] = (byte)(_epoch >> ((7 - i) * 8));
                            if (offset == 0)
                            {
                                packet[ChunkHeader] = messageType(frame.Message);
                                int copy = Math.Min(take - 1, payloadLength);
                                if (copy > 0)
                                    Buffer.BlockCopy(frame.Message.Payload, 0, packet, ChunkHeader + 1, copy);
                            }
                            else
                            {
                                int copy = Math.Min(take, payloadLength - (offset - 1));
                                if (copy > 0)
                                    Buffer.BlockCopy(frame.Message.Payload, offset - 1,
                                        packet, ChunkHeader, copy);
                            }
                        }
                        if (packet != null)
                            try { sent = _channel.TrySend(packet, 0, packetLength); }
                            catch (Exception e) { sendError = "WebRTC send: " + e.Message; }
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
                            }
                        }
                }
                if (sendError != null) { MarkClosed(sendError, true); return; }
                if (!sent) return;
                chunks++;
            }
        }

        private static byte messageType(NetMessage message)
        {
            return (byte)message.Type;
        }

        private void OnChannelMessage(byte[] bytes, int count)
        {
            if (bytes == null || count <= 0 || count > bytes.Length) return;
            lock (_gate)
            {
                if (_closed) return;
                if (_incoming.Count >= MaxPendingIncomingChunks
                    || count > MaxPendingIncomingBytes - _pendingIncomingBytes)
                {
                    MarkClosedLocked("WebRTC receive queue limit exceeded", true);
                    return;
                }
                byte[] copy = new byte[count];
                Buffer.BlockCopy(bytes, 0, copy, 0, count);
                _incoming.Enqueue(new Incoming { Bytes = copy, Count = count });
                _pendingIncomingBytes += count;
            }
            FlushDropNotification();
        }

        private void OnChannelClosed(string reason)
        {
            string detail = string.IsNullOrEmpty(reason)
                ? "WebRTC data channel closed" : "WebRTC data channel closed: " + reason;
            if (!detail.ToLowerInvariant().Contains("closed"))
                detail += " (closed)";
            MarkClosed(detail, false);
        }

        public void Tick(float unscaledDt)
        {
            if (_closed || Volatile.Read(ref _disposed) != 0) return;
            IWebRtcDataChannelPump pump = _channel as IWebRtcDataChannelPump;
            if (pump != null)
                lock (_nativeGate)
                {
                    if (_closed || Volatile.Read(ref _disposed) != 0) return;
                    pump.Tick();
                }
            if (_closed) return;
            DrainIncoming();
            if (_closed) return;
            FlushOutgoing();
            if (_closed) return;
            ExpireAssemblies(unscaledDt);
            _pingCountdown -= unscaledDt;
            if (_pingCountdown <= 0f)
            {
                _pingCountdown = PingInterval;
                ushort id = ++_pingId;
                _pings[id] = Stopwatch.GetTimestamp();
                Send(NetMessage.Ping(id));
            }
        }

        private void DrainIncoming()
        {
            int drained = 0;
            while (drained < 256)
            {
                Incoming packet;
                lock (_gate)
                {
                    if (_closed || _incoming.Count == 0) return;
                    packet = _incoming.Dequeue();
                    _pendingIncomingBytes -= packet.Count;
                }
                drained++;
                bool keepGoing = ConsumeChunk(packet.Bytes, packet.Count);
                FlushDropNotification();
                if (!keepGoing) return;
            }
        }

        private bool ConsumeChunk(byte[] packet, int length)
        {
            if (length <= ChunkHeader)
            {
                MarkClosed("WebRTC fragment is missing its chunk header or body", true);
                return false;
            }
            ulong epoch = 0;
            for (int i = 5; i < ChunkHeader; i++)
                epoch = (epoch << 8) | packet[i];
            if (epoch != _epoch)
            {
                MarkClosed("WebRTC connection epoch mismatch", true);
                return false;
            }
            byte streamId = packet[0];
            int index = (packet[1] << 8) | packet[2];
            int count = (packet[3] << 8) | packet[4];
            int maxChunks = (int)Math.Min(ushort.MaxValue,
                (MaxFrameBytes + (long)_chunkPayloadBytes - 1L) / _chunkPayloadBytes);
            if (streamId == 0 || count <= 0 || count > maxChunks || index < 0 || index >= count)
            {
                MarkClosed("WebRTC chunk index/count is invalid", true);
                return false;
            }
            int take = length - ChunkHeader;
            if (take > _chunkPayloadBytes
                || (index < count - 1 && take != _chunkPayloadBytes))
            {
                MarkClosed("WebRTC chunk size is invalid", true);
                return false;
            }

            bool result = true;
            lock (_gate)
            {
                if (_closed) result = false;
                else
                {
                Assembly assembly;
                if (!_assemblies.TryGetValue(streamId, out assembly))
                {
                    if (_assemblies.Count >= MaxAssemblies)
                    {
                        MarkClosedLocked("WebRTC reassembly count limit exceeded", true);
                        result = false;
                        assembly = null;
                    }
                    else
                    {
                        assembly = new Assembly { Count = count, Chunks = new byte[count][] };
                        _assemblies.Add(streamId, assembly);
                    }
                }
                else if (assembly.Count != count)
                {
                    MarkClosedLocked("WebRTC chunk count changed for an active frame", true);
                    result = false;
                    assembly = null;
                }
                if (result && assembly.Chunks[index] != null) result = true;
                else if (result && (take > MaxFrameBytes - assembly.Bytes
                    || take > MaxBufferedBytes - _assemblyBytes))
                {
                    MarkClosedLocked("WebRTC reassembly byte limit exceeded", true);
                    result = false;
                }
                else if (result)
                {
                    byte[] slice = new byte[take];
                    Buffer.BlockCopy(packet, ChunkHeader, slice, 0, take);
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
                        MarkClosedLocked("WebRTC completed frame is invalid", true);
                        result = false;
                    }
                    else if (_queuedMessages >= MaxQueuedMessages
                        || assembly.Bytes > MaxQueuedMessageBytes - _queuedMessageBytes)
                    {
                        MarkClosedLocked("WebRTC receive queue limit exceeded", true);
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
                                MarkClosedLocked("WebRTC reassembly is incomplete", true);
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
                            _assemblies.Remove(streamId);
                            _assemblyBytes -= assembly.Bytes;
                            _inbox.Enqueue(new NetMessage(type, payload));
                            _queuedMessages++;
                            _queuedMessageBytes += assembly.Bytes;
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

        private bool HasCompletedAssembly()
        {
            lock (_gate)
            {
                foreach (Assembly assembly in _assemblies.Values)
                    if (assembly.Have == assembly.Count) return true;
            }
            return false;
        }

        private void ExpireAssemblies(float unscaledDt)
        {
            List<byte> expired = null;
            lock (_gate)
            {
                if (_assemblies.Count == 0) return;
                foreach (KeyValuePair<byte, Assembly> entry in _assemblies)
                {
                    Assembly assembly = entry.Value;
                    if (assembly.Progressed) { assembly.Progressed = false; continue; }
                    assembly.Idle += unscaledDt;
                    if (assembly.Idle < ReassemblyTimeout) continue;
                    if (expired == null) expired = new List<byte>();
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

        public bool TryReceive(out NetMessage message)
        {
            if (!_inbox.TryDequeue(out message)) return false;
            int bytes = (message.Payload == null ? 0 : message.Payload.Length) + 1;
            lock (_gate)
            {
                _queuedMessages--;
                _queuedMessageBytes -= bytes;
                _bufferedBytes -= bytes;
            }
            return true;
        }

        public void OnPong(ushort id)
        {
            long sent;
            if (!_pings.TryRemove(id, out sent)) return;
            float ms = (float)((Stopwatch.GetTimestamp() - sent) * 1000d / Stopwatch.Frequency);
            if (_rttMs < 0f) _rttMs = ms;
            else _rttMs = _rttMs * 0.8f + ms * 0.2f;
        }

        public void Abort(string reason)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            MarkClosed(reason ?? "WebRTC transport aborted", true);
            lock (_nativeGate)
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                try { _channel.Close(); } catch (Exception) { }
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
            lock (_gate)
            {
                if (_closed) return;
                MarkClosedLocked(reason, discardPending);
            }
            FlushDropNotification();
        }

        private void MarkClosedLocked(string reason, bool discardPending)
        {
            if (_closed) return;
            _closed = true;
            _lastError = reason ?? "WebRTC link closed";
            _dropNotified = false;
            _outgoing.Clear();
            _urgentOutgoing.Clear();
            _queuedSendBytes = 0;
            _assemblies.Clear();
            _assemblyBytes = 0;
            _incoming.Clear();
            _pendingIncomingBytes = 0;
            if (discardPending)
            {
                NetMessage message;
                while (_inbox.TryDequeue(out message)) { }
                _queuedMessages = 0;
                _queuedMessageBytes = 0;
                _bufferedBytes = 0;
            }
            else
            {
                _bufferedBytes = _queuedMessageBytes;
            }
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
                _queuedSendBytes = 0;
                _assemblies.Clear();
                _assemblyBytes = 0;
                _incoming.Clear();
                _pendingIncomingBytes = 0;
                NetMessage message;
                while (_inbox.TryDequeue(out message)) { }
                _queuedMessages = 0;
                _queuedMessageBytes = 0;
                _bufferedBytes = 0;
                _onDropped = null;
            }
            try { _channel.Message -= OnChannelMessage; } catch (Exception) { }
            try { _channel.ClosedEvent -= OnChannelClosed; } catch (Exception) { }
            lock (_nativeGate)
            {
                try { _channel.Close(); } catch (Exception) { }
                try { _channel.Dispose(); } catch (Exception) { }
            }
            if (closeTimer != null) closeTimer.Dispose();
            Action<WebRtcDataChannelLink> released = Released;
            if (released != null)
                try { released(this); }
                catch (Exception) { }
        }
    }
}
