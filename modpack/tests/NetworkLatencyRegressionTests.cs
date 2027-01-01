using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using IFZ.ModPack;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;
using ClockFixture = NativeClockRegressionTests.NativeClock;

internal static class NetworkLatencyRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;

    private sealed class Squad : Gameplay.Units.Group
    {
        public List<object> Characters { get; } = new List<object>();
    }

    private sealed class CombatCitizens
    {
        public List<Gameplay.Units.Characters.Character> Citizens { get; } =
            new List<Gameplay.Units.Characters.Character>();
    }

    public static void Run(Action<string, bool, string> check)
    {
        ParallelDirectRoutes(check);
        LanRoomUsesDirectTcp(check);
        RelayBeforePeers(check);
        RelayTunnelTraffic(check);
        LatencySummary(check);
        TcpHeartbeatWithoutUnity(check);
        EarlyTcpOrders(check);
        WithPostedWork(() => LateTcpRoom(check));
        HostRelayOrderUsesMeasuredLatency(check);
        StalledGuestMotion(check);
        GroupDelivery(check);
        ResidentDelivery(check);
        CombatDelivery(check);
        SteamSendFailure(check);
        SteamSingleChunkBurstAndCachedBridge(check);
        TransportDisplay(check);
    }

    private static void RelayTunnelTraffic(Action<string, bool, string> check)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            for (int mode = 0; mode < 4; mode++)
            using (var link = NetLink.Tunnel("127.0.0.1", port, "CONNECT /relay?room=ABC234&role=guest HTTP/1.1"))
            using (var peer = listener.AcceptTcpClient())
            {
                peer.ReceiveTimeout = 2000;
                var stream = peer.GetStream();
                using (var request = new System.IO.StreamReader(stream, System.Text.Encoding.ASCII, false, 1024, true))
                    while (!string.IsNullOrEmpty(request.ReadLine())) { }
                var response = new List<byte>(System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\n\r\n"));
                if (mode == 0)
                {
                    // The CONNECT terminator and the first game header can each span reads.
                    stream.Write(response.ToArray(), 0, response.Count - 1);
                    response = new List<byte> { 10, 0, 0, 0, 2, NetMsg.Command, 0, 0, 0, 0 };
                }
                stream.Write(response.ToArray());
                if (!SpinWait.SpinUntil(() => link.Connected, 2000)) throw new Exception(link.LastError);
                if (mode == 0)
                {
                    bool ordered = SpinWait.SpinUntil(() => link.HasPendingMessages, 2000);
                    var burst = new List<byte> { 2, NetMsg.Command, 1 };
                    for (int i = 2; i < 128; i++)
                        burst.AddRange(new byte[] { 0, 0, 0, 2, NetMsg.Command, (byte)i });
                    burst.AddRange(new byte[] { 0, 0, 0, 1, NetMsg.BaselineReady });
                    stream.Write(burst.ToArray());
                    for (int i = 0; i <= 128; i++)
                    {
                        NetMessage msg = null;
                        ordered &= SpinWait.SpinUntil(() => link.TryReceive(out msg), 1000)
                            && (i == 128 ? msg.Type == NetMsg.BaselineReady && msg.Payload.Length == 0
                                : msg.Type == NetMsg.Command && msg.ReceivedAt > 0 && msg.Payload[0] == i);
                        if (!ordered) break;
                    }
                    int reads = ((INetReceiveProgress)link).ReceiveRevision;
                    check("Relay: a coalesced burst survives CONNECT and a split header without per-frame socket reads",
                        ordered && reads < 64 && link.QueuedMessageBytes == 0, "ordered=" + ordered + " reads=" + reads);
                    continue;
                }
                if (mode == 3)
                {
                    float cancelled = link.MeasureRelay(() => true);
                    link.Send(new NetMessage(NetMsg.Bye, null));
                    byte[] first = new byte[5];
                    stream.ReadExactly(first);
                    check("Relay: an already cancelled join sends no probe before shutdown",
                        cancelled == float.MaxValue && first[4] == NetMsg.Bye, "first type=" + first[4]);
                    continue;
                }
                // Hold the return path until both requests have crossed the uplink.
                float result = -1;
                var probe = new Thread(() => result = link.MeasureRelay(() => false)) { IsBackground = true };
                probe.Start();
                SpinWait.SpinUntil(() => peer.Available >= 14 || !probe.IsAlive, 1000);
                bool both = peer.Available >= 14;
                if (both)
                {
                    byte[] wire = new byte[14];
                    stream.ReadExactly(wire);
                    both = wire[4] == NetMsg.Ping && wire[5] == 0 && wire[6] == 0
                        && wire[11] == NetMsg.Ping && wire[12] == 255 && wire[13] == 255;
                    wire[4] = wire[11] = NetMsg.Pong;
                    if (mode == 2) wire[12] = wire[13] = 0;
                    stream.Write(wire);
                }
                bool done = probe.Join(1000);
                check(mode == 1 ? "Relay: both round trips fit one selection window even on a delayed return path"
                    : "Relay: two copies of the same pong cannot qualify a route",
                    done && both && (mode == 1 ? result > 0 && result <= 300 : result == float.MaxValue)
                    && !link.HasPendingMessages && link.RttMs < 0, "both=" + both + " ms=" + result);
            }
        }
        finally { listener.Stop(); }
    }

    private static void EarlyTcpOrders(Action<string, bool, string> check)
    {
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        var phase = typeof(NetSession).GetField("_phase", instance);
        var synced = typeof(NetSession).GetProperty("WorldSynchronized");
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using (var client = NetLink.Connect("127.0.0.1", port))
            using (var socket = NetLink.Accepted(listener.AcceptTcpClient()))
            using (var host = new NetSession(NetRole.Host, ModPackInfo.Version) { Diagnostic = true })
            using (var guest = new NetSession(NetRole.Client, ModPackInfo.Version) { Diagnostic = true })
            {
                if (!SpinWait.SpinUntil(() => client.Connected && socket.Connected, 2000))
                    throw new Exception("early TCP pair did not connect");
                host.HostOn(socket, 0); guest.JoinOn(client, 0);
                typeof(NetSession).GetField("_peerWorldReady", instance).SetValue(host, true);
                foreach (var session in new[] { host, guest })
                {
                    phase.SetValue(session, NetPhase.Active);
                    synced.SetValue(session, true);
                }
                int last = -1, main = Thread.CurrentThread.ManagedThreadId;
                bool ordered = true;
                var received = new List<int>();
                guest.OnRoster = msg => received.Add(-1);
                guest.OnCmdResult = msg => received.Add(new NetReader(msg.Payload).U16());
                host.OnCommand = msg =>
                {
                    ushort id = new NetReader(msg.Payload).U16();
                    ordered &= id == ++last && Thread.CurrentThread.ManagedThreadId == main;
                    if (id != 1) return;
                    host.PumpEarlyInput(); host.Tick(.01f); host.PumpLateInput();
                    host.SendTo(NetCmd.EncResult(id, true, "ok"));
                };
                client.Send(NetCmd.EncSquadMove(77, 1, 2, 0));
                if (!SpinWait.SpinUntil(() => socket.HasPendingMessages, 2000)) throw new Exception("missing initial order");
                host.PumpEarlyInput();
                check("Early input: a new TCP link needs a regular tick first", last == -1, "last=" + last);
                host.Tick(.01f);
                if (!SpinWait.SpinUntil(() => socket.RttMs >= 0 && socket.HasPendingMessages, 2000))
                    throw new Exception("missing initial host heartbeat");
                guest.Tick(.01f);
                if (!SpinWait.SpinUntil(() => client.RttMs >= 0 && client.HasPendingMessages, 2000))
                    throw new Exception("missing initial guest heartbeat");
                host.Tick(.01f); guest.Tick(.01f); host.PumpLateInput(); guest.PumpLateInput();

                // The TCP reader reserves before reading the payload. Frame 34 proves 33 complete orders.
                for (ushort id = 1; id <= 34; id++) client.Send(NetCmd.EncSquadMove(77, 2, 3, id));
                if (!SpinWait.SpinUntil(() => socket.QueuedMessageCount >= 34, 2000)) throw new Exception("short TCP burst");
                EarlyTcpBarriers(check, host, () => last);
                host.PumpEarlyInput(); host.PumpEarlyInput();
                check("Early input: repeated and nested pumps share one eight-message allowance on the game thread",
                    ordered && last == 8, "last=" + last);
                if (last > 0 && !SpinWait.SpinUntil(() => client.HasPendingMessages, 2000)) throw new Exception("missing early reply");
                guest.PumpEarlyInput();
                check("Early input: a queued TCP reply reaches the guest before its next regular tick",
                    received.Count == 1 && received[0] == 1, "received=" + received.Count);
                host.Tick(.01f); host.PumpLateInput();
                check("Early input: early, regular and late dispatch share the same 32-message ceiling",
                    ordered && last == 32 && socket.HasPendingMessages, "last=" + last);
                host.PumpEarlyInput();
                check("Early input: a full previous frame does not starve the next one",
                    ordered && last >= 33 && last <= 34, "last=" + last);

                guest.Tick(.01f); guest.PumpLateInput();
                WithPostedWork(() => SimulationPause(check, host, guest, client));
                socket.Send(new NetMessage(NetMsg.Roster, new byte[0]));
                if (!SpinWait.SpinUntil(() => client.HasPendingMessages, 2000)) throw new Exception("missing roster");
                socket.Send(NetCmd.EncResult(2, true, "ok"));
                socket.Send(NetSession.EncSaveNotice(true));
                socket.Send(NetMessage.Pong(0));
                if (!SpinWait.SpinUntil(() => client.QueuedMessageCount >= 4, 2000)) throw new Exception("short reply burst");
                guest.PumpEarlyInput();
                bool blocked = received.Count == 1;
                guest.Tick(.01f); guest.PumpLateInput();
                check("Early input: a preceding roster is applied in FIFO order by the regular tick",
                    blocked && received.Count == 3 && received[1] == -1 && received[2] == 2, "received=" + received.Count);
                socket.Send(NetCmd.EncResult(3, true, "ok"));
                socket.Send(NetSession.EncSaveNotice(false));
                if (!SpinWait.SpinUntil(() => client.QueuedMessageCount >= 2, 2000)) throw new Exception("missing save reply");
                guest.PumpEarlyInput();
                check("Early input: an active host save holds guest receipts for a regular tick",
                    received.Count == 3 && client.HasPendingMessages, "received=" + received.Count);

                if (last == 33 && !SpinWait.SpinUntil(() => socket.HasPendingMessages, 2000))
                    throw new Exception("missing last burst order");
                host.Tick(.01f); host.PumpLateInput();
                client.Send(NetCmd.EncSquadMove(77, 3, 4, 35));
                if (!SpinWait.SpinUntil(() => socket.HasPendingMessages, 2000)) throw new Exception("missing post-hitch order");
                host.PumpEarlyInput();
                bool drained = last == 35 && !socket.HasPendingMessages;
                host.Tick(NetSession.IdleTimeoutSec + 1f);
                check("Early input: the previous frame hitch cannot expire a peer just heard from",
                    ordered && drained && last == 35 && host.Active, "last=" + last + " drained=" + drained + " reason=" + host.Reason);
            }
        }
        finally { listener.Stop(); }
    }

    private static void SimulationPause(Action<string, bool, string> check, NetSession host, NetSession guest, NetLink client)
    {
        using (new NativeUiRectificationRegressionTests.Scope(typeof(NetPatches), typeof(Time), typeof(NetClock), typeof(ClockFixture),
            typeof(NetRoom), typeof(ZenjectExtensions.Installers.GameInitializer), typeof(ZenjectExtensions.Installers.ScenesManager)))
        {
            Set(typeof(NetPatches), "_session", host);
            Set(typeof(NetPatches), "_s", new MultiplayerSection { Enabled = true });
            Set(typeof(NetPatches), "_hosting", true);
            Set(typeof(NetPatches), "_applied", true);
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = true;
            ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching = false;
            NetRoom.Reset(); NetRoom.Add("p1", host);
            NetClock.ResetRoom(); NetClock.BindPrecision(typeof(ClockFixture));
            Set(typeof(NetClock), "_bound", true);
            Set(typeof(NetClock), "_speed", typeof(ClockFixture).GetProperty("Speed"));
            Set(typeof(NetClock), "_changerInstance", new ClockFixture());
            Set(typeof(NetClock), "_setSpeed", typeof(ClockFixture).GetMethod("SetSpeedMultiplier"));
            ClockFixture.Day = 8; ClockFixture.DayLengthInSeconds = 720; ClockFixture.Speed = 0;
            ClockFixture.SetCurrentDayGts(410);
            NetPatches.AfterSimulationClock();
            NetPatches.AfterSimulationClock();
            bool arrived = SpinWait.SpinUntil(() => {
                while (client.TryReceive(out var frame))
                    if (frame.Type == NetMsg.Clock)
                    {
                        var r = new NetReader(frame.Payload);
                        return r.I32() == 8 && r.F32() == 410 && r.I32() == 720 && r.F32() == 0;
                    }
                return false;
            }, 1000);
            check("Native clock: the host sends its pause before the rest of the world runs", arrived, "arrived=" + arrived);
            host.SendTo(NetClock.Capture());
            if (!SpinWait.SpinUntil(() => {
                while (((INetOrderedInbox)client).TryPeek(out var frame))
                {
                    if (frame.Type == NetMsg.Clock) return true;
                    if (frame.Type != NetMsg.Ping && frame.Type != NetMsg.Pong) throw new Exception("unexpected frame before pause");
                    client.TryReceive(out _);
                }
                return false;
            }, 1000)) throw new Exception("missing TCP pause");
            Set(typeof(NetPatches), "_session", guest);
            Set(typeof(NetPatches), "_hosting", false);
            Time.frameCount++;
            Set(typeof(NetPatches), "_guestReadySent", true);
            typeof(NetSession).GetField("_worldReadySent", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(guest, true);
            ClockFixture.Speed = 7; ClockFixture.SetCurrentDayGts(409);
            int samples = 0;
            guest.OnClock = msg => { samples++; NetClock.Receive(msg, 0); };
            NetPatches.BeforeSimulation();
            check("Native clock: the guest resumes from a hitch paused, before consuming a stale 7x step",
                samples == 1 && ClockFixture.Speed == 0 && ClockFixture.CurrentDayGameplaySeconds == 410,
                "samples=" + samples + " speed=" + ClockFixture.Speed);
            guest.OnClock = null;
            guest.Tick(.01f); guest.PumpLateInput();
        }
    }

    private static void EarlyTcpBarriers(Action<string, bool, string> check, NetSession host, Func<int> last)
    {
        using (new NativeUiRectificationRegressionTests.Scope(typeof(NetPatches), typeof(Time), typeof(Ifz.SaveHandler),
            typeof(ZenjectExtensions.Installers.GameInitializer), typeof(ZenjectExtensions.Installers.ScenesManager)))
        {
            Set(typeof(NetPatches), "_session", host);
            Set(typeof(NetPatches), "_s", new MultiplayerSection { Enabled = true });
            Set(typeof(NetPatches), "_hosting", true);
            Set(typeof(NetPatches), "_applied", true);
            Set(typeof(NetPatches), "_nativeSavesInProgress", 0);
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = true;
            ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching = false;
            Ifz.SaveHandler.LoadingData = false;
            var peers = (List<NetSession>)typeof(NetPatches).GetField("_hostSessions", Hidden).GetValue(null);
            peers.Clear(); peers.Add(host);
            var queue = (Queue<Action>)typeof(NetPatches).GetField("_mainThreadWork", Hidden).GetValue(null);
            lock (typeof(NetPatches).GetField("MainThreadWorkGate", Hidden).GetValue(null))
            {
                Action[] saved = queue.ToArray();
                queue.Clear();
                void StartFrame()
                {
                    Time.frameCount++;
                    NetPatches.BeforeSimulation();
                    NetPatches.TickEarlyInput();
                }
                try
                {
                    Set(typeof(NetPatches), "_postedWorkOpen", false);
                    StartFrame();
                    Set(typeof(NetPatches), "_postedWorkOpen", true);
                    Set(typeof(NetPatches), "_nativeSavesInProgress", 1);
                    StartFrame();
                    Set(typeof(NetPatches), "_nativeSavesInProgress", 0);
                    Ifz.SaveHandler.LoadingData = true;
                    StartFrame();
                    Ifz.SaveHandler.LoadingData = false;
                    ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching = true;
                    StartFrame();
                    ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching = false;
                    check("Early input: shutdown, save, load and scene switching leave TCP orders untouched",
                        last() == 0, "last=" + last());
                    bool ran = false;
                    NetPatches.Post(() => ran = true);
                    StartFrame();
                    check("Early input: posted main-thread cleanup precedes new commands without running early",
                        !ran && queue.Count == 1 && last() == 0, "ran=" + ran + " last=" + last());
                    typeof(NetPatches).GetMethod("DrainMainThreadWork", Hidden).Invoke(null, null);
                    Time.frameCount++;
                    NetPatches.BeforeSimulation();
                    check("Native input: a host running simulation before the runner starts with the queued orders",
                        ran && last() == 8, "last before native work=" + last());
                    NetPatches.TickEarlyInput();
                    check("Early input: a ready host resumes once the previous work is drained",
                        ran && last() == 8, "ran=" + ran + " last=" + last());
                }
                finally
                {
                    queue.Clear();
                    foreach (Action item in saved) queue.Enqueue(item);
                }
            }
        }
    }

    private static void WithPostedWork(Action test)
    {
        var queue = (Queue<Action>)typeof(NetPatches).GetField("_mainThreadWork", Hidden).GetValue(null);
        lock (typeof(NetPatches).GetField("MainThreadWorkGate", Hidden).GetValue(null))
        {
            Action[] saved = queue.ToArray();
            bool wasOpen = (bool)typeof(NetPatches).GetField("_postedWorkOpen", Hidden).GetValue(null);
            try
            {
                // Like Apply, a new room gets its own live work queue after prior shutdown.
                typeof(NetPatches).GetMethod("OpenPostedWork", Hidden).Invoke(null, null);
                test();
            }
            finally
            {
                queue.Clear();
                foreach (Action item in saved) queue.Enqueue(item);
                Set(typeof(NetPatches), "_postedWorkOpen", wasOpen);
            }
        }
    }

    private static void LateTcpRoom(Action<string, bool, string> check)
    {
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        var late = typeof(ModPackRunner).GetMethod("LateUpdate", instance);
        var runner = new ModPackRunner();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            using (new NativeUiRectificationRegressionTests.Scope(typeof(NetPatches), typeof(Time), typeof(Application),
                typeof(QualitySettings), typeof(OnDemandRendering), typeof(PlayerPrefs),
                typeof(ZenjectExtensions.Installers.GameInitializer), typeof(ZenjectExtensions.Installers.ScenesManager)))
            using (var client = NetLink.Connect("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port))
            using (var socket = NetLink.Accepted(listener.AcceptTcpClient()))
            using (var host = new NetSession(NetRole.Host, ModPackInfo.Version) { Diagnostic = true })
            {
                if (!SpinWait.SpinUntil(() => client.Connected && socket.Connected, 1500))
                    throw new Exception("late TCP pair did not connect");
                host.HostOn(socket, 0);
                typeof(NetSession).GetField("_phase", instance).SetValue(host, NetPhase.Active);
                var synced = typeof(NetSession).GetProperty("WorldSynchronized");
                synced.SetValue(host, true);
                Set(typeof(NetPatches), "_session", host);
                Set(typeof(NetPatches), "_s", new MultiplayerSection { Enabled = true });
                Set(typeof(NetPatches), "_hosting", true);
                Set(typeof(NetPatches), "_applied", true);
                var peers = (List<NetSession>)typeof(NetPatches).GetField("_hostSessions", Hidden).GetValue(null);
                peers.Clear(); peers.Add(host);
                Application.targetFrameRate = 30;
                QualitySettings.vSyncCount = 0;
                OnDemandRendering.renderFrameInterval = 1;
                PlayerPrefs.SetInt("FrameRateTarget", 75);
                int commands = 0, thread = 0;
                long received = 0;
                host.OnCommand = msg => {
                    commands++; thread = Thread.CurrentThread.ManagedThreadId;
                    received = msg.ReceivedAt;
                    host.SendTo(NetCmd.EncResult(new NetReader(msg.Payload).U16(), true, "ok"));
                };
                host.Tick(.01f);
                if (!SpinWait.SpinUntil(() => socket.RttMs >= 0 && socket.HasPendingMessages, 1000))
                    throw new Exception("initial TCP heartbeat did not complete");
                host.Tick(.01f);
                long start = Stopwatch.GetTimestamp();
                client.Send(NetCmd.EncSquadMove(77, 2, 3, 9));
                bool waiting = SpinWait.SpinUntil(() => socket.HasPendingMessages, 1000);
                long queued = Stopwatch.GetTimestamp();
                bool noWorkerDispatch = commands == 0;
                ZenjectExtensions.Installers.GameInitializer.IsGameStarted = false;
                late.Invoke(runner, null);
                ZenjectExtensions.Installers.GameInitializer.IsGameStarted = true;
                ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching = true;
                late.Invoke(runner, null);
                ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching = false;
                synced.SetValue(host, false);
                late.Invoke(runner, null);
                synced.SetValue(host, true);
                Set(typeof(NetPatches), "_nativeSavesInProgress", 1);
                late.Invoke(runner, null);
                Set(typeof(NetPatches), "_nativeSavesInProgress", 0);
                check("Late input: a TCP command waits through loading and native saves on the game thread",
                    waiting && noWorkerDispatch && commands == 0 && socket.HasPendingMessages, "commands=" + commands);
                late.Invoke(runner, null);
                bool ack = SpinWait.SpinUntil(() => {
                    while (client.TryReceive(out NetMessage reply))
                        if (reply.Type == NetMsg.CmdResult)
                        {
                            var result = new NetReader(reply.Payload);
                            return result.U16() == 9 && result.Bool() && reply.ReceivedAt >= queued;
                        }
                    return false;
                }, 500);
                check("Late input: runner confirms already queued TCP intents before the next Update",
                    commands == 1 && thread == Thread.CurrentThread.ManagedThreadId && ack && !socket.HasPendingMessages,
                    "commands=" + commands + " ack=" + ack);
                check("Late input: TCP receive timestamp precedes main thread dispatch",
                    received >= start && received <= queued, "timestamp=" + received);
                check("TCP display: a synchronized player keeps the 30 FPS cap and render cadence",
                    Application.targetFrameRate == 30 && QualitySettings.vSyncCount == 0
                    && OnDemandRendering.renderFrameInterval == 1 && PlayerPrefs.GetInt("FrameRateTarget") == 75, "");
                Application.targetFrameRate = 165;
                QualitySettings.vSyncCount = 1;
                OnDemandRendering.renderFrameInterval = 2;
                host.Tick(.01f);
                check("Late input: the next regular update cannot apply the order twice", commands == 1, "commands=" + commands);
                check("TCP display: changing refresh rate and render interval mid-session takes effect",
                    Application.targetFrameRate == 165 && QualitySettings.vSyncCount == 1
                    && OnDemandRendering.renderFrameInterval == 2 && PlayerPrefs.GetInt("FrameRateTarget") == 75, "");
                Application.targetFrameRate = -1;
                QualitySettings.vSyncCount = 0;
                OnDemandRendering.renderFrameInterval = 1;
                client.Send(NetCmd.EncSquadMove(77, 3, 4, 10));
                waiting = SpinWait.SpinUntil(() => socket.HasPendingMessages, 1000);
                typeof(ModPackRunner).GetField("_runtimeClosed", instance).SetValue(runner, true);
                late.Invoke(runner, null);
                var update = typeof(ModPackRunner).GetMethod("Update", instance);
                update.Invoke(runner, null);
                check("Late input: shutdown skips incoming commands", waiting && commands == 1 && socket.HasPendingMessages,
                    "commands=" + commands);
                int beforeWorld = -1;
                typeof(ModPackRunner).GetField("_runtimeClosed", instance).SetValue(runner, false);
                typeof(ModPackRunner).GetField("_perfTick", instance).SetValue(runner, (Action)delegate
                {
                    beforeWorld = commands;
                    // This isolated link has no live world or real room to advance.
                    Set(typeof(NetPatches), "_applied", false);
                });
                update.Invoke(runner, null);
                check("Early input: the runner dispatches before the first world tick exactly once",
                    beforeWorld == 2 && commands == 2 && thread == Thread.CurrentThread.ManagedThreadId,
                    "beforeWorld=" + beforeWorld + " commands=" + commands);
                check("TCP display: early dispatch preserves an uncapped game and the stored preference",
                    Application.targetFrameRate == -1 && QualitySettings.vSyncCount == 0
                    && OnDemandRendering.renderFrameInterval == 1 && PlayerPrefs.GetInt("FrameRateTarget") == 75, "");
                Set(typeof(NetPatches), "_applied", true);
                CheckSimulationOrder(check, host, client, socket);
            }
        }
        finally { listener.Stop(); }
    }

    private static void CheckSimulationOrder(Action<string, bool, string> check, NetSession host, NetLink client, NetLink socket)
    {
        // QueuedMessageCount includes a reservation while the TCP reader is still
        // filling the last payload. Wait for complete frames before each callback.
        var incoming = (ConcurrentQueue<NetMessage>)typeof(NetLink).GetField("_inbox",
            BindingFlags.Instance | BindingFlags.NonPublic).GetValue(socket);
        int delivered = 0, sent = 0;
        bool ordered = true;
        host.OnCommand = msg => ordered &= new NetReader(msg.Payload).U16() == ++delivered;
        void Send(int count)
        {
            for (int i = 0; i < count; i++) client.Send(NetCmd.EncSquadMove(77, 2, 3, (ushort)++sent));
            if (!SpinWait.SpinUntil(() => incoming.Count >= sent - delivered, 2000))
                throw new Exception("missing split input burst");
        }
        host.Tick(.01f); NetPatches.TickLateInput();
        Time.frameCount++;
        Send(3);
        NetPatches.BeforeSimulation();
        int first = delivered;
        Send(8);
        NetPatches.TickEarlyInput(); NetPatches.TickEarlyInput();
        check("Native first: commands arriving during simulation use only the five unspent early slots",
            first == 3 && delivered == 8 && ordered, "before=" + first + " after=" + delivered);
        host.Tick(.01f); NetPatches.TickLateInput();
        Time.frameCount++;
        NetPatches.TickEarlyInput(); host.Tick(.01f);
        Send(3);
        NetPatches.BeforeSimulation(); NetPatches.BeforeSimulation();
        first = delivered;
        Send(8);
        NetPatches.TickLateInput(); NetPatches.TickLateInput();
        check("Runner first: simulation and LateUpdate share eight slots, without reopening the frame",
            first == 14 && delivered == 19 && ordered, "before=" + first + " after=" + delivered);
        host.Tick(.01f);
        check("Native input: the regular tick drains the remainder once in order", ordered && delivered == sent,
            "delivered=" + delivered + " sent=" + sent);
        Time.frameCount++;
        NetPatches.TickEarlyInput(); host.Tick(.01f);
        Send(1);
        NetPatches.BeforeSimulation();
        Send(1);
        // The runner's late poll is optional. A regular tick must arm the
        // next early poll even if the late callback was skipped entirely.
        bool held = delivered == sent - 1;
        Time.frameCount++;
        NetPatches.BeforeSimulation();
        check("Native input: skipping LateUpdate cannot strand the next frame's first order",
            held && ordered && delivered == sent, "held=" + held + " delivered=" + delivered + " sent=" + sent);
    }

    private static void RelayBeforePeers(Action<string, bool, string> check)
    {
        var merge = typeof(MenuInject).GetMethod("MergeRoom", Hidden);
        var target = typeof(MenuInject).GetMethod("TitleRoomTarget", Hidden);
        var useCloud = typeof(NetPatches).GetMethod("ShouldUseCloudflare", Hidden);
        foreach (bool cloudFirst in new[] { true, false })
        {
            var cloud = new NetLobby.Room { WorldId = "world", RoomId = "opening", Code = "ABC234",
                SignalUrl = "wss://example.test/v1/rooms/ABC234/signal", Transport = "webrtc" };
            var relay = new NetLobby.Room { WorldId = "world", RoomId = "opening", Code = "DEF456",
                SteamId = "76561198000000001", Relay = "TRN234", Port = 7777, Ip = "192.168.0.7" };
            var rows = new List<NetLobby.Room> { cloudFirst ? cloud : relay };
            merge.Invoke(null, new object[] { rows, cloudFirst ? relay : cloud });
            object[] args = { rows[0], null };
            string address = (string)target.Invoke(null, args);
            bool p2p = (bool)useCloud.Invoke(null, new object[] { rows[0], address });
            bool cloudByCode = (bool)useCloud.Invoke(null, new object[] { rows[0], "ABC234" });
            check("Relay route: mixed directory entry selects its server and preserves fallback " + cloudFirst,
                rows.Count == 1 && address == "TRN234" && (string)args[1] == "服务器中转" && !p2p && cloudByCode,
                "address=" + address + " route=" + args[1] + " cloud=" + p2p);
        }
    }

    private static void LatencySummary(Action<string, bool, string> check)
    {
        var samples = new NetLatencySamples();
        bool empty = samples.SmoothedMs < 0 && samples.Summary("测试") == "";
        samples.Record(30);
        samples.Record(100);
        samples.Record(120);
        samples.Record(40);
        string summary = samples.Summary("测试");
        check("Order latency: raw 100 ms boundary and peak survive smoothing",
            empty && samples.SmoothedMs < 100 && samples.LastMs == 40 && summary.Contains("2/4")
                && summary.Contains("120 ms"), summary);
    }

    private static void TcpHeartbeatWithoutUnity(Action<string, bool, string> check)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            using (var guest = NetLink.Connect("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port))
            using (var host = NetLink.Accepted(listener.AcceptTcpClient()))
            {
                if (!SpinWait.SpinUntil(() => guest.Connected && host.Connected, 1500))
                    throw new Exception("TCP test pair did not connect");
                var stalled = Stopwatch.StartNew();
                guest.Tick(1.01f);
                bool measured = SpinWait.SpinUntil(() => guest.RttMs >= 0, 500);
                check("TCP latency: network threads finish a heartbeat during a game frame stall",
                    measured && host.Connected && guest.Connected, "measured=" + measured);
                guest.OnPong(1);
                string summary = ((INetLatency)guest).RoundTrips.Summary("往返");
                check("TCP latency: duplicate pongs do not inflate the sample count", summary.Contains("/1"), summary);
                guest.Send(new NetMessage(NetMsg.Command, new byte[] { 1, 2, 3 }));
                bool received = false;
                SpinWait.SpinUntil(() => {
                    NetMessage message;
                    while (host.TryReceive(out message))
                        if (message.Type == NetMsg.Command) return received = message.Payload[2] == 3;
                    return false;
                }, 1000);
                check("TCP latency: world commands still require main-thread dispatch", received, "received=" + received);
                long start = Stopwatch.GetTimestamp(), arrival = 0;
                host.Send(new NetMessage(NetMsg.Clock, new byte[16]));
                bool clock = SpinWait.SpinUntil(() => {
                    NetMessage message;
                    while (guest.TryReceive(out message))
                        if (message.Type == NetMsg.Clock) { arrival = message.ReceivedAt; return true; }
                    return false;
                }, 1000);
                check("TCP clock: timing sample is stamped before the stalled main loop resumes",
                    clock && arrival >= start && arrival <= Stopwatch.GetTimestamp(), "arrival=" + arrival);

                // Neither game loop runs here. Only the guest has ever authorized probes.
                bool next = SpinWait.SpinUntil(() => host.HasPendingMessages && guest.HasPendingMessages, 1850);
                check("TCP heartbeat: the next round trip starts and finishes while both render loops stall",
                    next && host.RttMs < 0 && guest.RttMs >= 0,
                    "guest pending=" + guest.QueuedMessageCount + " host RTT=" + host.RttMs);
                SpinWait.SpinUntil(() => stalled.ElapsedMilliseconds >= 3500 || host.QueuedMessageCount > 2, 3600);
                int held = host.QueuedMessageCount;
                check("TCP heartbeat: long stalls suspend periodic probes and unadopted links stay passive",
                    held >= 1 && held <= 2 && host.RttMs < 0 && host.Connected && guest.Connected,
                    "extra probes=" + held + " host RTT=" + host.RttMs);
                for (int i = 0; i < 20; i++) guest.Tick(30f);
                bool resumed = SpinWait.SpinUntil(() => host.QueuedMessageCount > held, 800);
                bool burst = SpinWait.SpinUntil(() => host.QueuedMessageCount > held + 1, 150);
                check("TCP heartbeat: resuming with large frame deltas emits one probe without catch-up",
                    resumed && !burst && host.Connected && guest.Connected,
                    "new probes=" + (host.QueuedMessageCount - held));
            }
        }
        finally { listener.Stop(); }
    }

    private static void ParallelDirectRoutes(Action<string, bool, string> check)
    {
        TcpListener listener = null;
        NetLink link = null;
        try
        {
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Stopwatch elapsed = Stopwatch.StartNew();
            link = NetLink.ConnectAny(new[] { "192.0.2.1", "127.0.0.1" }, port, 1500);
            bool ready = SpinWait.SpinUntil(
                delegate { return link.Connected || !string.IsNullOrEmpty(link.LastError); }, 700);
            elapsed.Stop();
            check("选路延迟：失效地址不能堵住同时可用的直连地址",
                ready && link.Connected && elapsed.ElapsedMilliseconds < 700,
                "connected=" + link.Connected + " elapsed=" + elapsed.ElapsedMilliseconds + "ms");
        }
        finally
        {
            if (link != null) link.Dispose();
            if (listener != null) listener.Stop();
        }
    }

    private static void LanRoomUsesDirectTcp(Action<string, bool, string> check)
    {
        var remoteRoom = new NetLobby.Room
        {
            Code = "LAN234",
            SignalUrl = "wss://example.test/v1/rooms/LAN234/signal",
            Transport = "webrtc",
            Ip = "192.168.20.9",
            Port = 7888,
            DirectRoutes = new List<string> { "192.168.20.9" }
        };
        var method = typeof(MenuInject).GetMethod("TitleRoomTarget", Hidden);
        object[] remoteArgs = { remoteRoom, null };
        string remoteTarget = method.Invoke(null, remoteArgs) as string;
        string remoteRoute = remoteArgs[1] as string;
        int port = (int)typeof(MenuInject).GetMethod("TitleJoinPort", Hidden)
            .Invoke(null, new object[] { remoteRoom });
        MethodInfo cloudflare = typeof(NetPatches).GetMethod("ShouldUseCloudflare", Hidden);
        bool remoteByCode = cloudflare != null && (bool)cloudflare.Invoke(null,
            new object[] { remoteRoom, remoteRoom.Code });
        check("选路延迟：远端玩家不会因大厅行里的房主私网地址被强拉去直连",
            remoteTarget == remoteRoom.Code && remoteRoute == "Cloudflare P2P"
                && port == 7777 && remoteByCode,
            "target=" + remoteTarget + " route=" + remoteRoute + " port=" + port);
        bool manualIp = cloudflare == null || (bool)cloudflare.Invoke(null,
            new object[] { remoteRoom, "192.168.20.9" });
        check("选路延迟：只有显式直连目标才绕过 Cloudflare 分支",
            cloudflare != null && !manualIp,
            "manualIp=" + manualIp);
    }

    private sealed class ProbeServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly Thread _thread;
        private readonly int _delayMs;
        public readonly string Url;

        public ProbeServer(int delayMs)
        {
            _delayMs = delayMs;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Url = "http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port;
            _thread = new Thread(Run) { IsBackground = true };
            _thread.Start();
        }

        private void Run()
        {
            try
            {
                while (true)
                {
                    TcpClient client = _listener.AcceptTcpClient();
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        try
                        {
                            using (client)
                            {
                                NetworkStream stream = client.GetStream();
                                byte[] request = new byte[2048];
                                stream.Read(request, 0, request.Length);
                                Thread.Sleep(_delayMs);
                                byte[] response = System.Text.Encoding.ASCII.GetBytes(
                                    "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}");
                                stream.Write(response, 0, response.Length);
                            }
                        }
                        catch (Exception) { }
                    });
                }
            }
            catch (Exception) { }
        }

        public void Dispose()
        {
            _listener.Stop();
            _thread.Join(200);
        }
    }

    private static void HostRelayOrderUsesMeasuredLatency(Action<string, bool, string> check)
    {
        using (var slow = new ProbeServer(140))
        using (var fast = new ProbeServer(5))
        {
            NetLobby.Request(slow.Url + "/api/relay?room=ORDER1", "GET", null, 1000, false);
            NetLobby.Request(fast.Url + "/api/relay?room=ORDER1", "GET", null, 1000, false);
            var urls = new List<string> { slow.Url, fast.Url };
            var method = typeof(NetLobby).GetMethod("PreferLowestLatency", Hidden);
            if (method != null) method.Invoke(null, new object[] { urls });
            check("开房选路：房主优先为实测更快的服务器预留中转座位",
                method != null && urls[0] == fast.Url,
                "order=" + string.Join(",", urls));
        }
    }

    private static void TransportDisplay(Action<string, bool, string> check)
    {
        string direct = NetView.RouteLabel("webrtc-p2p", "host");
        string punch = NetView.RouteLabel("webrtc-p2p", "srflx");
        string turn = NetView.RouteLabel("webrtc-relay", "relay");
        string lan = NetView.RouteLabel("tcp", "direct");
        string line = NetView.HudLine(true, "朋友", 38f, true, false, "", "webrtc-p2p", "host");
        check("Network path display: native HUD names the selected route and measured RTT",
            direct == "P2P 直连" && punch == "P2P 打洞" && turn == "Cloudflare 中转"
                && lan == "TCP 直连" && line.Contains("P2P 直连 · 38 ms"),
            line);
    }

    private sealed class Link : INetLink
    {
        public readonly List<NetMessage> Sent = new List<NetMessage>();
        public readonly Queue<NetMessage> Incoming = new Queue<NetMessage>();
        public bool Connected { get { return true; } }
        public bool HasPendingMessages { get { return Incoming.Count > 0; } }
        public float RttMs { get { return 0f; } }
        public event Action<string> OnDropped { add { } remove { } }
        public void Send(NetMessage message) { Sent.Add(message); }
        public bool TryReceive(out NetMessage message)
        { message = Incoming.Count == 0 ? null : Incoming.Dequeue(); return message != null; }
        public void Tick(float dt) { }
        public void OnPong(ushort id) { }
        public void Dispose() { }
    }

    private static Dictionary<FieldInfo, object> SaveFields(Type type)
    {
        var saved = new Dictionary<FieldInfo, object>();
        foreach (FieldInfo field in type.GetFields(Hidden | BindingFlags.Public))
            if (!field.IsInitOnly && !field.IsLiteral) saved[field] = field.GetValue(null);
        return saved;
    }

    private static void Set(Type type, string name, object value)
    { type.GetField(name, Hidden).SetValue(null, value); }

    private static void Restore(Dictionary<FieldInfo, object> saved)
    { foreach (var field in saved) field.Key.SetValue(null, field.Value); }

    private static void StalledGuestMotion(Action<string, bool, string> check)
    {
        var saved = SaveFields(typeof(NetUnits));
        var index = (IDictionary)typeof(NetUnits).GetField("Index", Hidden).GetValue(null);
        var actor = new FullAuditEntityLifecycleRegressionTests.Person { Id = "stall-resident" };
        var link = new Link();
        try
        {
            Set(typeof(NetUnits), "_bound", true);
            Set(typeof(NetUnits), "_position", actor.GetType().GetProperty("Position"));
            Set(typeof(NetUnits), "_transform", null);
            index[actor.Id] = actor;
            using (var session = new NetSession(NetRole.Client, ModPackInfo.Version) { Diagnostic = true })
            {
                session.JoinOn(link, 0);
                typeof(NetSession).GetField("_phase", BindingFlags.Instance | BindingFlags.NonPublic)
                    .SetValue(session, NetPhase.Active);
                typeof(NetSession).GetProperty("WorldSynchronized").SetValue(session, true);
                typeof(NetPatches).GetMethod("Wire", Hidden).Invoke(null, new object[] { session });
                float beforeReceipt = -1;
                session.OnCmdResult = m => beforeReceipt = actor.Position.x;
                for (uint i = 1; i <= 8; i++)
                {
                    NetMessage msg = NetCmd.EncUnits(new List<UnitState> { new UnitState { Id = actor.Id, X = i } });
                    msg.FastSequence = i;
                    link.Incoming.Enqueue(msg);
                    if (i == 4) link.Incoming.Enqueue(new NetMessage(NetMsg.CmdResult, null));
                }
                session.Tick(.6f);
                check("Guest hitch: contiguous live positions collapse on each side of a receipt",
                    session.Active && actor.PositionWrites == 2 && beforeReceipt == 4 && actor.Position.x == 8,
                    "writes=" + actor.PositionWrites + " before=" + beforeReceipt + " final=" + actor.Position.x);
            }
        }
        finally { index.Remove(actor.Id); Restore(saved); }
    }

    private static void GroupDelivery(Action<string, bool, string> check)
    {
        var saved = SaveFields(typeof(NetGroups));
        var handles = (Dictionary<object, int>)typeof(NetHost).GetField("Handles", Hidden).GetValue(null);
        var byHandle = (Dictionary<int, object>)typeof(NetHost).GetField("ByHandle", Hidden).GetValue(null);
        var oldHandles = new Dictionary<object, int>(handles);
        var oldByHandle = new Dictionary<int, object>(byHandle);
        object oldNextHandle = typeof(NetHost).GetField("_nextHandle", Hidden).GetValue(null);
        var coopFields = SaveFields(typeof(NetCoop));
        var owners = (IDictionary)typeof(NetCoop).GetField("SquadOwner", Hidden).GetValue(null);
        var colonies = (IDictionary)typeof(NetCoop).GetField("Colonies", Hidden).GetValue(null);
        var oldOwners = new Hashtable(owners); var oldColonies = new Hashtable(colonies);
        var colonyHandles = new Dictionary<List<int>, int[]>();
        foreach (object colony in colonies.Values)
        {
            var list = (List<int>)colony.GetType().GetField("SquadHandles").GetValue(colony);
            colonyHandles[list] = list.ToArray();
        }
        Object[] scenes;
        bool hadScenes = Resources.All.TryGetValue(typeof(Zenject.SceneContext), out scenes);
        float oldNow = Controllers.Time.TimeController.GameplayTime, oldWall = Time.unscaledTime;
        var controller = new Gameplay.Units.SquadsController();
        var scene = new Zenject.SceneContext();
        scene.Container.Values[typeof(Gameplay.Units.SquadsController)] = controller;
        try
        {
            Resources.All[typeof(Zenject.SceneContext)] = new Object[] { scene };
            GameBridge.ClearResolveCache(); NetGroups.Unbind();
            Set(typeof(NetGroups), "_bound", true);
            Set(typeof(NetGroups), "_id", typeof(Gameplay.Units.Group).GetProperty("Id"));
            Set(typeof(NetGroups), "_type", typeof(Gameplay.Units.Group).GetProperty("Type"));
            Set(typeof(NetGroups), "_characters", typeof(Squad).GetProperty("Characters"));
            Set(typeof(NetGroups), "_groups", null);
            Set(typeof(NetGroups), "_transform", typeof(Component).GetProperty("transform"));
            Set(typeof(NetGroups), "_position", typeof(Transform).GetProperty("position"));
            NetGroups.MaxPerMessage = 64; Time.unscaledTime = 10f;
            Controllers.Time.TimeController.GameplayTime = 10f;
            for (int i = 0; i < 200; i++)
                controller.StubSquads.Add(new Squad { Id = "latency-squad-" + i, Type = "squad",
                    transform = new Transform { position = new Vector3(i, 0f, 0f) } });
            var received = new HashSet<string>(); bool bounded = true;
            for (int frame = 0; frame < 4; frame++)
            {
                foreach (var group in controller.StubSquads)
                {
                    Vector3 p = group.transform.position;
                    group.transform.position = new Vector3(p.x + 1f, p.y, p.z);
                }
                List<GroupState> packet = NetGroups.Collect();
                bounded &= packet.Count <= 64;
                foreach (GroupState group in packet) received.Add(group.Id);
            }
            check("同步延迟：两百支持续移动队伍四轮内全部送达且每包仍有上限",
                bounded && received.Count == 200, "received=" + received.Count + "/200");

            List<GroupState> full = NetGroups.Collect(true);
            check("入房同步：私人队伍快照包含限额以后的全部队伍",
                full.Count == 200, "snapshot=" + full.Count + "/200");
            var link = new Link();
            using (var session = new NetSession(NetRole.Host, "latency-regression") { Diagnostic = true })
            {
                NetSession previous = NetRoom.SessionOf("p1");
                NetRoom.Add("p1", session);
                try
                {
                session.SeatFor = delegate { return "p1"; };
                SignedHandshake.AutoHostOn(session, link, 42);
                link.Incoming.Enqueue(new NetMessage(NetMsg.Hello, new NetWriter()
                    .I32(NetSession.ProtoVersion).Text("latency-regression").Text("guest")
                    .Text("").Text("").Text("latency-guest").Build()));
                session.Tick(0.01f); link.Sent.Clear();
                typeof(NetPatches).GetMethod("SendInitialState", Hidden).Invoke(null, new object[] { session });
                for (int tick = 0; tick < 1000 && session.SendingBaseline && session.Active; tick++) session.Tick(0f);
                int packets = 0; var joined = new HashSet<string>(); bool packetCap = true;
                foreach (NetMessage message in link.Sent)
                {
                    if (message.Type != NetMsg.Groups) continue;
                    List<GroupState> decoded = NetCmd.DecGroups(message.Payload);
                    packetCap &= decoded.Count <= 64; packets++;
                    foreach (GroupState group in decoded) joined.Add(group.Id);
                }
                check("入房同步：真实会话将两百支队伍完整拆成四包",
                    session.Active && session.WorldSynchronized && !session.SendingBaseline
                        && packetCap && packets == 4 && joined.Count == 200,
                    "packets=" + packets + " received=" + joined.Count + "/200");
                check("入房同步：基线不再夹带无人消费的重复移动快照",
                    !link.Sent.Exists(m => m.Type == NetMsg.Snapshot),
                    "units and groups already carry the renderable world baseline");
                }
                finally
                {
                    NetRoom.Remove("p1");
                    if (previous != null) NetRoom.Add("p1", previous);
                }
            }

            controller.StubSquads.RemoveRange(1, 199); NetGroups.Reset();
            NetGroups.Collect();
            controller.StubSquads[0].transform.position = new Vector3(999f, 0f, 2f);
            NetGroups.Collect(true);
            List<GroupState> existingGuest = NetGroups.Collect();
            check("入房同步：私人快照不能吞掉已有客人尚未收到的队伍移动",
                existingGuest.Count == 1 && existingGuest[0].X == 999f,
                "newcomer snapshots cannot advance the room broadcast baseline");

            Time.unscaledTime = 16f;
            List<GroupState> pausedResync = NetGroups.Collect();
            check("暂停同步：游戏时钟不动时仍按实际时间补发队伍状态",
                pausedResync.Count == 1, "gameplay time remains 10 while wall time reaches 16");
            check("队伍同步：校准后静止队伍不占用下一轮带宽", NetGroups.Collect().Count == 0,
                "refresh must not turn into continuous full snapshots");
            NetGroups.Reset();
            check("队伍同步：换世界重置后相同队伍仍重新发送", NetGroups.Collect().Count == 1,
                "a previous room's baseline cannot suppress a new world");

            // A receive-only guest copy uses the same native group class. The
            // final host position must converge after movement stops even when it
            // is closer than the anti-jitter pathfinding threshold.
            controller.StubSquads[0].StubPos = new Vector3(0f, 0f, 0f);
            controller.StubSquads[0].MoveCount = 0;
            Time.unscaledTime = 100f;
            NetGroups.Reset();
            Set(typeof(NetGroups), "_bound", true);
            Set(typeof(NetGroups), "_moveTo",
                typeof(Gameplay.Units.Group).GetMethod("MoveTo", BindingFlags.Public | BindingFlags.Instance));
            var index = (IDictionary)typeof(NetGroups).GetField("Index", Hidden).GetValue(null);
            var lastTarget = (IDictionary)typeof(NetGroups).GetField("LastTarget", Hidden).GetValue(null);
            index["settle-squad"] = controller.StubSquads[0];
            lastTarget["settle-squad"] = new[] { 0f, 0f };
            var settleState = new GroupState
            {
                Id = "settle-squad", X = 3f, Z = 0f, Members = 3,
                Owner = "p1", Handle = 1, Draft = "squad"
            };
            typeof(NetGroups).GetMethod("Follow", Hidden).Invoke(null, new object[] { settleState });
            check("队伍同步：未越过重寻路门槛时先保持原目标以防抖动",
                controller.StubSquads[0].MoveCount == 0,
                "moves=" + controller.StubSquads[0].MoveCount);
            Time.unscaledTime = 100.3f;
            NetGroups.ApplyPending();
            check("队伍同步：房主停下后客机最终落到准确位置",
                controller.StubSquads[0].MoveCount == 1
                    && Math.Abs(controller.StubSquads[0].LastMoveTarget.x - 3f) < 0.01f,
                "moves=" + controller.StubSquads[0].MoveCount
                    + " target=" + controller.StubSquads[0].LastMoveTarget.x);
            ((Squad)controller.StubSquads[0]).Characters.Add(new object());
            controller.StubSquads[0].transform.position = new Vector3(4f, 0f, 0f);
            Time.unscaledTime = 110f;
            NetGroups.Reset();
            NetGroups.Collect();
            bool membershipOnReliable = NetGroups.LastCollectedNeedsReliable;
            controller.StubSquads[0].transform.position = new Vector3(5f, 0f, 0f);
            List<GroupState> fastMarch = NetGroups.Collect();
            check("WebRTC fast state: squad composition stays reliable while pure movement can use fast",
                membershipOnReliable && fastMarch.Count == 1
                    && !NetGroups.LastCollectedNeedsReliable,
                "membershipReliable=" + membershipOnReliable
                    + " movementReliable=" + NetGroups.LastCollectedNeedsReliable);
            List<GroupState> squadStop = NetGroups.Collect();
            bool squadStopReliable = NetGroups.LastCollectedNeedsReliable;
            int squadQuiet = NetGroups.Collect().Count;
            check("WebRTC fast state: a stopped squad sends one reliable final tail against loss",
                squadStop.Count == 1 && squadStopReliable && squadQuiet == 0,
                "stopCount=" + squadStop.Count + " reliable=" + squadStopReliable
                    + " quiet=" + squadQuiet);
            Time.unscaledTime = 111f;
            controller.StubSquads[0].transform.position = new Vector3(6f, 0f, 0f);
            List<GroupState> jitterStart = NetGroups.Collect();
            bool jitterStartReliable = NetGroups.LastCollectedNeedsReliable;
            controller.StubSquads[0].transform.position = new Vector3(6.1f, 0f, 0f);
            List<GroupState> jitterStop = NetGroups.Collect();
            bool jitterReliable = NetGroups.LastCollectedNeedsReliable;
            check("WebRTC fast state: sub-20cm jitter still produces the reliable stop tail",
                jitterStart.Count == 1 && !jitterStartReliable
                    && jitterStop.Count == 1 && jitterReliable,
                "start=" + jitterStart.Count + " stop=" + jitterStop.Count
                    + " startReliable=" + jitterStartReliable + " stopReliable=" + jitterReliable);
            var alreadyApplied = new GroupState { Id = "settle-squad", FastSequence = 20U };
            typeof(NetGroups).GetMethod("RecordFastApplied", Hidden)
                .Invoke(null, new object[] { alreadyApplied });
            var accepted = new List<GroupState>();
            NetGroups.Apply(new List<GroupState>
            {
                new GroupState { Id = "settle-squad", Members = 0, FastSequence = 19U }
            }, accepted);
            check("WebRTC fast state: stale squad states never reach physical mirror mutations",
                accepted.Count == 0,
                "accepted=" + accepted.Count);
        }
        finally
        {
            NetGroups.Unbind(); Restore(saved);
            handles.Clear(); foreach (var item in oldHandles) handles.Add(item.Key, item.Value);
            byHandle.Clear(); foreach (var item in oldByHandle) byHandle.Add(item.Key, item.Value);
            Set(typeof(NetHost), "_nextHandle", oldNextHandle);
            owners.Clear(); foreach (DictionaryEntry entry in oldOwners) owners.Add(entry.Key, entry.Value);
            colonies.Clear(); foreach (DictionaryEntry entry in oldColonies) colonies.Add(entry.Key, entry.Value);
            foreach (var entry in colonyHandles) { entry.Key.Clear(); entry.Key.AddRange(entry.Value); }
            Restore(coopFields);
            if (hadScenes) Resources.All[typeof(Zenject.SceneContext)] = scenes;
            else Resources.All.Remove(typeof(Zenject.SceneContext));
            GameBridge.ClearResolveCache(); Controllers.Time.TimeController.GameplayTime = oldNow;
            Time.unscaledTime = oldWall;
        }
    }

    private static void ResidentDelivery(Action<string, bool, string> check)
    {
        var saved = SaveFields(typeof(NetUnits));
        var owners = (Dictionary<string, string>)typeof(NetPopulation).GetField("People", Hidden).GetValue(null);
        var oldOwners = new Dictionary<string, string>(owners);
        Object[] scenes;
        bool hadScenes = Resources.All.TryGetValue(typeof(Zenject.SceneContext), out scenes);
        float oldWall = Time.unscaledTime;
        var citizens = new Controllers.CharacterLogic.CitizensController();
        var scene = new Zenject.SceneContext();
        scene.Container.Values[typeof(Controllers.CharacterLogic.CitizensController)] = citizens;
        try
        {
            Resources.All[typeof(Zenject.SceneContext)] = new Object[] { scene };
            GameBridge.ClearResolveCache(); NetUnits.Unbind();
            Set(typeof(NetUnits), "_bound", true);
            Set(typeof(NetUnits), "_id", typeof(PopulationRegressionTests.Resident).GetProperty("Id"));
            Set(typeof(NetUnits), "_position", typeof(PopulationRegressionTests.Resident).GetProperty("Position"));
            Set(typeof(NetUnits), "_transform", null);
            Set(typeof(NetUnits), "_citizens", typeof(Controllers.CharacterLogic.CitizensController).GetProperty("Citizens"));
            Set(typeof(NetUnits), "_workers", null);
            NetUnits.MaxPerTick = 400; Time.unscaledTime = 20f;
            var person = new PopulationRegressionTests.Resident { Id = "latency-person",
                CharacterInfo = new { CharacterId = "latency-person", Age = 32 } };
            citizens.Citizens.Add(person);
            List<UnitState> first = NetUnits.Collect();
            check("居民同步：首次发送创建资料而静止居民不占下一轮带宽",
                first.Count == 1 && !string.IsNullOrEmpty(first[0].Info)
                    && NetUnits.LastCollectedNeedsReliable && NetUnits.Collect().Count == 0,
                "unchanged people should leave queue capacity for actions and moving units");
            person.Position = new Vector3(41f, 0f, 52f);
            List<UnitState> moved = NetUnits.Collect();
            check("居民同步：位置变化仍在下一轮准确发送",
                moved.Count == 1 && moved[0].X == 41f && moved[0].Z == 52f
                    && !NetUnits.LastCollectedNeedsReliable,
                "a stationary baseline cannot suppress movement");
            List<UnitState> stoppedUnit = NetUnits.Collect();
            bool unitStopReliable = NetUnits.LastCollectedNeedsReliable;
            int unitQuiet = NetUnits.Collect().Count;
            check("WebRTC fast state: a stopped resident sends one reliable final tail against loss",
                stoppedUnit.Count == 1 && unitStopReliable && unitQuiet == 0,
                "stopCount=" + stoppedUnit.Count + " reliable=" + unitStopReliable
                    + " quiet=" + unitQuiet);
            Time.unscaledTime = 26f;
            check("居民同步：静止居民定期补发以修复本地漂移",
                NetUnits.Collect().Count == 1, "wall-clock refresh remains active while the game is paused");
            person.IsSoldier = true;
            List<UnitState> role = NetUnits.Collect();
            check("居民同步：原地转职必须立即发送", role.Count == 1 && role[0].Soldier, "role changes are gameplay changes");
            person.Position = new Vector3(41.001f, 0f, 52.001f);
            check("居民同步：线上厘米坐标没有改变时不重复发送", NetUnits.Collect().Count == 0,
                "sub-centimetre float noise must not occupy the transport");
            owners[person.Id] = "p1";
            List<UnitState> ownership = NetUnits.Collect();
            check("居民同步：原地归属变化不能被位置过滤吞掉",
                ownership.Count == 1 && ownership[0].Owner == "p1", "ownership is part of the wire state");
            NetUnits.Apply(new List<UnitState>
            {
                new UnitState { Id = person.Id, X = 80f, Z = 80f, Owner = "p1", Soldier = true,
                    FastSequence = 20U, FastTimestamp = 200UL }
            });
            NetUnits.Apply(new List<UnitState>
            {
                new UnitState { Id = person.Id, X = 10f, Z = 10f, Owner = "p1", Soldier = true,
                    FastSequence = 19U, FastTimestamp = 190UL }
            });
            check("WebRTC fast state: a late older unit packet cannot rewind an applied position",
                Math.Abs(person.Position.x - 80f) < .01f && Math.Abs(person.Position.z - 80f) < .01f,
                "position=" + person.Position.x + "," + person.Position.z);
            NetUnits.Apply(new List<UnitState>
            {
                new UnitState { Id = person.Id, X = 60f, Z = 60f, Owner = "p1", Soldier = true }
            });
            NetUnits.Apply(new List<UnitState>
            {
                new UnitState { Id = person.Id, X = 70f, Z = 70f, Owner = "p1", Soldier = true,
                    FastSequence = 21U, FastTimestamp = 210UL }
            });
            NetUnits.Apply(new List<UnitState>
            {
                new UnitState { Id = person.Id, X = 90f, Z = 90f, Owner = "p1", Soldier = true,
                    FastSequence = 20U, FastTimestamp = 220UL }
            });
            check("WebRTC fast state: reliable corrections establish a new ordering barrier",
                Math.Abs(person.Position.x - 70f) < .01f && Math.Abs(person.Position.z - 70f) < .01f,
                "position=" + person.Position.x + "," + person.Position.z);
            NetUnits.Apply(new List<UnitState>
            {
                new UnitState { Id = person.Id, X = 30f, Z = 30f, Owner = "p1", Soldier = true,
                    FastSequence = 30U, FastTimestamp = 300UL }
            });
            var fencedCorrection = new UnitState
            {
                Id = person.Id, X = 50f, Z = 50f, Owner = "p1", Soldier = true
            };
            FieldInfo watermark = typeof(UnitState).GetField("FastWatermark",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (watermark != null) watermark.SetValue(fencedCorrection, 30U);
            NetUnits.Apply(new List<UnitState> { fencedCorrection });
            NetUnits.Apply(new List<UnitState>
            {
                new UnitState { Id = person.Id, X = 20f, Z = 20f, Owner = "p1", Soldier = true,
                    FastSequence = 30U, FastTimestamp = 310UL }
            });
            check("WebRTC fast state: delayed packet sent before a reliable correction cannot rewind it",
                Math.Abs(person.Position.x - 50f) < .01f && Math.Abs(person.Position.z - 50f) < .01f,
                "position=" + person.Position.x + "," + person.Position.z);
            NetUnits.Apply(new List<UnitState>
            {
                new UnitState { Id = person.Id, X = 80f, Z = 80f, Owner = "p1", Soldier = true,
                    FastSequence = 32U, FastTimestamp = 320UL }
            });
            var olderReliable = new UnitState
            {
                Id = person.Id, X = 40f, Z = 40f, Owner = "p1", Soldier = true
            };
            if (watermark != null) watermark.SetValue(olderReliable, 31U);
            NetUnits.Apply(new List<UnitState> { olderReliable });
            NetUnits.Apply(new List<UnitState>
            {
                new UnitState { Id = person.Id, X = 10f, Z = 10f, Owner = "p1", Soldier = true,
                    FastSequence = 31U, FastTimestamp = 310UL }
            });
            check("WebRTC fast state: a newer fast position cannot be rewound by an older reliable frame",
                Math.Abs(person.Position.x - 80f) < .01f && Math.Abs(person.Position.z - 80f) < .01f,
                "position=" + person.Position.x + "," + person.Position.z);

            citizens.Citizens.Add(new PopulationRegressionTests.Resident { Id = "latency-newborn",
                CharacterInfo = new { CharacterId = "latency-newborn", Age = 1 } });
            NetUnits.CollectFull();
            List<UnitState> afterJoin = NetUnits.Collect();
            UnitState newborn = afterJoin.Find(p => p.Id == "latency-newborn");
            check("居民同步：新客人私人快照不能吞掉其他客人的新居民创建资料",
                newborn != null && !string.IsNullOrEmpty(newborn.Info), "private serialization cannot consume the shared definition refresh");

            citizens.Citizens.Clear();
            for (int i = 0; i < 1000; i++) citizens.Citizens.Add(new PopulationRegressionTests.Resident
            { Id = "latency-load-" + i, CharacterInfo = new { CharacterId = "latency-load-" + i, Age = 30 } });
            NetUnits.CollectFull();
            long actual = 0, unfiltered = 0; int sent = 0, peakPositionRows = 0;
            var corrected = new HashSet<string>();
            for (int tick = 0; tick < 100; tick++)
            {
                Time.unscaledTime = 30f + tick * 0.1f;
                List<UnitState> packet = NetUnits.Collect(); sent += packet.Count;
                if (tick >= 3)
                {
                    peakPositionRows = Math.Max(peakPositionRows, packet.Count);
                    if (tick <= 56) foreach (UnitState update in packet) corrected.Add(update.Id);
                }
                if (packet.Count > 0) actual += NetCmd.EncUnits(packet).Payload.Length;
                var all = new List<UnitState>();
                for (int i = 0; i < 400; i++) all.Add(new UnitState { Id = "latency-load-" + ((tick * 400 + i) % 1000) });
                unfiltered += NetCmd.EncUnits(all).Payload.Length;
            }
            check("居民带宽：千人静止十秒在保留补发时至少减少八成位置流量",
                sent >= 2000 && actual * 5 < unfiltered,
                "sent=" + sent + " filteredBytes=" + actual + " previousPositionBytes=" + unfiltered);
            check("居民带宽：首轮位置校正不挤在同帧，仍在五秒加轮询时间内覆盖全员",
                peakPositionRows <= 100 && corrected.Count == 1000,
                "peak=" + peakPositionRows + " corrected=" + corrected.Count);
            var refreshes = new Dictionary<string, float>();
            int peak = 0, refreshCount = 0;
            bool timely = true;
            for (int tick = 100; tick <= 315; tick++)
            {
                Time.unscaledTime = 30f + tick * 0.1f;
                if (tick == 106) NetUnits.CollectFull();
                int definitions = 0;
                foreach (UnitState update in NetUnits.Collect())
                {
                    if (string.IsNullOrEmpty(update.Info)) continue;
                    definitions++;
                    float last;
                    if (refreshes.TryGetValue(update.Id, out last))
                        timely &= Time.unscaledTime - last >= 15f && Time.unscaledTime - last < 15.4f;
                    else timely &= Time.unscaledTime <= 45.6f;
                    refreshes[update.Id] = Time.unscaledTime;
                }
                peak = Math.Max(peak, definitions);
                refreshCount += definitions;
            }
            check("居民带宽：两轮资料校正分散到不同帧，私人快照不重置公共刷新时钟",
                refreshes.Count == 1000 && refreshCount == 2000 && timely && peak <= 80,
                "people=" + refreshes.Count + " definitions=" + refreshCount + " peak=" + peak + " timely=" + timely);
            citizens.Citizens.Clear(); Time.unscaledTime = 62f; NetUnits.Collect();
            var replacement = new PopulationRegressionTests.Resident { Id = "latency-load-0",
                CharacterInfo = new { CharacterId = "latency-load-0", Age = 30 } };
            citizens.Citizens.Add(replacement); NetUnits.CollectFull();
            List<UnitState> recreated = NetUnits.Collect();
            check("居民同步：离开名单的旧基线被回收，同身份人物重新出现会附带创建资料",
                recreated.Count == 1 && !string.IsNullOrEmpty(recreated[0].Info), "stale records cannot suppress recreation");
            Time.unscaledTime = 78f;
            replacement.CharacterInfo = new { CharacterId = "latency-load-0", Age = 31 };
            List<UnitState> definition = NetUnits.Collect();
            check("居民同步：位置不变时人物资料仍按周期刷新",
                definition.Count == 1 && definition[0].Info.Contains("31"), "metadata refresh survives position filtering");
            Time.unscaledTime = .1f;
            var rewind = NetUnits.Collect();
            check("居民带宽：时钟回退时重发一次资料，随后静止不反复刷新",
                rewind.Count == 1 && !string.IsNullOrEmpty(rewind[0].Info) && NetUnits.Collect().Count == 0,
                "clock rewind refreshes the correction baseline");
            NetUnits.Unbind(); Set(typeof(NetUnits), "_bound", true);
            List<UnitState> reloaded = NetUnits.Collect();
            check("居民同步：换世界后同身份人物重新发送创建资料",
                reloaded.Count == 1 && !string.IsNullOrEmpty(reloaded[0].Info), "unbind must discard broadcast and definition baselines");
        }
        finally
        {
            NetUnits.Unbind(); Restore(saved); Time.unscaledTime = oldWall;
            owners.Clear(); foreach (var entry in oldOwners) owners.Add(entry.Key, entry.Value);
            if (hadScenes) Resources.All[typeof(Zenject.SceneContext)] = scenes;
            else Resources.All.Remove(typeof(Zenject.SceneContext));
            GameBridge.ClearResolveCache();
        }
    }

    private static void CombatDelivery(Action<string, bool, string> check)
    {
        var saved = SaveFields(typeof(NetCombat));
        var unitFields = SaveFields(typeof(NetUnits));
        Object[] scenes;
        bool hadScenes = Resources.All.TryGetValue(typeof(Zenject.SceneContext), out scenes);
        float oldWall = Time.unscaledTime, oldNow = Controllers.Time.TimeController.GameplayTime;
        var citizens = new CombatCitizens();
        var scene = new Zenject.SceneContext();
        scene.Container.Values[typeof(Controllers.CharacterLogic.CitizensController)] = citizens;
        try
        {
            Resources.All[typeof(Zenject.SceneContext)] = new Object[] { scene };
            GameBridge.ClearResolveCache(); NetUnits.Unbind(); NetCombat.Reset();
            Set(typeof(NetUnits), "_bound", true);
            Set(typeof(NetUnits), "_id", typeof(Gameplay.Units.Characters.Character).GetProperty("Id"));
            Set(typeof(NetUnits), "_citizens", typeof(CombatCitizens).GetProperty("Citizens"));
            Set(typeof(NetUnits), "_workers", null);
            NetCombat.Bind(); NetCombat.MaxPerTick = 96; NetCombat.MaxExaminedPerTick = 256;
            Time.unscaledTime = 10f; Controllers.Time.TimeController.GameplayTime = 10f;
            var roster = new List<object>();
            for (int i = 0; i < 130; i++)
            {
                var character = new Gameplay.Units.Characters.Character { Id = "latency-health-" + i };
                roster.Add(character); citizens.Citizens.Add(character);
            }
            int fullCount = NetCombat.CollectFrom(roster).Count + NetCombat.CollectFrom(roster).Count;
            int repeated = NetCombat.CollectFrom(roster).Count;
            check("伤势同步：跨包全量补发扫完一轮即停止，不重复绕圈",
                fullCount == 130 && repeated == 0, "initial=" + fullCount + " repeated=" + repeated);
            NetCombat.Reset();
            var one = new List<object> { roster[0] }; NetCombat.CollectFrom(one);
            ((Gameplay.Units.Characters.Character)roster[0]).Health.SetHp(37f);
            NetCombat.CollectFull();
            List<CombatState> change = NetCombat.CollectFrom(one);
            check("伤势同步：新客人快照不能吞掉其他客人待收的扣血",
                change.Count == 1 && Math.Abs(change[0].Hp01 - 0.37f) < 0.001f,
                "a private join snapshot cannot acknowledge room-wide health updates");
            Time.unscaledTime = 20f;
            check("伤势同步：暂停时仍按实际时间补发校准", NetCombat.CollectFrom(one).Count == 1,
                "gameplay time stays 10 while wall time reaches 20");
        }
        finally
        {
            NetCombat.Unbind(); Restore(saved); NetUnits.Unbind(); Restore(unitFields);
            Time.unscaledTime = oldWall; Controllers.Time.TimeController.GameplayTime = oldNow;
            if (hadScenes) Resources.All[typeof(Zenject.SceneContext)] = scenes;
            else Resources.All.Remove(typeof(Zenject.SceneContext));
            GameBridge.ClearResolveCache();
        }
    }

    private static void SteamSendFailure(Action<string, bool, string> check)
    {
        bool running = Steamworks.SteamAPI.Running;
        var oldSender = Steamworks.SteamNetworking.SendPacket;
        bool closedBefore = Steamworks.SteamNetworking.Closed.Contains(798);
        try
        {
            Steamworks.SteamAPI.Running = true; SteamBridge.Rebond();
            using (var receiver = new SteamLink(797, true))
            using (var sender = new SteamLink(797, false))
            {
                int attempts = 0; bool reliable = true;
                Steamworks.SteamNetworking.SendPacket = delegate(Steamworks.CSteamID id, byte[] data, uint count, Steamworks.EP2PSend mode, int channel)
                {
                    attempts++; reliable &= id.m_SteamID == 797 && mode == Steamworks.EP2PSend.Reliable && channel == 0;
                    receiver.Consume(data, (int)count); return true;
                };
                byte[] payload = new byte[SteamBridge.ChunkBytes * 2 + 31];
                for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i % 251);
                sender.Send(new NetMessage(NetMsg.Snapshot, payload));
                NetMessage received; bool equal = receiver.TryReceive(out received)
                    && received.Type == NetMsg.Snapshot && received.Payload.Length == payload.Length;
                for (int i = 0; equal && i < payload.Length; i++) equal &= payload[i] == received.Payload[i];
                check("Steam发送：正常可靠分片仍完整到达并保持原协议",
                    equal && reliable && attempts == 3 && sender.Connected, "chunks=" + attempts);
                var chunks = new System.Collections.Generic.List<byte[]>();
                // Steam copies the packet inside SendP2PPacket before returning; the stub must
                // do the same now that SteamLink reuses one send buffer per connection.
                Steamworks.SteamNetworking.SendPacket = (id, data, count, mode, channel) =>
                {
                    byte[] copy = new byte[count];
                    Buffer.BlockCopy(data, 0, copy, 0, (int)count);
                    chunks.Add(copy);
                    return true;
                };
                sender.Send(new NetMessage(NetMsg.Snapshot, payload));
                Steamworks.SteamNetworking.SendPacket = delegate { return true; };
                receiver.Consume(chunks[0], chunks[0].Length);
                receiver.Tick(25f);
                for (int i = 1; i < chunks.Count; i++) receiver.Consume(chunks[i], chunks[i].Length);
                check("Steam loading: a fragment just pumped after a hitch survives that frame's elapsed time",
                    receiver.TryReceive(out received) && received.Type == NetMsg.Snapshot && received.Payload.Length == payload.Length,
                    "buffered=" + receiver.BufferedBytes);
            }
            using (var sender = new SteamLink(796, false))
            {
                int attempts = 0, drops = 0; string reason = "";
                sender.OnDropped += delegate(string why) { drops++; reason = why; };
                Steamworks.SteamNetworking.SendPacket = delegate { return ++attempts != 2; };
                sender.Send(new NetMessage(NetMsg.Snapshot, new byte[SteamBridge.ChunkBytes * 3]));
                sender.Send(NetMessage.Ping(5));
                check("Steam发送：中途拒收立即停止后续分片并只报告一次断线",
                    sender.Closed && attempts == 2 && drops == 1 && reason.Contains("send"),
                    "attempts=" + attempts + " drops=" + drops + " reason=" + reason);
            }
            foreach (bool fallback in new[] { false, true })
            using (var probe = new NetSession(NetRole.Client, "latency-regression") { Diagnostic = true })
            {
                Steamworks.SteamNetworking.SendPacket = delegate { return true; };
                probe.ExpectedRelayCode = fallback ? "ABC234" : "";
                probe.JoinOn(new SteamLink(798, false), 42);
                probe.Tick(.01f); probe.Tick(8.1f);
                check("Steam join: only an unanswered dial with a known relay can switch early " + fallback,
                    fallback ? probe.Phase == NetPhase.Dropped && probe.Reason == "handshake stalled"
                        : probe.Phase == NetPhase.Handshaking, "phase=" + probe.Phase);
            }
            Steamworks.SteamNetworking.Closed.Remove(798);
            using (var session = new NetSession(NetRole.Client, "latency-regression") { Diagnostic = true })
            {
                int attempts = 0, drops = 0; string reason = "";
                Steamworks.SteamNetworking.SendPacket = delegate { attempts++; return false; };
                session.OnPeerLeft += delegate(string why) { drops++; reason = why; };
                session.JoinOn(new SteamLink(798, false), 42);
                session.Tick(0.01f); session.Tick(0.01f);
                check("Steam发送：握手首包被拒能在下次会话轮询报告真实原因并释放会话",
                    session.Phase == NetPhase.Dropped && attempts == 1 && drops == 1
                    && reason.Contains("send") && Steamworks.SteamNetworking.Closed.Contains(798),
                    "phase=" + session.Phase + " attempts=" + attempts + " reason=" + reason);
            }
        }
        finally
        {
            Steamworks.SteamNetworking.SendPacket = oldSender; Steamworks.SteamAPI.Running = running;
            if (!closedBefore) Steamworks.SteamNetworking.Closed.Remove(798);
            Steamworks.SteamNetworking.Closed.Remove(796); Steamworks.SteamNetworking.Closed.Remove(797);
            SteamBridge.Rebond();
        }
    }

    private class BaseSample
    {
        private string _secret = "ok";
        public int Ping(int x) { return x + 1; }
        public int Ping(int x, int y) { return x + y; }
    }

    private sealed class DerivedSample : BaseSample { }

    private static void SteamSingleChunkBurstAndCachedBridge(Action<string, bool, string> check)
    {
        FieldInfo f = GameBridge.DeclaredField(typeof(DerivedSample), "_secret");
        MethodInfo m1 = GameBridge.Method(typeof(DerivedSample), "Ping", 1);
        MethodInfo m2 = GameBridge.Method(typeof(DerivedSample), "Ping", 2);
        var sample = new DerivedSample();
        bool bridgeOk = f != null && Equals(f.GetValue(sample), "ok")
            && m1 != null && (int)m1.Invoke(sample, new object[] { 3 }) == 4
            && m2 != null && (int)m2.Invoke(sample, new object[] { 3, 4 }) == 7;
        check("反射缓存：支持基类私有字段和按参数个数区分的重载方法", bridgeOk,
            "field=" + (f != null) + " m1=" + (m1 != null) + " m2=" + (m2 != null));

        bool running = Steamworks.SteamAPI.Running;
        var oldSender = Steamworks.SteamNetworking.SendPacket;
        try
        {
            Steamworks.SteamAPI.Running = true; SteamBridge.Rebond();
            int sent = 0;
            Steamworks.SteamNetworking.SendPacket = delegate { sent++; return true; };
            using (var sender = new SteamLink(799, false))
            {
                sender.Tick(0.01f);
                sent = 0;
                for (int i = 0; i < 10; i++)
                    sender.TrySend(NetMessage.Ping((ushort)(i + 1)));
                sender.Tick(0.01f);
                check("Steam发包：单帧可连续发出多个小帧，不再被 2 块上限卡住",
                    sent == 10, "sent=" + sent);
            }
        }
        finally
        {
            Steamworks.SteamNetworking.SendPacket = oldSender;
            Steamworks.SteamAPI.Running = running;
            Steamworks.SteamNetworking.Closed.Remove(799);
            SteamBridge.Rebond();
        }
    }
}
