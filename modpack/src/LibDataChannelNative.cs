using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace IFZ.ModPack
{
    /// <summary>
    /// P/Invoke boundary for the pinned libdatachannel 0.25.0 Windows x64 build.
    /// Native callbacks only copy data into bounded queues. Native resources are never
    /// touched from a finalizer and all managed callbacks are retained by static fields.
    /// </summary>
    internal static class LibDataChannelNative
    {
        internal const int RtcNew = 0;
        internal const int RtcConnecting = 1;
        internal const int RtcConnected = 2;
        internal const int RtcDisconnected = 3;
        internal const int RtcFailed = 4;
        internal const int RtcClosed = 5;

        internal const int IceNew = 0;
        internal const int IceChecking = 1;
        internal const int IceConnected = 2;
        internal const int IceCompleted = 3;
        internal const int IceFailed = 4;
        internal const int IceDisconnected = 5;
        internal const int IceClosed = 6;

        [StructLayout(LayoutKind.Sequential)]
        internal struct Configuration
        {
            public IntPtr IceServers;
            public int IceServersCount;
            public IntPtr ProxyServer;
            public IntPtr BindAddress;
            public int CertificateType;
            public IntPtr CertificatePemFile;
            public IntPtr KeyPemFile;
            public IntPtr KeyPemPass;
            public int IceTransportPolicy;
            [MarshalAs(UnmanagedType.I1)] public bool EnableIceTcp;
            [MarshalAs(UnmanagedType.I1)] public bool EnableIceUdpMux;
            [MarshalAs(UnmanagedType.I1)] public bool DisableAutoNegotiation;
            [MarshalAs(UnmanagedType.I1)] public bool ForceMediaTransport;
            public ushort PortRangeBegin;
            public ushort PortRangeEnd;
            public int Mtu;
            public int MaxMessageSize;
            [MarshalAs(UnmanagedType.I1)] public bool DisableFingerprintVerification;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct Reliability
        {
            [MarshalAs(UnmanagedType.I1)] public bool Unordered;
            [MarshalAs(UnmanagedType.I1)] public bool Unreliable;
            public uint MaxPacketLifeTime;
            public uint MaxRetransmits;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct DataChannelInit
        {
            public Reliability Reliability;
            public IntPtr Protocol;
            [MarshalAs(UnmanagedType.I1)] public bool Negotiated;
            [MarshalAs(UnmanagedType.I1)] public bool ManualStream;
            public ushort Stream;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void LogCallback(int level, IntPtr message);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void DescriptionCallback(int pc, IntPtr sdp, IntPtr type, IntPtr user);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void CandidateCallback(int pc, IntPtr candidate, IntPtr mid, IntPtr user);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void StateCallback(int pc, int state, IntPtr user);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void IceStateCallback(int pc, int state, IntPtr user);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void DataChannelCallback(int pc, int channel, IntPtr user);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void OpenCallback(int id, IntPtr user);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void ClosedCallback(int id, IntPtr user);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void ErrorCallback(int id, IntPtr error, IntPtr user);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void MessageCallback(int id, IntPtr message, int size, IntPtr user);

        [DllImport("datachannel.dll", EntryPoint = "rtcInitLogger", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern void InitLogger(int level, LogCallback callback);

        [DllImport("datachannel.dll", EntryPoint = "rtcPreload", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.I1)]
        internal static extern bool Preload();

        [DllImport("datachannel.dll", EntryPoint = "rtcCreatePeerConnection", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int CreatePeerConnection(ref Configuration configuration);

        [DllImport("datachannel.dll", EntryPoint = "rtcClosePeerConnection", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int ClosePeerConnection(int pc);

        [DllImport("datachannel.dll", EntryPoint = "rtcDeletePeerConnection", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int DeletePeerConnection(int pc);

        [DllImport("datachannel.dll", EntryPoint = "rtcSetLocalDescriptionCallback", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int SetLocalDescriptionCallback(int pc, DescriptionCallback callback);

        [DllImport("datachannel.dll", EntryPoint = "rtcSetLocalCandidateCallback", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int SetLocalCandidateCallback(int pc, CandidateCallback callback);

        [DllImport("datachannel.dll", EntryPoint = "rtcSetStateChangeCallback", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int SetStateChangeCallback(int pc, StateCallback callback);

        [DllImport("datachannel.dll", EntryPoint = "rtcSetIceStateChangeCallback", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int SetIceStateChangeCallback(int pc, IceStateCallback callback);

        [DllImport("datachannel.dll", EntryPoint = "rtcSetDataChannelCallback", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int SetDataChannelCallback(int pc, DataChannelCallback callback);

        [DllImport("datachannel.dll", EntryPoint = "rtcSetUserPointer", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern void SetUserPointer(int id, IntPtr pointer);

        [DllImport("datachannel.dll", EntryPoint = "rtcSetLocalDescription", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int SetLocalDescription(int pc, IntPtr type);

        [DllImport("datachannel.dll", EntryPoint = "rtcSetRemoteDescription", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int SetRemoteDescription(int pc, IntPtr sdp, IntPtr type);

        [DllImport("datachannel.dll", EntryPoint = "rtcGetRemoteDescriptionType", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int GetRemoteDescriptionType(int pc, byte[] buffer, int size);

        [DllImport("datachannel.dll", EntryPoint = "rtcAddRemoteCandidate", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int AddRemoteCandidate(int pc, IntPtr candidate, IntPtr mid);

        [DllImport("datachannel.dll", EntryPoint = "rtcGetSelectedCandidatePair", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int GetSelectedCandidatePair(int pc, byte[] local, int localSize,
                                                           byte[] remote, int remoteSize);

        [DllImport("datachannel.dll", EntryPoint = "rtcCreateDataChannelEx", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int CreateDataChannelEx(int pc, IntPtr label, ref DataChannelInit init);

        [DllImport("datachannel.dll", EntryPoint = "rtcDeleteDataChannel", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int DeleteDataChannel(int channel);

        [DllImport("datachannel.dll", EntryPoint = "rtcSetOpenCallback", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int SetOpenCallback(int id, OpenCallback callback);

        [DllImport("datachannel.dll", EntryPoint = "rtcSetClosedCallback", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int SetClosedCallback(int id, ClosedCallback callback);

        [DllImport("datachannel.dll", EntryPoint = "rtcSetErrorCallback", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int SetErrorCallback(int id, ErrorCallback callback);

        [DllImport("datachannel.dll", EntryPoint = "rtcSetMessageCallback", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int SetMessageCallback(int id, MessageCallback callback);

        [DllImport("datachannel.dll", EntryPoint = "rtcSendMessage", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int SendMessage(int id, IntPtr data, int size);

        [DllImport("datachannel.dll", EntryPoint = "rtcClose", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int Close(int id);

        [DllImport("datachannel.dll", EntryPoint = "rtcDelete", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int Delete(int id);

        [DllImport("datachannel.dll", EntryPoint = "rtcIsOpen", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.I1)]
        internal static extern bool IsOpen(int id);

        [DllImport("datachannel.dll", EntryPoint = "rtcMaxMessageSize", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int MaxMessageSize(int id);

        [DllImport("datachannel.dll", EntryPoint = "rtcGetBufferedAmount", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int GetBufferedAmount(int id);

        [DllImport("datachannel.dll", EntryPoint = "rtcGetDataChannelLabel", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int GetDataChannelLabel(int id, byte[] buffer, int size);

        internal static IntPtr AllocUtf8(string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes((value ?? "") + "\0");
            IntPtr pointer = Marshal.AllocHGlobal(bytes.Length);
            Marshal.Copy(bytes, 0, pointer, bytes.Length);
            return pointer;
        }

        internal static string ReadUtf8(IntPtr pointer)
        {
            if (pointer == IntPtr.Zero) return "";
            int length = 0;
            while (Marshal.ReadByte(pointer, length) != 0) length++;
            if (length == 0) return "";
            byte[] bytes = new byte[length];
            Marshal.Copy(pointer, bytes, 0, length);
            return Encoding.UTF8.GetString(bytes);
        }

        internal static string ReadUtf8(byte[] buffer)
        {
            if (buffer == null || buffer.Length == 0) return "";
            int length = Array.IndexOf(buffer, (byte)0);
            if (length < 0) length = buffer.Length;
            return length == 0 ? "" : Encoding.UTF8.GetString(buffer, 0, length);
        }

        internal static void RetireHandle(GCHandle handle)
        {
            if (!handle.IsAllocated) return;
            Timer timer = null;
            try
            {
                timer = new Timer(delegate
                {
                    try
                    {
                        if (handle.IsAllocated) handle.Free();
                    }
                    catch (Exception) { }
                    finally
                    {
                        Timer self = timer;
                        if (self != null) self.Dispose();
                    }
                }, null, 1500, Timeout.Infinite);
            }
            catch (Exception)
            {
                try
                {
                    if (handle.IsAllocated) handle.Free();
                }
                catch (Exception) { }
            }
        }
    }

    public static class LibDataChannelRuntime
    {
        [DllImport("kernel32.dll", EntryPoint = "LoadLibraryExW", CharSet = CharSet.Unicode,
            CallingConvention = CallingConvention.Winapi, SetLastError = true)]
        private static extern IntPtr LoadLibraryEx(string fileName, IntPtr file, uint flags);

        private static readonly object Gate = new object();
        private static readonly List<IntPtr> NativeModules = new List<IntPtr>();
        private static int _initialized;
        private static int _available;
        private static string _lastError = "";
        private static volatile string _nativeError = "";
        private static readonly LibDataChannelNative.LogCallback LogHandler = CaptureLog;

        public static bool Available
        {
            get
            {
                EnsureInitialized();
                return Volatile.Read(ref _available) != 0;
            }
        }

        public static string LastError { get { return _lastError; } }
        internal static string NativeError { get { return _nativeError; } }

        private static void CaptureLog(int level, IntPtr message)
        {
            if (level <= 2) _nativeError = LibDataChannelNative.ReadUtf8(message);
        }

        private static void EnsureInitialized()
        {
            if (Volatile.Read(ref _initialized) != 0) return;
            lock (Gate)
            {
                if (_initialized != 0) return;
                try
                {
                    if (Environment.OSVersion.Platform != PlatformID.Win32NT || IntPtr.Size != 8)
                        throw new PlatformNotSupportedException("WebRTC native transport requires Windows x64");
                    PreloadNativeFiles();
                    // ERROR keeps credentials and SDP out of user-visible logs.
                    LibDataChannelNative.InitLogger(2, LogHandler);
                    LibDataChannelNative.Preload();
                    var config = new LibDataChannelNative.Configuration();
                    int pc = LibDataChannelNative.CreatePeerConnection(ref config);
                    if (pc < 0) throw new InvalidOperationException("rtcCreatePeerConnection returned " + pc);
                    LibDataChannelNative.DeletePeerConnection(pc);
                    _lastError = "";
                    Volatile.Write(ref _available, 1);
                }
                catch (Exception e)
                {
                    _lastError = e.GetType().Name + ": " + e.Message;
                    Volatile.Write(ref _available, 0);
                }
                finally { Volatile.Write(ref _initialized, 1); }
            }
        }

        private static void PreloadNativeFiles()
        {
            string baseDirectory = AppDomain.CurrentDomain.BaseDirectory;
            string assemblyDirectory = "";
            try { assemblyDirectory = Path.GetDirectoryName(typeof(LibDataChannelRuntime).Assembly.Location) ?? ""; }
            catch (Exception) { }
            string gameDirectory = "";
            try { gameDirectory = EmbeddedResources.GameRoot(); }
            catch (Exception) { }
            string[] candidates =
            {
                Path.Combine(gameDirectory ?? "", "IFZ.ModPack", "native", "win-x64"),
                Path.Combine(assemblyDirectory ?? "", "native", "win-x64"),
                assemblyDirectory ?? "",
                baseDirectory ?? ""
            };
            string directory = "";
            for (int i = 0; i < candidates.Length; i++)
                if (candidates[i].Length > 0 && File.Exists(Path.Combine(candidates[i], "datachannel.dll")))
                { directory = candidates[i]; break; }
            if (directory.Length == 0)
                throw new FileNotFoundException("datachannel.dll is missing from IFZ.ModPack/native/win-x64");
            string[] files = { "vcruntime140.dll", "vcruntime140_1.dll", "msvcp140.dll", "datachannel.dll" };
            for (int i = 0; i < files.Length; i++)
            {
                string file = Path.Combine(directory, files[i]);
                if (!File.Exists(file)) throw new FileNotFoundException(files[i] + " is missing");
                IntPtr module = LoadLibraryEx(file, IntPtr.Zero, 0x00000008);
                if (module == IntPtr.Zero)
                    throw new InvalidOperationException("LoadLibraryEx failed for " + files[i]
                        + " (Win32 " + Marshal.GetLastWin32Error() + ")");
                NativeModules.Add(module);
            }
        }

        public static bool SmokeTest(out string error)
        {
            EnsureInitialized();
            error = _lastError;
            return Available && string.IsNullOrEmpty(error);
        }
    }

    public static class LibDataChannelIceServerUri
    {
        public static bool TryBuild(string url, string username, string password,
                                    out string iceServerUri, out string error)
        {
            iceServerUri = "";
            error = "";
            if (string.IsNullOrEmpty(url))
            {
                error = "invalid ICE server URL";
                return false;
            }
            int colon = url.IndexOf(':');
            if (colon <= 0)
            {
                error = "invalid ICE server URL";
                return false;
            }
            string scheme = url.Substring(0, colon).ToLowerInvariant();
            if (scheme != "stun" && scheme != "stuns" && scheme != "turn" && scheme != "turns")
            {
                error = "invalid ICE server URL";
                return false;
            }
            string remainder = url.Substring(colon + 1);
            if (remainder.StartsWith("//", StringComparison.Ordinal)) remainder = remainder.Substring(2);
            if (remainder.Length == 0 || remainder.IndexOf('@') >= 0
                || remainder.IndexOf('/') >= 0 || remainder.IndexOf('#') >= 0)
            {
                error = "invalid ICE server URL";
                return false;
            }
            string query = "";
            int question = remainder.IndexOf('?');
            if (question >= 0)
            {
                query = remainder.Substring(question);
                remainder = remainder.Substring(0, question);
                if (query != "?transport=udp" && query != "?transport=tcp"
                    && query != "?transport=tls")
                {
                    error = "invalid ICE transport";
                    return false;
                }
            }
            if ((scheme == "stun" || scheme == "stuns") && query.Length != 0)
            {
                error = "STUN URLs do not take a transport query";
                return false;
            }
            if (scheme == "turns")
            {
                if (query == "?transport=udp") { error = "TLS TURN does not accept UDP"; return false; }
                // libdatachannel treats transport=tcp as plain TCP even for turns:.
                // The scheme already selects TLS, so retain only its implicit transport.
                if (query == "?transport=tcp" || query == "?transport=tls") query = "";
            }
            int portDivider = remainder.LastIndexOf(':');
            string host = (portDivider > 0 ? remainder.Substring(0, portDivider) : remainder)
                .ToLowerInvariant();
            string portText = portDivider > 0 ? remainder.Substring(portDivider + 1)
                : (scheme == "turns" || scheme == "stuns" ? "5349" : "3478");
            int port;
            if (!int.TryParse(portText, out port) || port < 1 || port > 65535)
            {
                error = "invalid ICE server port";
                return false;
            }
            bool turn = scheme == "turn" || scheme == "turns";
            if (host != (turn ? "turn.cloudflare.com" : "stun.cloudflare.com"))
            {
                error = "unexpected ICE server host";
                return false;
            }
            if ((username ?? "").Length > 256 || (password ?? "").Length > 256)
            {
                error = "ICE credentials are too long";
                return false;
            }
            string authority = host + ":" + port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (turn && !string.IsNullOrEmpty(username))
                authority = Uri.EscapeDataString(username) + ":"
                    + Uri.EscapeDataString(password ?? "") + "@" + authority;
            iceServerUri = scheme + ":" + authority + query;
            return true;
        }
    }

    public sealed class LibDataChannelSelectedPair
    {
        public string Local = "", Remote = "";
        public string CandidateType = "unknown";
        public bool Relay
        {
            get { return string.Equals(CandidateType, "relay", StringComparison.OrdinalIgnoreCase); }
        }

        public static string CandidateTypeOf(string candidate)
        {
            if (string.IsNullOrEmpty(candidate)) return "unknown";
            string[] parts = candidate.Split(new[] { ' ', '\t', '\r', '\n' },
                StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i + 1 < parts.Length; i++)
                if (string.Equals(parts[i], "typ", StringComparison.OrdinalIgnoreCase))
                {
                    string type = parts[i + 1].ToLowerInvariant();
                    return type == "host" || type == "srflx" || type == "prflx" || type == "relay"
                        ? type : "unknown";
                }
            return "unknown";
        }

        public static LibDataChannelSelectedPair Parse(string local, string remote)
        {
            string left = CandidateTypeOf(local);
            string right = CandidateTypeOf(remote);
            string selected = left == "relay" || right == "relay"
                ? "relay" : left != "unknown" ? left : right;
            return new LibDataChannelSelectedPair
            {
                Local = local ?? "", Remote = remote ?? "", CandidateType = selected
            };
        }
    }

    public sealed class LibDataChannelPeer : IDisposable
    {
        public enum EventKind { LocalDescription, LocalCandidate, State, IceState, IncomingChannel }
        public sealed class Event
        {
            public EventKind Kind;
            public string Text = "", Type = "";
            public int State;
            public LibDataChannelDataChannel Channel;
        }

        private readonly int _id;
        private GCHandle _handle;
        private int _disposed;
        private readonly ConcurrentQueue<Event> _events = new ConcurrentQueue<Event>();
        private int _eventCount;
        private readonly AutoResetEvent _eventsReady = new AutoResetEvent(false);
        private readonly object _channelsGate = new object();
        private readonly List<LibDataChannelDataChannel> _channels =
            new List<LibDataChannelDataChannel>();
        private static readonly LibDataChannelNative.DescriptionCallback DescriptionHandler = OnDescription;
        private static readonly LibDataChannelNative.CandidateCallback CandidateHandler = OnCandidate;
        private static readonly LibDataChannelNative.StateCallback StateHandler = OnState;
        private static readonly LibDataChannelNative.IceStateCallback IceHandler = OnIceState;
        private static readonly LibDataChannelNative.DataChannelCallback IncomingHandler = OnIncoming;

        public int Id { get { return _id; } }
        public bool Disposed { get { return Volatile.Read(ref _disposed) != 0; } }

        public LibDataChannelPeer(IEnumerable<string> iceServers)
        {
            if (!LibDataChannelRuntime.Available)
                throw new InvalidOperationException("WebRTC native runtime unavailable: "
                    + LibDataChannelRuntime.LastError);
            _handle = GCHandle.Alloc(this, GCHandleType.Normal);
            var list = new List<IntPtr>();
            var config = new LibDataChannelNative.Configuration();
            bool created = false;
            try
            {
                if (iceServers != null)
                    foreach (string server in iceServers)
                        if (!string.IsNullOrEmpty(server)) list.Add(LibDataChannelNative.AllocUtf8(server));
                if (list.Count > 8) throw new ArgumentException("too many ICE servers", "iceServers");
                IntPtr[] strings = list.ToArray();
                if (strings.Length > 0)
                {
                    config.IceServers = Marshal.AllocHGlobal(IntPtr.Size * strings.Length);
                    Marshal.Copy(strings, 0, config.IceServers, strings.Length);
                }
                config.IceServersCount = strings.Length;
                // libdatachannel requires ICE-TCP to be enabled explicitly for TURN TCP URLs.
                config.EnableIceTcp = true;
                // Cloudflare signalling owns every SDP exchange. Native auto-negotiation
                // would consume an incoming offer and make the explicit answer invalid.
                config.DisableAutoNegotiation = true;
                _id = LibDataChannelNative.CreatePeerConnection(ref config);
                if (_id < 0) throw new InvalidOperationException("native peer creation failed: " + _id);
                created = true;
                LibDataChannelNative.SetUserPointer(_id, GCHandle.ToIntPtr(_handle));
                Check(LibDataChannelNative.SetLocalDescriptionCallback(_id, DescriptionHandler), "description callback");
                Check(LibDataChannelNative.SetLocalCandidateCallback(_id, CandidateHandler), "candidate callback");
                Check(LibDataChannelNative.SetStateChangeCallback(_id, StateHandler), "state callback");
                Check(LibDataChannelNative.SetIceStateChangeCallback(_id, IceHandler), "ICE callback");
                Check(LibDataChannelNative.SetDataChannelCallback(_id, IncomingHandler), "data callback");
            }
            catch
            {
                if (created) LibDataChannelNative.DeletePeerConnection(_id);
                if (config.IceServers != IntPtr.Zero) Marshal.FreeHGlobal(config.IceServers);
                for (int i = 0; i < list.Count; i++) Marshal.FreeHGlobal(list[i]);
                if (_handle.IsAllocated) _handle.Free();
                throw;
            }
            if (config.IceServers != IntPtr.Zero) Marshal.FreeHGlobal(config.IceServers);
            for (int i = 0; i < list.Count; i++) Marshal.FreeHGlobal(list[i]);
        }

        private static void Check(int status, string operation)
        {
            if (status != 0) throw new InvalidOperationException(operation + " failed: " + status
#if IFZ_OFFLINE_HARNESS
                + (string.IsNullOrEmpty(LibDataChannelRuntime.NativeError)
                    ? "" : " (" + LibDataChannelRuntime.NativeError + ")")
#endif
                );
        }

        private static LibDataChannelPeer From(IntPtr pointer)
        {
            if (pointer == IntPtr.Zero) return null;
            try { return GCHandle.FromIntPtr(pointer).Target as LibDataChannelPeer; }
            catch (Exception) { return null; }
        }

        private void Enqueue(Event value)
        {
            if (Disposed) return;
            int count = Interlocked.Increment(ref _eventCount);
            if (count <= 512)
            {
                _events.Enqueue(value);
                try { _eventsReady.Set(); } catch (ObjectDisposedException) { }
                return;
            }
            Interlocked.Decrement(ref _eventCount);
        }

        internal bool WaitForEvents(int timeoutMs)
        {
            try { return _eventsReady.WaitOne(timeoutMs); }
            catch (ObjectDisposedException) { return false; }
        }

        internal void Wake()
        {
            try { _eventsReady.Set(); } catch (ObjectDisposedException) { }
        }

        public bool TryDequeue(out Event value)
        {
            if (!_events.TryDequeue(out value)) return false;
            Interlocked.Decrement(ref _eventCount);
            return true;
        }

        private static void OnDescription(int pc, IntPtr sdp, IntPtr type, IntPtr user)
        {
            try
            {
                LibDataChannelPeer peer = From(user);
                if (peer != null) peer.Enqueue(new Event
                {
                    Kind = EventKind.LocalDescription,
                    Text = LibDataChannelNative.ReadUtf8(sdp),
                    Type = LibDataChannelNative.ReadUtf8(type)
                });
            }
            catch (Exception) { }
        }

        private static void OnCandidate(int pc, IntPtr candidate, IntPtr mid, IntPtr user)
        {
            try
            {
                LibDataChannelPeer peer = From(user);
                if (peer != null) peer.Enqueue(new Event
                {
                    Kind = EventKind.LocalCandidate,
                    Text = LibDataChannelNative.ReadUtf8(candidate),
                    Type = LibDataChannelNative.ReadUtf8(mid)
                });
            }
            catch (Exception) { }
        }

        private static void OnState(int pc, int state, IntPtr user)
        {
            try
            {
                LibDataChannelPeer peer = From(user);
                if (peer != null) peer.Enqueue(new Event { Kind = EventKind.State, State = state });
            }
            catch (Exception) { }
        }

        private static void OnIceState(int pc, int state, IntPtr user)
        {
            try
            {
                LibDataChannelPeer peer = From(user);
                if (peer != null) peer.Enqueue(new Event { Kind = EventKind.IceState, State = state });
            }
            catch (Exception) { }
        }

        private static void OnIncoming(int pc, int channel, IntPtr user)
        {
            try
            {
                LibDataChannelPeer peer = From(user);
                if (peer == null || channel < 0 || peer.Disposed) return;
                var value = new LibDataChannelDataChannel(channel);
                lock (peer._channelsGate) peer._channels.Add(value);
                peer.Enqueue(new Event { Kind = EventKind.IncomingChannel, Channel = value });
            }
            catch (Exception)
            {
                try { LibDataChannelNative.DeleteDataChannel(channel); } catch (Exception) { }
            }
        }

        internal static LibDataChannelNative.Reliability DataChannelReliability(bool fast)
        {
            if (!fast) return new LibDataChannelNative.Reliability();
            return new LibDataChannelNative.Reliability
            {
                Unordered = true,
                Unreliable = true,
                MaxPacketLifeTime = 150,
                MaxRetransmits = 0
            };
        }

        public LibDataChannelDataChannel CreateDataChannel(string label)
        {
            return CreateDataChannel(label, false);
        }

        public LibDataChannelDataChannel CreateFastDataChannel(string label)
        {
            return CreateDataChannel(label, true);
        }

        private LibDataChannelDataChannel CreateDataChannel(string label, bool fast)
        {
            if (Disposed) throw new ObjectDisposedException("LibDataChannelPeer");
            IntPtr name = LibDataChannelNative.AllocUtf8(string.IsNullOrEmpty(label) ? "ifz-game" : label);
            IntPtr protocol = LibDataChannelNative.AllocUtf8("ifz-v1");
            try
            {
                var init = new LibDataChannelNative.DataChannelInit
                {
                    Protocol = protocol,
                    Reliability = DataChannelReliability(fast)
                };
                int id = LibDataChannelNative.CreateDataChannelEx(_id, name, ref init);
                if (id < 0) throw new InvalidOperationException("data channel creation failed: " + id);
                var channel = new LibDataChannelDataChannel(id);
                lock (_channelsGate) _channels.Add(channel);
                return channel;
            }
            finally
            {
                Marshal.FreeHGlobal(name);
                Marshal.FreeHGlobal(protocol);
            }
        }

        public void SetLocalDescription(string type)
        {
            IntPtr value = LibDataChannelNative.AllocUtf8(type);
            try { Check(LibDataChannelNative.SetLocalDescription(_id, value), "set local description"); }
            finally { Marshal.FreeHGlobal(value); }
        }

        public void SetRemoteDescription(string type, string sdp)
        {
            IntPtr typePointer = LibDataChannelNative.AllocUtf8(type);
            IntPtr sdpPointer = LibDataChannelNative.AllocUtf8(sdp);
            try
            {
                Check(LibDataChannelNative.SetRemoteDescription(_id, sdpPointer, typePointer), "set remote description");
                byte[] actual = new byte[32];
                int length = LibDataChannelNative.GetRemoteDescriptionType(_id, actual, actual.Length);
                string installed = length > 0 ? LibDataChannelNative.ReadUtf8(actual) : "";
                if (!string.Equals(installed, type, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("remote description type was not installed: "
                        + installed + " != " + type);
            }
            finally
            {
                Marshal.FreeHGlobal(typePointer);
                Marshal.FreeHGlobal(sdpPointer);
            }
        }

        public void AddRemoteCandidate(string candidate, string mid)
        {
            IntPtr value = LibDataChannelNative.AllocUtf8(candidate);
            IntPtr media = LibDataChannelNative.AllocUtf8(string.IsNullOrEmpty(mid) ? "0" : mid);
            try { Check(LibDataChannelNative.AddRemoteCandidate(_id, value, media), "add remote candidate"); }
            finally
            {
                Marshal.FreeHGlobal(value);
                Marshal.FreeHGlobal(media);
            }
        }

        public bool TryGetSelectedPair(out LibDataChannelSelectedPair pair)
        {
            pair = null;
            if (Disposed) return false;
            byte[] local = new byte[4096], remote = new byte[4096];
            int status = LibDataChannelNative.GetSelectedCandidatePair(_id, local, local.Length,
                remote, remote.Length);
            if (status < 0) return false;
            pair = LibDataChannelSelectedPair.Parse(
                LibDataChannelNative.ReadUtf8(local), LibDataChannelNative.ReadUtf8(remote));
            return true;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            LibDataChannelDataChannel[] channels;
            lock (_channelsGate)
            {
                channels = _channels.ToArray();
                _channels.Clear();
            }
            for (int i = 0; i < channels.Length; i++) channels[i].Dispose();
            try { LibDataChannelNative.SetUserPointer(_id, IntPtr.Zero); } catch (Exception) { }
            try { LibDataChannelNative.DeletePeerConnection(_id); } catch (Exception) { }
            LibDataChannelNative.RetireHandle(_handle);
            _eventsReady.Dispose();
        }
    }

    public sealed class LibDataChannelDataChannel : IWebRtcDataChannel, IWebRtcDataChannelPump
    {
        private enum EventKind { Open, Message, Closed, Error }
        private sealed class Event
        {
            public EventKind Kind;
            public byte[] Bytes;
            public int Count;
            public long ReceivedAt;
            public string Text = "";
        }

        private readonly int _id;
        private readonly string _label = "";
        private GCHandle _handle;
        private int _disposed;
        private int _open;
        private int _fatalReported;
        private int _queueCount;
        private int _queueBytes;
        private int _eventsLeft;
        private readonly ConcurrentQueue<Event> _events = new ConcurrentQueue<Event>();
        private static readonly LibDataChannelNative.OpenCallback OpenHandler = OnOpen;
        private static readonly LibDataChannelNative.ClosedCallback ClosedHandler = OnClosed;
        private static readonly LibDataChannelNative.ErrorCallback ErrorHandler = OnError;
        private static readonly LibDataChannelNative.MessageCallback MessageHandler = OnMessage;

        public event Action<byte[], int> Message;
        public event Action<string> ClosedEvent;
        // The invocation snapshot, not the current subscription list, determines
        // who can still touch these bytes during synchronous dispatch.
        private struct Delivery
        {
            public Event Packet;
            public Action<byte[], int> Handler;
        }
        private Delivery _delivery;
        internal bool CanTransferMessage(byte[] bytes, Action<byte[], int> receiver, out long receivedAt)
        {
            Delivery current = _delivery;
            receivedAt = 0;
            if (current.Packet == null || !ReferenceEquals(current.Packet.Bytes, bytes)) return false;
            receivedAt = current.Packet.ReceivedAt;
            return ReferenceEquals(current.Handler, receiver);
        }
        internal bool Faulted { get; private set; }

        internal LibDataChannelDataChannel(int id)
        {
            _id = id;
            byte[] label = new byte[256];
            int labelLength = LibDataChannelNative.GetDataChannelLabel(id, label, label.Length);
            _label = labelLength > 0 ? LibDataChannelNative.ReadUtf8(label) : "";
            _handle = GCHandle.Alloc(this, GCHandleType.Normal);
            LibDataChannelNative.SetUserPointer(id, GCHandle.ToIntPtr(_handle));
            Volatile.Write(ref _open, LibDataChannelNative.IsOpen(id) ? 1 : 0);
            LibDataChannelNative.SetOpenCallback(id, OpenHandler);
            LibDataChannelNative.SetClosedCallback(id, ClosedHandler);
            LibDataChannelNative.SetErrorCallback(id, ErrorHandler);
            LibDataChannelNative.SetMessageCallback(id, MessageHandler);
        }

        public int MaxMessageSize
        {
            get
            {
                if (Volatile.Read(ref _disposed) != 0) return 16 * 1024;
                int value = LibDataChannelNative.MaxMessageSize(_id);
                return value >= 1024 ? value : 16 * 1024;
            }
        }

        public string Label { get { return _label; } }

        public int BufferedAmount
        {
            get
            {
                if (Volatile.Read(ref _disposed) != 0) return 0;
                int value = LibDataChannelNative.GetBufferedAmount(_id);
                return value < 0 ? 0 : value;
            }
        }

        public bool IsOpen
        {
            get { return Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _open) != 0; }
        }

        public bool TrySend(byte[] buffer, int offset, int count)
        {
            if (!IsOpen || buffer == null || count <= 0
                || offset < 0 || count > buffer.Length - offset) return false;
            GCHandle pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try
            {
                return LibDataChannelNative.SendMessage(_id,
                    new IntPtr(pin.AddrOfPinnedObject().ToInt64() + offset), count) == 0;
            }
            finally { pin.Free(); }
        }

        private static LibDataChannelDataChannel From(IntPtr pointer)
        {
            if (pointer == IntPtr.Zero) return null;
            try { return GCHandle.FromIntPtr(pointer).Target as LibDataChannelDataChannel; }
            catch (Exception) { return null; }
        }

        private static void OnOpen(int id, IntPtr user)
        {
            LibDataChannelDataChannel channel = From(user);
            if (channel == null || Volatile.Read(ref channel._disposed) != 0) return;
            Volatile.Write(ref channel._open, 1);
            channel.Enqueue(new Event { Kind = EventKind.Open });
        }

        private static void OnClosed(int id, IntPtr user)
        {
            LibDataChannelDataChannel channel = From(user);
            if (channel == null) return;
            Volatile.Write(ref channel._open, 0);
            channel.Enqueue(new Event { Kind = EventKind.Closed, Text = "native data channel closed" });
        }

        private static void OnError(int id, IntPtr error, IntPtr user)
        {
            LibDataChannelDataChannel channel = From(user);
            if (channel == null) return;
            Volatile.Write(ref channel._open, 0);
            channel.Enqueue(new Event
            {
                Kind = EventKind.Error,
                Text = "WebRTC data channel error: " + LibDataChannelNative.ReadUtf8(error)
            });
        }

        private static void OnMessage(int id, IntPtr message, int size, IntPtr user)
        {
            LibDataChannelDataChannel channel = From(user);
            if (channel == null || size <= 0 || size > WebRtcDataChannelLink.MaxFrameBytes) return;
            if (Volatile.Read(ref channel._disposed) != 0) return;
            if (Interlocked.CompareExchange(ref channel._queueCount, 0, 0) >= 4096
                || size > 16 * 1024 * 1024 - Volatile.Read(ref channel._queueBytes))
            {
                Volatile.Write(ref channel._open, 0);
                channel.Enqueue(new Event { Kind = EventKind.Error,
                    Text = "WebRTC receive queue limit exceeded" });
                return;
            }
            byte[] copy = new byte[size];
            Marshal.Copy(message, copy, 0, size);
            Interlocked.Add(ref channel._queueBytes, size);
            if (Interlocked.Increment(ref channel._queueCount) > 4096)
            {
                Interlocked.Decrement(ref channel._queueCount);
                Interlocked.Add(ref channel._queueBytes, -size);
                Volatile.Write(ref channel._open, 0);
                channel.Enqueue(new Event { Kind = EventKind.Error,
                    Text = "WebRTC receive queue limit exceeded" });
                return;
            }
            channel._events.Enqueue(new Event { Kind = EventKind.Message, Bytes = copy, Count = size,
                ReceivedAt = Stopwatch.GetTimestamp() });
        }

        private void Enqueue(Event value)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            _events.Enqueue(value);
        }

        public void Tick()
        {
            BeginFrame();
            DrainEvents(_eventsLeft);
        }

        internal void BeginFrame() { _eventsLeft = 256; }

        internal void DrainEvents(int limit)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            Event value;
            while (_eventsLeft > 0 && limit-- > 0 && _events.TryPeek(out value))
            {
                _eventsLeft--;
                if (value.Kind == EventKind.Message)
                {
                    if (Message == null) return;
                    if (!_events.TryDequeue(out value)) continue;
                    Interlocked.Decrement(ref _queueCount);
                    Interlocked.Add(ref _queueBytes, -value.Count);
                    Action<byte[], int> handler = Message;
                    if (handler != null)
                    {
                        Delivery previous = _delivery;
                        _delivery = new Delivery { Packet = value, Handler = handler };
                        try { handler(value.Bytes, value.Count); }
                        finally { _delivery = previous; }
                    }
                }
                else
                {
                    if (!_events.TryDequeue(out value)) continue;
                    if ((value.Kind == EventKind.Closed || value.Kind == EventKind.Error)
                        && Interlocked.Exchange(ref _fatalReported, 1) == 0)
                    {
                        Faulted = value.Kind == EventKind.Error;
                        Action<string> handler = ClosedEvent;
                        if (handler != null) handler(value.Text);
                    }
                    if (value.Kind == EventKind.Error && Volatile.Read(ref _disposed) == 0)
                        try { LibDataChannelNative.Close(_id); } catch (Exception) { }
                }
            }
        }

        public void Close()
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            Volatile.Write(ref _open, 0);
            try { LibDataChannelNative.Close(_id); } catch (Exception) { }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Volatile.Write(ref _open, 0);
            try { LibDataChannelNative.SetUserPointer(_id, IntPtr.Zero); } catch (Exception) { }
            try { LibDataChannelNative.DeleteDataChannel(_id); } catch (Exception) { }
            Event ignored;
            while (_events.TryDequeue(out ignored)) { }
            _queueCount = 0;
            _queueBytes = 0;
            LibDataChannelNative.RetireHandle(_handle);
        }
    }
}
