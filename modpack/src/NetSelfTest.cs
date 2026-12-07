using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;

namespace IFZ.ModPack
{
    /// <summary>
    /// A loopback guest that exercises the real TCP framing and session protocol without
    /// joining the live room or touching the current game's world state.
    /// </summary>
    public static class NetSelfTest
    {
        public sealed class Result
        {
            public bool Passed;
            public bool Transport;
            public bool Handshake;
            public bool WorldReadySent;
            public bool HostReceivedWorldReady;
            public bool WorldReady;
            public bool Baseline;
            public bool Heartbeat;
            public string Summary = "";
        }

        private const int MapFingerprint = 135;
        private const string SimulatedOwner = "self-test";
        private static TcpListener _listener;
        private static TcpClient _accepted;
        private static NetSession _host, _guest;
        private static NetDelta _guestDelta;
        private static float _elapsed;
        private static bool _worldReadySent;
        private static bool _hostSawWorldReady;
        private static bool _rosterReceived, _snapshotReceived, _slowStateReceived;
        private static string _identityDirectory;

        public static Action<Result> OnCompleted;
        public static Result LastResult { get; private set; }
        public static bool Running { get; private set; }
        public static string Stage { get; private set; } = "";

        public static bool Start()
        {
            if (Running) return false;
            Cleanup();
            LastResult = null;
            _elapsed = 0f;
            _worldReadySent = _hostSawWorldReady = false;
            _rosterReceived = _snapshotReceived = _slowStateReceived = false;
            try
            {
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start(1);
                int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                string version = "IFZ.ModPack " + ModPackInfo.Version + " | local self-test";
                string world = Guid.NewGuid().ToString("N");
                _identityDirectory = Path.Combine(Path.GetTempPath(), "ifz-self-test-" + Guid.NewGuid().ToString("N"));
                string publicKey = NetIdentity.PublicKey(_identityDirectory, world);
                _host = new NetSession(NetRole.Host, version) { Diagnostic = true, WorldId = world, RoomId = "local-self-test" };
                _host.AuthenticatedSeatFor = delegate(string name, string legacy, string provedKey, string remote)
                { return provedKey == publicKey ? "p1" : null; };
                _host.PlayerLabelSource = delegate { return "模拟房主"; };
                _host.SetCity(1, 1, 15, 1, 9);
                _host.OnWorldReady += SendBaseline;

                _guestDelta = new NetDelta();
                _guest = new NetSession(NetRole.Client, version) { Diagnostic = true, IdentityDirectory = _identityDirectory,
                    ExpectedWorldId = world, ExpectedRoomId = _host.RoomId };
                _guest.ClientKey = SimulatedOwner;
                _guest.PlayerLabelSource = delegate { return "模拟客机"; };
                _guest.OnActivated += delegate
                {
                    Result result = EnsureResult();
                    result.Handshake = _host.Active && _guest.PeerName == "模拟房主"
                                       && _guest.MyOwner == "p1";
                    Stage = "等待房主基线";
                    _guest.SendTo(new NetMessage(NetMsg.WorldReady, new byte[0]));
                    _worldReadySent = true;
                    result.WorldReadySent = true;
                };
                _guest.OnRoster += delegate(NetMessage message)
                {
                    NetCmd.RoomState roster = NetCmd.DecRoster(message.Payload);
                    _rosterReceived = roster.Seats.Count == 2 && roster.HasBases && roster.HasStructures;
                };
                _guest.OnSnapshot += delegate(NetMessage message)
                {
                    if (message.Type != NetMsg.Snapshot) return;
                    _guestDelta.ApplySnapshot(message);
                    _snapshotReceived = new List<int>(_guestDelta.KnownIds).Contains(135);
                };
                _guest.OnSlowState += delegate(NetMessage message)
                {
                    NetCmd.SlowState state = NetCmd.DecSlowState(message.Payload);
                    _slowStateReceived = state.Food == 137 && state.Day == 4
                                         && state.Hour == 9 && state.Speed == 1f;
                };
                _guest.Join("127.0.0.1", port, MapFingerprint);
                Running = true;
                Stage = "连接本机 TCP";
                return true;
            }
            catch (Exception e)
            {
                Complete(false, "本机模拟客机未能启动：" + e.GetType().Name);
                return false;
            }
        }

        public static void Tick(float dt)
        {
            if (!Running) return;
            _elapsed += Math.Max(0f, dt);
            if (_accepted == null && _listener != null)
            {
                try
                {
                    if (_listener.Pending())
                    {
                        _accepted = _listener.AcceptTcpClient();
                        _host.HostOn(NetLink.Accepted(_accepted), MapFingerprint);
                        Stage = "验证协议握手";
                    }
                }
                catch (Exception e)
                {
                    Complete(false, "本机 TCP 接入失败：" + e.GetType().Name);
                    return;
                }
            }

            try
            {
                if (_host != null) _host.Tick(dt);
                if (_guest != null) _guest.Tick(dt);
            }
            catch (Exception e)
            {
                Complete(false, "会话泵发生异常：" + e.GetType().Name);
                return;
            }

            if (_guest != null && _guest.Active && _worldReadySent
                && _rosterReceived && _snapshotReceived && _slowStateReceived)
                Stage = "验证心跳";

            Result result = EnsureResult();
            result.Transport = _accepted != null && _guest != null;
            result.WorldReadySent = _worldReadySent;
            result.HostReceivedWorldReady = _hostSawWorldReady;
            result.WorldReady = result.WorldReadySent && result.HostReceivedWorldReady;
            result.Baseline = result.HostReceivedWorldReady
                              && _rosterReceived && _snapshotReceived && _slowStateReceived;
            result.Heartbeat = _guest != null && _guest.RttMs >= 0f;
            if (result.Transport && result.Handshake && result.WorldReady
                && result.Baseline && result.Heartbeat)
            {
                Complete(true, "模拟客机通过：TCP、握手、WorldReady、席位/世界基线和心跳往返均正常。"
                    + "此项只验证本机协议链路，不替代 Steam、跨网中转或真实游戏画面验收。");
                return;
            }

            if (_elapsed > 12f)
            {
                string missing = TimeoutStage(result);
                Complete(false, "模拟客机自检超时，未通过：" + missing + "。请查看 IFZ.ModPack.log。");
            }
        }

        /// <summary>Return the first failed protocol phase, never a later consequence.</summary>
        public static string TimeoutStage(Result result)
        {
            if (result == null || !result.Transport) return "TCP 接入";
            if (!result.Handshake) return "协议握手";
            if (!result.WorldReadySent) return "客机发送 WorldReady";
            if (!result.HostReceivedWorldReady) return "房主未收到 WorldReady";
            if (!result.Baseline) return "初始世界基线";
            return "心跳";
        }

        public static void Cancel()
        {
            if (Running) Complete(false, "模拟客机自检已取消。");
            else Cleanup();
        }

        private static void SendBaseline()
        {
            if (_host == null || !_host.Active) return;
            _hostSawWorldReady = true;
            Result result = EnsureResult();
            result.HostReceivedWorldReady = true;
            result.WorldReady = result.WorldReadySent && result.HostReceivedWorldReady;
            _host.SendDiagnostic(EncodeRoster());
            var source = new NetDelta
            {
                Source = delegate
                {
                    return new List<UnitSample>
                    {
                        new UnitSample { Id = 135, Kind = 0, X = 12.5f, Z = 7.5f, Count = 2 }
                    };
                }
            };
            _host.SendDiagnostic(source.BuildSnapshot());
            _host.SendDiagnostic(NetCmd.EncSlowState(new NetCmd.SlowState
            {
                Food = 137, Day = 4, Hour = 9, Speed = 1f
            }));
            Stage = "验证初始世界基线";
        }

        private static NetMessage EncodeRoster()
        {
            NetWriter writer = new NetWriter().U8(2)
                .Text("p0").Text("模拟房主").Bool(true)
                .Text("p1").Text("模拟客机").Bool(true)
                .U16(0)
                .Text("local-host").Text(SimulatedOwner)
                .U16(0).I32(0);
            return new NetMessage(NetMsg.Roster, writer.Build());
        }

        private static Result EnsureResult()
        {
            if (LastResult == null) LastResult = new Result();
            return LastResult;
        }

        private static void Complete(bool passed, string summary)
        {
            Result result = EnsureResult();
            result.Passed = passed;
            result.Summary = summary ?? "";
            if (!passed)
            {
                if (!result.Transport) result.Handshake = false;
                if (!result.Handshake) result.WorldReady = result.Baseline = false;
                if (!result.WorldReady) result.Baseline = false;
            }
            Running = false;
            Stage = passed ? "通过" : "未通过";
            Cleanup();
            Action<Result> handler = OnCompleted;
            if (handler != null)
            {
                try { handler(result); }
                catch (Exception e) { ModPackLog.Warn("self-test result callback failed: " + e.Message); }
            }
        }

        private static void Cleanup()
        {
            try { if (_guest != null) _guest.Dispose(); } catch (Exception) { }
            try { if (_host != null) _host.Dispose(); } catch (Exception) { }
            try { if (_accepted != null) _accepted.Close(); } catch (Exception) { }
            try { if (_listener != null) _listener.Stop(); } catch (Exception) { }
            _guest = _host = null;
            _guestDelta = null;
            _accepted = null;
            _listener = null;
            try { if (!string.IsNullOrEmpty(_identityDirectory) && Directory.Exists(_identityDirectory)) Directory.Delete(_identityDirectory, true); }
            catch (Exception e) { ModPackLog.Warn("self-test credential cleanup failed: " + e.GetType().Name); }
            _identityDirectory = null;
        }
    }
}
