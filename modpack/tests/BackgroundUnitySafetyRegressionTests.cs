using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using IFZ.ModPack;
using Newtonsoft.Json.Linq;

internal static class BackgroundUnitySafetyRegressionTests
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Static;

    private static MethodInfo LoggerMethod(string name)
    { return typeof(ModPackLog).GetMethod(name, BindingFlags.Public | BindingFlags.Static); }

    private static void Call(MethodInfo method)
    { if (method != null) method.Invoke(null, null); }

    public static void Run(Action<string, bool, string> check)
    {
        LoggerLifetime(check);
        DiscoveryLifetime(check);
        LobbyServerRefreshLifetime(check);
        TransportShutdownLifetime(check);
        ManagedClockAndTelemetryStorage(check);
        TelemetryBatchRecovery(check);
        TelemetryShutdownSealsQueue(check);
    }

    private static void LoggerLifetime(Action<string, bool, string> check)
    {
        string oldPath = UnityEngine.Application.persistentDataPath;
        string root = Path.Combine(Path.GetTempPath(), "ifz-worker-log-" + Guid.NewGuid().ToString("N"));
        string first = Path.Combine(root, "first"), later = Path.Combine(root, "later");
        Directory.CreateDirectory(first); Directory.CreateDirectory(later);
        MethodInfo initialize = LoggerMethod("InitializeOnMainThread");
        MethodInfo pump = LoggerMethod("Pump");
        MethodInfo shutdown = LoggerMethod("Shutdown");
        try
        {
            UnityEngine.Application.persistentDataPath = first;
            Call(shutdown);
            foreach (string field in new[] { "_logPath", "_directory" })
            {
                FieldInfo cached = typeof(ModPackLog).GetField(field, Private);
                if (cached != null) cached.SetValue(null, null);
            }
            FieldInfo owner = typeof(ModPackLog).GetField("_mainThread", Private);
            if (owner != null) owner.SetValue(null, 0);
            FieldInfo stoppedField = typeof(ModPackLog).GetField("_stopped", Private);
            if (stoppedField != null) stoppedField.SetValue(null, false);
            string early = "early-log-" + Guid.NewGuid().ToString("N");
            ModPackLog.Info(early);
            Call(initialize);
            for (int i = 0; i < 10; i++) Call(pump);
            string firstFile = Path.Combine(first, "IFZ.ModPack.log");
            bool earlyRetained = WaitUntil(() => ReadActiveLog(firstFile).Contains(early));
            UnityEngine.Application.persistentDataPath = later;
            int messagesBefore = UnityEngine.Debug.Messages.Count;
            int telemetryBefore = Telemetry.Queued;
            string warning = "worker-log-" + Guid.NewGuid().ToString("N");
            var worker = new Thread(() => ModPackLog.Warn(warning));
            worker.Start(); bool stopped = worker.Join(2000);
            bool noWorkerUnity = UnityEngine.Debug.Messages.Count == messagesBefore
                && Telemetry.Queued == telemetryBefore;
            bool stablePath = WaitUntil(() => ReadActiveLog(firstFile).Contains(warning))
                && !File.Exists(Path.Combine(later, "IFZ.ModPack.log"));
            Call(pump);
            bool delivered = UnityEngine.Debug.Messages.Count > messagesBefore
                && Telemetry.Queued > telemetryBefore;
            check("Background logging: workers keep the cached path and defer Unity sinks to the main thread",
                stopped && earlyRetained && noWorkerUnity && stablePath && delivered,
                "early=" + earlyRetained + " workerManaged=" + noWorkerUnity
                    + " cachedPath=" + stablePath + " pumped=" + delivered);

            Call(shutdown);
            messagesBefore = UnityEngine.Debug.Messages.Count;
            telemetryBefore = Telemetry.Queued;
            string late = "shutdown-log-" + Guid.NewGuid().ToString("N");
            worker = new Thread(() => ModPackLog.Warn(late));
            worker.Start(); stopped = worker.Join(2000);
            Call(pump);
            bool lateRetained = WaitUntil(() => ReadActiveLog(firstFile).Contains(late));
            check("Background logging: shutdown retains file diagnostics without reopening Unity sinks",
                shutdown != null && stopped && lateRetained
                    && UnityEngine.Debug.Messages.Count == messagesBefore
                    && Telemetry.Queued == telemetryBefore,
                "fileRetained=" + lateRetained
                    + " consoleDelta=" + (UnityEngine.Debug.Messages.Count - messagesBefore)
                    + " telemetryDelta=" + (Telemetry.Queued - telemetryBefore));
        }
        finally
        {
            UnityEngine.Application.persistentDataPath = oldPath;
            Call(initialize);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static void DiscoveryLifetime(Action<string, bool, string> check)
    {
        int mainThread = Thread.CurrentThread.ManagedThreadId;
        int callbackThread = 0;
        var called = new ManualResetEvent(false);
        Thread first = null, second = null;
        FieldInfo threadField = typeof(NetDiscovery).GetField("_beaconThread", Private);
        try
        {
            NetDiscovery.StartBeacon("regression", 7777,
                () => { callbackThread = Thread.CurrentThread.ManagedThreadId; called.Set(); return "city"; },
                () => 2);
            first = threadField == null ? null : threadField.GetValue(null) as Thread;
            bool callbackArrived = called.WaitOne(2000);
            NetDiscovery.StopBeacon();
            bool firstStopped = first != null && !first.IsAlive;
            called.Reset();
            NetDiscovery.StartBeacon("replacement", 7777,
                () => { callbackThread = Thread.CurrentThread.ManagedThreadId; called.Set(); return "city"; },
                () => 3);
            second = threadField == null ? null : threadField.GetValue(null) as Thread;
            callbackArrived = called.WaitOne(2000) && callbackArrived;
            NetDiscovery.StopBeacon();
            check("LAN discovery: callbacks stay on the main thread and stopped beacon workers cannot revive",
                callbackArrived && callbackThread == mainThread && firstStopped
                    && first != null && !first.IsAlive && second != null && !second.IsAlive,
                "callbackOnMain=" + (callbackThread == mainThread)
                    + " firstStopped=" + firstStopped + " replacementStopped="
                    + (second != null && !second.IsAlive));
        }
        finally
        {
            NetDiscovery.Reset();
            if (first != null) first.Join(1200);
            if (second != null) second.Join(1200);
            called.Dispose();
        }
    }

    private static void ManagedClockAndTelemetryStorage(Action<string, bool, string> check)
    {
        float oldTime = UnityEngine.Time.unscaledTime;
        string oldPath = UnityEngine.Application.persistentDataPath;
        string root = Path.Combine(Path.GetTempPath(), "ifz-worker-telemetry-" + Guid.NewGuid().ToString("N"));
        string first = Path.Combine(root, "first"), later = Path.Combine(root, "later");
        Directory.CreateDirectory(first); Directory.CreateDirectory(later);
        FieldInfo booted = typeof(Telemetry).GetField("_booted", Private);
        bool oldBooted = (bool)booted.GetValue(null);
        FieldInfo storage = typeof(Telemetry).GetField("_storageDirectory", Private);
        object oldStorage = storage == null ? null : storage.GetValue(null);
        try
        {
            UnityEngine.Application.persistentDataPath = first;
            booted.SetValue(null, false);
            Telemetry.Boot(new List<string>(), null, false);
            UnityEngine.Application.persistentDataPath = later;
            MethodInfo local = typeof(Telemetry).GetMethod("WriteLocal", Private);
            MethodInfo pending = typeof(Telemetry).GetMethod("SavePending", Private);
            var worker = new Thread(() =>
            {
                local.Invoke(null, new object[] { "{\"background\":true}" });
                pending.Invoke(null, new object[] { new JArray(new JObject { ["t"] = 1, ["ev"] = "background" }) });
            });
            worker.Start(); bool stopped = worker.Join(2000);
            check("Telemetry storage: background local and pending writes use the boot-cached directory",
                stopped && File.Exists(Path.Combine(first, "IFZ.Telemetry.jsonl"))
                    && File.Exists(Path.Combine(first, "IFZ.Telemetry.pending.jsonl"))
                    && !File.Exists(Path.Combine(later, "IFZ.Telemetry.jsonl"))
                    && !File.Exists(Path.Combine(later, "IFZ.Telemetry.pending.jsonl")),
                "local=" + File.Exists(Path.Combine(first, "IFZ.Telemetry.jsonl"))
                    + " pending=" + File.Exists(Path.Combine(first, "IFZ.Telemetry.pending.jsonl")));

            string localPath = Path.Combine(first, "IFZ.Telemetry.jsonl");
            File.WriteAllText(localPath, new string('x', 2 * 1024 * 1024 + 1));
            local.Invoke(null, new object[] { "first-rotation" });
            bool firstRotation = File.ReadAllText(localPath).Contains("first-rotation")
                && File.Exists(localPath + ".1");
            File.WriteAllText(localPath, new string('y', 2 * 1024 * 1024 + 1));
            local.Invoke(null, new object[] { "second-rotation" });
            check("Telemetry local log: repeated rotation replaces the single backup and continues recording",
                firstRotation && File.ReadAllText(localPath).Contains("second-rotation")
                    && File.Exists(localPath + ".1")
                    && File.ReadAllText(localPath + ".1").StartsWith("y", StringComparison.Ordinal),
                "first=" + firstRotation + " second=" + File.ReadAllText(localPath).Contains("second-rotation"));

            MethodInfo discoveryClock = typeof(NetDiscovery).GetMethod("UnityLikeTime", Private);
            MethodInfo telemetryClock = typeof(Telemetry).GetMethod("Now", Private);
            UnityEngine.Time.unscaledTime = 12345f;
            float discoveryBefore = (float)discoveryClock.Invoke(null, null);
            float telemetryBefore = (float)telemetryClock.Invoke(null, null);
            UnityEngine.Time.unscaledTime = 0f;
            float discoveryAfter = (float)discoveryClock.Invoke(null, null);
            float telemetryAfter = (float)telemetryClock.Invoke(null, null);
            check("Background clocks: scene clock rewinds cannot extend room TTLs or telemetry retry delays",
                discoveryAfter >= discoveryBefore && telemetryAfter >= telemetryBefore,
                "discoveryMonotonic=" + (discoveryAfter >= discoveryBefore)
                    + " telemetryMonotonic=" + (telemetryAfter >= telemetryBefore));
        }
        finally
        {
            booted.SetValue(null, oldBooted);
            if (storage != null) storage.SetValue(null, oldStorage);
            UnityEngine.Time.unscaledTime = oldTime;
            UnityEngine.Application.persistentDataPath = oldPath;
            Call(LoggerMethod("InitializeOnMainThread"));
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static void LobbyServerRefreshLifetime(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        foreach (FieldInfo field in typeof(NetServers).GetFields(Private))
            if (!field.IsLiteral && !field.IsInitOnly) saved[field] = field.GetValue(null);
        try
        {
            NetServers.Shutdown();
            FieldInfo closed = typeof(NetServers).GetField("_closed", Private);
            FieldInfo refreshing = typeof(NetServers).GetField("_refreshing", Private);
            FieldInfo lastTry = typeof(NetServers).GetField("_lastTry", Private);
            NetServers.Resolve(null);
            bool stopped = closed != null && (bool)closed.GetValue(null)
                && refreshing != null && !(bool)refreshing.GetValue(null)
                && lastTry != null && (long)lastTry.GetValue(null) == 0;

            NetServers.Reset();
            bool reopened = closed != null && !(bool)closed.GetValue(null);
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var known = new List<string> { "http://host.noblehost.cc:30811" };
            typeof(NetServers).GetField("_known", Private).SetValue(null, known);
            typeof(NetServers).GetField("_knownAt", Private).SetValue(null, now);
            typeof(NetServers).GetField("_lastTry", Private).SetValue(null, now);
            List<string> answer = NetServers.Resolve(null);
            check("Lobby server list: shutdown cancels refreshes and Reset reopens the cached resolver",
                stopped && reopened && answer.Count == 1 && answer[0] == known[0]
                    && refreshing != null && !(bool)refreshing.GetValue(null),
                "stopped=" + stopped + " reopened=" + reopened + " answer=" + answer.Count);
        }
        finally
        {
            foreach (KeyValuePair<FieldInfo, object> item in saved)
                item.Key.SetValue(null, item.Value);
        }
    }

    private static void TransportShutdownLifetime(Action<string, bool, string> check)
    {
        TcpListener probe = new TcpListener(IPAddress.Any, 0);
        int port;
        try
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        finally { probe.Stop(); }

        NetLink pending = NetLink.Listen(port);
        FieldInfo pendingListener = typeof(NetLink).GetField("_pendingListener",
            BindingFlags.NonPublic | BindingFlags.Instance);
        TcpListener listener = null;
        bool bound = WaitUntil(delegate
        {
            listener = pendingListener == null ? null : pendingListener.GetValue(pending) as TcpListener;
            return ListenerIsBound(listener);
        });
        var linkWait = System.Diagnostics.Stopwatch.StartNew();
        pending.DisposeImmediate();
        long linkElapsed = linkWait.ElapsedMilliseconds;
        bool listenerStopped = listener != null && !ListenerIsBound(listener);

        TcpClient accepted = null;
        NetServer.Stop(0);
        bool serverStarted = NetServer.Start(0);
        try
        {
            accepted = new TcpClient();
            accepted.Connect(IPAddress.Loopback, NetServer.Port);
            bool queued = WaitUntil(() => NetServer.PendingCount > 0);
            var serverWait = System.Diagnostics.Stopwatch.StartNew();
            NetServer.Stop(0);
            long serverElapsed = serverWait.ElapsedMilliseconds;
            bool loopRetired = WaitUntil(() => NetServer.AcceptLoopCount == 0);
            check("Shutdown transports: pending TCP listener and accept worker close without waiting",
                bound && listenerStopped && linkElapsed < 500
                    && serverStarted && queued && !NetServer.Running
                    && NetServer.PendingCount == 0 && loopRetired && serverElapsed < 500,
                "listener=" + bound + "/" + listenerStopped + " linkMs=" + linkElapsed
                    + " server=" + serverStarted + "/" + queued + "/" + loopRetired
                    + " serverMs=" + serverElapsed);
        }
        finally
        {
            NetServer.Stop(0);
            if (accepted != null) accepted.Close();
        }
    }

    private static bool ListenerIsBound(TcpListener listener)
    {
        if (listener == null) return false;
        try { return listener.Server.IsBound; }
        catch (ObjectDisposedException) { return false; }
    }

    private static object TelemetryField(string name)
    {
        FieldInfo field = typeof(Telemetry).GetField(name, Private);
        return field == null ? null : field.GetValue(null);
    }

    private static void SetTelemetryField(string name, object value)
    {
        FieldInfo field = typeof(Telemetry).GetField(name, Private);
        if (field != null) field.SetValue(null, value);
    }

    private static bool WaitUntil(Func<bool> ready)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!ready() && clock.ElapsedMilliseconds < 2500) Thread.Sleep(10);
        return ready();
    }

    private static string ReadActiveLog(string path)
    {
        try
        {
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(file, Encoding.UTF8))
                return reader.ReadToEnd();
        }
        catch (FileNotFoundException) { return ""; }
    }

    private static bool WaitForTelemetryPersistence()
    {
        FieldInfo disk = typeof(Telemetry).GetField("_diskBusy", Private);
        FieldInfo upload = typeof(Telemetry).GetField("_uploadThread", Private);
        FieldInfo shutdownSnapshot = typeof(Telemetry).GetField("_shutdownSnapshotBusy", Private);
        return disk == null && upload == null && shutdownSnapshot == null
            || WaitUntil(() => (disk == null || !(bool)disk.GetValue(null))
                && (upload == null || upload.GetValue(null) == null)
                && (shutdownSnapshot == null || !(bool)shutdownSnapshot.GetValue(null)));
    }

    private static bool WaitForTelemetryDiskPersistence()
    {
        FieldInfo disk = typeof(Telemetry).GetField("_diskBusy", Private);
        FieldInfo shutdownSnapshot = typeof(Telemetry).GetField("_shutdownSnapshotBusy", Private);
        return disk == null && shutdownSnapshot == null
            || WaitUntil(() => (disk == null || !(bool)disk.GetValue(null))
                && (shutdownSnapshot == null || !(bool)shutdownSnapshot.GetValue(null)));
    }

    private static void TelemetryBatchRecovery(Action<string, bool, string> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "ifz-telemetry-batches-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var saved = new Dictionary<string, object>();
        foreach (string name in new[] { "_enabled", "_booted", "_busy", "_storageDirectory",
            "_retryPending", "_retryStep", "_nextRetry", "_shuttingDown", "_inFlight" })
            if (typeof(Telemetry).GetField(name, Private) != null) saved[name] = TelemetryField(name);
        var queue = (List<JObject>)TelemetryField("Queue");
        var oldQueue = new List<JObject>(queue);
        var endpoints = (List<string>)TelemetryField("Endpoints");
        var oldEndpoints = new List<string>(endpoints);
        var written = TelemetryField("LocallyWritten") as HashSet<JObject>;
        var oldWritten = written == null ? null : new List<JObject>(written);
        var pendingLocal = TelemetryField("PendingLocal") as List<JObject>;
        var oldPendingLocal = pendingLocal == null ? null : new List<JObject>(pendingLocal);
        string pending = Path.Combine(root, "IFZ.Telemetry.pending.jsonl");
        try
        {
            queue.Clear(); endpoints.Clear();
            if (written != null) written.Clear();
            if (pendingLocal != null) pendingLocal.Clear();
            SetTelemetryField("_booted", true);
            SetTelemetryField("_enabled", true);
            SetTelemetryField("_storageDirectory", root);
            SetTelemetryField("_shuttingDown", false);
            SetTelemetryField("_inFlight", null);
            SetTelemetryField("_busy", true);
            string held = "held-" + Guid.NewGuid().ToString("N");
            Telemetry.Event("batch-regression", held);
            Telemetry.Flush(true);
            WaitForTelemetryPersistence();
            check("Telemetry batches: an occupied uploader cannot consume a later batch",
                queue.Count == 1 && (string)queue[0]["ev"] == held,
                "queued=" + queue.Count);

            queue.Clear();
            string retry = "retry-" + Guid.NewGuid().ToString("N");
            var failed = new JArray(new JObject { ["t"] = 1, ["cat"] = "batch-regression", ["ev"] = retry });
            SetTelemetryField("_inFlight", failed);
            typeof(Telemetry).GetMethod("Post", Private).Invoke(null, new object[] { "{}", failed });
            WaitForTelemetryPersistence();
            bool returned = queue.Exists(ev => (string)ev["ev"] == retry);
            using (var server = new TelemetryServer(false))
            {
                endpoints.Add(server.Endpoint);
                SetTelemetryField("_nextRetry", 0f);
                Telemetry.Tick();
                bool sent = WaitUntil(() => server.Requests == 1);
                bool idle = WaitUntil(() => !(bool)TelemetryField("_busy"));
                bool persistedAck = WaitForTelemetryPersistence();
                check("Telemetry batches: failed uploads return to the queue and retry without restarting the game",
                    returned && sent && idle && persistedAck && !queue.Exists(ev => (string)ev["ev"] == retry)
                        && server.Contains(retry)
                        && (!File.Exists(pending) || !File.ReadAllText(pending).Contains(retry)),
                    "returned=" + returned + " sent=" + sent + " idle=" + idle);
            }

            queue.Clear(); endpoints.Clear();
            SetTelemetryField("_retryPending", false);
            SetTelemetryField("_shuttingDown", false);
            string active = "active-" + Guid.NewGuid().ToString("N");
            string waiting = "waiting-" + Guid.NewGuid().ToString("N");
            using (var server = new TelemetryServer(true))
            {
                endpoints.Add(server.Endpoint);
                Telemetry.Event("batch-regression", active);
                Telemetry.Flush(true);
                bool received = WaitUntil(() => server.Requests == 1);
                Telemetry.Event("batch-regression", waiting);
                Telemetry.Flush(true);
                Telemetry.Shutdown();
                Telemetry.Shutdown();
                // The upload response is still deliberately held. Shutdown durability
                // must be observable without waiting for that request to finish.
                bool shutdownPersisted = WaitForTelemetryDiskPersistence();
                string before = File.Exists(pending) ? File.ReadAllText(pending) : "";
                bool persisted = before.Contains(active) && before.Contains(waiting);
                server.Release();
                bool idle = WaitUntil(() => !(bool)TelemetryField("_busy"));
                bool persistedAck = WaitForTelemetryPersistence();
                string after = File.Exists(pending) ? File.ReadAllText(pending) : "";
                Telemetry.Flush(true);
                WaitForTelemetryPersistence();
                check("Telemetry batches: shutdown persists both batches and an older acknowledgement cannot delete newer events",
                    received && persisted && idle && shutdownPersisted && persistedAck && server.Requests == 1
                        && after.Contains(waiting) && !after.Contains(active)
                        && queue.Exists(ev => (string)ev["ev"] == waiting),
                    "received=" + received + " durable=" + persisted + " requests=" + server.Requests
                        + " newPending=" + after.Contains(waiting) + " oldAcknowledged=" + !after.Contains(active));
            }

            endpoints.Clear(); queue.Clear();
            SetTelemetryField("_busy", true);
            var bounded = new JArray();
            for (int i = 0; i < 50; i++) bounded.Add(new JObject { ["t"] = 1, ["ev"] = "failed-" + i });
            SetTelemetryField("_inFlight", bounded);
            for (int i = 0; i < 390; i++) queue.Add(new JObject { ["t"] = 2, ["ev"] = "new-" + i });
            typeof(Telemetry).GetMethod("Post", Private).Invoke(null, new object[] { "{}", bounded });
            WaitForTelemetryPersistence();
            var unique = new HashSet<string>();
            foreach (JObject ev in queue) unique.Add((string)ev["ev"]);
            check("Telemetry batches: failure recovery remains bounded and does not duplicate events",
                queue.Count <= 400 && queue.Count == unique.Count
                    && unique.Contains("failed-49")
                    && (bool)TelemetryField("_retryPending"),
                "queued=" + queue.Count + " unique=" + unique.Count);
        }
        finally
        {
            WaitUntil(() => !(bool)TelemetryField("_busy"));
            WaitForTelemetryPersistence();
            queue.Clear(); queue.AddRange(oldQueue);
            if (written != null)
            {
                written.Clear();
                foreach (JObject ev in oldWritten) written.Add(ev);
            }
            if (pendingLocal != null)
            {
                pendingLocal.Clear(); pendingLocal.AddRange(oldPendingLocal);
            }
            endpoints.Clear(); endpoints.AddRange(oldEndpoints);
            foreach (KeyValuePair<string, object> item in saved) SetTelemetryField(item.Key, item.Value);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static void TelemetryShutdownSealsQueue(Action<string, bool, string> check)
    {
        string root = Path.Combine(Path.GetTempPath(),
            "ifz-telemetry-sealed-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var saved = new Dictionary<string, object>();
        foreach (string name in new[] { "_booted", "_enabled", "_busy", "_diskBusy",
            "_diskThread", "_persistRequested", "_flushRequested", "_forceRequested",
            "_shuttingDown", "_inFlight", "_storageDirectory", "_retryPending",
            "_retryStep", "_nextRetry" })
            if (typeof(Telemetry).GetField(name, Private) != null) saved[name] = TelemetryField(name);
        var queue = (List<JObject>)TelemetryField("Queue");
        var oldQueue = new List<JObject>(queue);
        var endpoints = (List<string>)TelemetryField("Endpoints");
        var oldEndpoints = new List<string>(endpoints);
        var written = TelemetryField("LocallyWritten") as HashSet<JObject>;
        var oldWritten = written == null ? null : new List<JObject>(written);
        var pendingLocal = TelemetryField("PendingLocal") as List<JObject>;
        var oldPendingLocal = pendingLocal == null ? null : new List<JObject>(pendingLocal);
        try
        {
            WaitForTelemetryPersistence();
            queue.Clear(); endpoints.Clear();
            if (written != null) written.Clear();
            if (pendingLocal != null) pendingLocal.Clear();
            SetTelemetryField("_booted", true);
            SetTelemetryField("_enabled", false);
            SetTelemetryField("_busy", false);
            SetTelemetryField("_diskBusy", false);
            SetTelemetryField("_diskThread", null);
            SetTelemetryField("_persistRequested", false);
            SetTelemetryField("_flushRequested", false);
            SetTelemetryField("_forceRequested", false);
            SetTelemetryField("_shuttingDown", false);
            SetTelemetryField("_inFlight", null);
            SetTelemetryField("_storageDirectory", root);
            SetTelemetryField("_retryPending", false);
            SetTelemetryField("_retryStep", 0);
            SetTelemetryField("_nextRetry", 0f);

            Telemetry.Shutdown();
            bool stopped = WaitForTelemetryPersistence();
            queue.Clear();
            if (pendingLocal != null) pendingLocal.Clear();
            string marker = "after-shutdown-" + Guid.NewGuid().ToString("N");
            Telemetry.Event("shutdown-regression", marker);
            Telemetry.Warn("shutdown-regression", marker);
            Telemetry.Error("shutdown-regression", marker,
                new InvalidOperationException(marker));
            Telemetry.Flush(true);
            bool stayedIdle = WaitUntil(() => !(bool)TelemetryField("_diskBusy"));
            check("Telemetry shutdown: late events, errors and flushes cannot reopen the queue or disk worker",
                stopped && stayedIdle && queue.Count == 0
                    && !(bool)TelemetryField("_persistRequested")
                    && !(bool)TelemetryField("_flushRequested"),
                "queued=" + queue.Count + " busy=" + TelemetryField("_diskBusy")
                    + " persist=" + TelemetryField("_persistRequested"));
        }
        finally
        {
            WaitForTelemetryPersistence();
            queue.Clear(); queue.AddRange(oldQueue);
            endpoints.Clear(); endpoints.AddRange(oldEndpoints);
            if (written != null)
            {
                written.Clear();
                if (oldWritten != null) foreach (JObject item in oldWritten) written.Add(item);
            }
            if (pendingLocal != null)
            {
                pendingLocal.Clear();
                if (oldPendingLocal != null) pendingLocal.AddRange(oldPendingLocal);
            }
            foreach (KeyValuePair<string, object> item in saved)
                SetTelemetryField(item.Key, item.Value);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private sealed class TelemetryServer : IDisposable
    {
        private readonly TcpListener Listener;
        private readonly Thread Worker;
        private readonly ManualResetEvent ResponseReady;
        private readonly List<string> Bodies = new List<string>();
        private volatile bool Stopping;
        public readonly string Endpoint;
        public int Requests { get { lock (Bodies) return Bodies.Count; } }

        public TelemetryServer(bool holdResponse)
        {
            ResponseReady = new ManualResetEvent(!holdResponse);
            Listener = new TcpListener(IPAddress.Loopback, 0);
            Listener.Start();
            Endpoint = "http://127.0.0.1:" + ((IPEndPoint)Listener.LocalEndpoint).Port;
            Worker = new Thread(Serve);
            Worker.IsBackground = true; Worker.Start();
        }

        public bool Contains(string marker)
        { lock (Bodies) return Bodies.Exists(body => body.Contains(marker)); }
        public void Release() { ResponseReady.Set(); }

        private void Serve()
        {
            try
            {
                while (!Stopping)
                {
                    using (TcpClient client = Listener.AcceptTcpClient())
                    using (NetworkStream stream = client.GetStream())
                    {
                        stream.ReadTimeout = 2500;
                        var header = new StringBuilder();
                        while (header.Length < 16384)
                        {
                            int next = stream.ReadByte();
                            if (next < 0) return;
                            header.Append((char)next);
                            if (header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal)) break;
                        }
                        int length = 0;
                        foreach (string line in header.ToString().Split(new[] { "\r\n" }, StringSplitOptions.None))
                            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                int.TryParse(line.Substring(15).Trim(), out length);
                        byte[] body = new byte[length];
                        int read = 0;
                        while (read < length)
                        {
                            int count = stream.Read(body, read, length - read);
                            if (count <= 0) break;
                            read += count;
                        }
                        lock (Bodies) Bodies.Add(Encoding.UTF8.GetString(body, 0, read));
                        ResponseReady.WaitOne(2500);
                        byte[] response = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK");
                        stream.Write(response, 0, response.Length);
                    }
                }
            }
            catch (Exception) { }
        }

        public void Dispose()
        {
            Stopping = true; ResponseReady.Set(); Listener.Stop();
            Worker.Join(3000); ResponseReady.Close();
        }
    }
}
