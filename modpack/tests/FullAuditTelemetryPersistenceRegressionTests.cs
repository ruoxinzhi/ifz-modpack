using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Text;
using Microsoft.Win32.SafeHandles;
using IFZ.ModPack;
using Newtonsoft.Json.Linq;

internal static class FullAuditTelemetryPersistenceRegressionTests
{
    private const BindingFlags Private = BindingFlags.Static | BindingFlags.NonPublic;

    internal static void Run(Action<string, bool, string> check)
    {
        PayloadUsesFreshCumulativeLinkStats(check);
        BlockedStorageDoesNotBlockGameplay(check);
        FailedStorageCanRecover(check);
        UploadAcknowledgementRetainsFailedLocalWrite(check);
        LocalOnlyPersistsPastTheUploadBatch(check);
        LocalRetryRemainsBounded(check);
        UploadCannotOutrunDurableSnapshot(check);
        IncompleteLocalLineCannotSwallowTheNextBatch(check);
        ReloadAppliesUploadConfiguration(check);
        AcknowledgedLocalBacklogSurvivesRestart(check);
        PendingFilesMatchIdenticalEventsOneToOne(check);
        AcknowledgedErrorsRemainRateLimited(check);
        DisabledUploadCannotStartAfterConfigurationReturns(check);
        ExpiredDiagnosticKeysAreReleased(check);
        SuppressedErrorsDoNotStartDiskWork(check);
        WarningHistoryCannotBeResetByOtherNames(check);
        DiagnosticNamesHaveIndependentAllowances(check);
        ActiveDiagnosticHistoryRemainsBounded(check);
        CompletedAppendSurvivesInterruptedBacklogCleanup(check);
        UploadBacklogDoesNotDuplicateLocalHistory(check, false);
        UploadBacklogDoesNotDuplicateLocalHistory(check, true);
    }

    private static void PayloadUsesFreshCumulativeLinkStats(Action<string, bool, string> check)
    {
        FieldInfo field = typeof(Telemetry).GetField("_env", Private);
        JObject old = field == null ? null : field.GetValue(null) as JObject;
        int epoch = NetLinkStat.Epoch, direct = NetLinkStat.Direct, relay = NetLinkStat.Relay, steam = NetLinkStat.Steam;
        int fail = NetLinkStat.Fail, drops = NetLinkStat.Drops;
        bool ok = false;
        try
        {
            JObject boot = new JObject
            {
                ["mod"] = "fixture",
                ["net"] = new JObject { ["direct"] = 1 }
            };
            field.SetValue(null, boot);
            NetLinkStat.Reset();
            NetLinkStat.Direct = 7;
            NetLinkStat.Relay = 3;
            MethodInfo build = typeof(Telemetry).GetMethod("BuildPayloadEnv", Private);
            JObject env = build == null ? null : build.Invoke(null, null) as JObject;
            ok = env != null && (int)env["net"]["epoch"] == epoch + 1
                && (int)env["net"]["direct"] == 7
                && (int)env["net"]["relay"] == 3
                && (int)boot["net"]["direct"] == 1;
        }
        finally
        {
            field.SetValue(null, old);
            NetLinkStat.Epoch = epoch;
            NetLinkStat.Direct = direct;
            NetLinkStat.Relay = relay;
            NetLinkStat.Steam = steam;
            NetLinkStat.Fail = fail;
            NetLinkStat.Drops = drops;
        }
        check("Telemetry payload: each batch carries the current cumulative link counters",
            ok, "fresh counters or boot snapshot was reused");
    }

    internal static int RunRestartChild(string[] args)
    {
        string root = args[1], phase = args[2];
        UnityEngine.Application.persistentDataPath = root;
        string endpoint = args.Length > 3 ? args[3] : null;
        Telemetry.Boot(new List<string>(), endpoint, !string.IsNullOrEmpty(endpoint));
        if (phase == "capture") Telemetry.Event("storage-audit", "acked-local-restart");
        if (phase == "offline-capture") Telemetry.Event("storage-audit", "offline-pending-restart");
        Telemetry.Flush(true);
        bool done = WaitForTelemetry();
        Telemetry.Shutdown();
        done &= WaitForTelemetry();
        return done ? 0 : 4;
    }

    private static void AcknowledgedLocalBacklogSurvivesRestart(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture())
        using (var server = new UploadRecorder())
        {
            string local = Path.Combine(fixture.Root, "IFZ.Telemetry.jsonl");
            File.WriteAllText(local, "");
            int first;
            using (var denied = new FileStream(local, FileMode.Open, FileAccess.Read, FileShare.Read))
                first = RunChild(fixture.Root, "capture", server.Endpoint);
            int second = RunChild(fixture.Root, "recover", server.Endpoint);
            int third = RunChild(fixture.Root, "recover", server.Endpoint);
            int copies = CountLocalEvent(local, "acked-local-restart");
            check("Telemetry restart: acknowledged events with a failed local write recover once after process restart",
                first == 0 && second == 0 && third == 0 && copies == 1,
                "exits=" + first + "," + second + "," + third + " localCopies=" + copies);
            check("Telemetry restart: recovering a local-only backlog never reuploads an acknowledged event",
                server.CountEvent("acked-local-restart") == 1, "uploadedCopies=" + server.CountEvent("acked-local-restart"));
        }
    }

    private static int CountLocalEvent(string path, string name)
    {
        if (!File.Exists(path)) return 0;
        int count = 0;
        foreach (string line in File.ReadAllLines(path))
            try
            {
                foreach (JObject ev in (JArray)JObject.Parse(line)["events"]) if ((string)ev["ev"] == name) count++;
            }
            catch (Exception) { }
        return count;
    }

    private static void UploadBacklogDoesNotDuplicateLocalHistory(Action<string, bool, string> check, bool rotated)
    {
        using (var fixture = new Fixture())
        using (var server = new UploadRecorder())
        {
            string local = Path.Combine(fixture.Root, "IFZ.Telemetry.jsonl");
            int capture = RunChild(fixture.Root, "offline-capture", "");
            bool localPendingCleared = !File.Exists(Path.Combine(fixture.Root, "IFZ.Telemetry.local.pending.jsonl"));
            bool uploadPendingRetained = File.Exists(Path.Combine(fixture.Root, "IFZ.Telemetry.pending.jsonl"));
            int before = CountLocalEvent(local, "offline-pending-restart");
            if (rotated)
            {
                File.Move(local, local + ".1");
                File.WriteAllText(local, "{\"events\":[{\"id\":\"interrupted");
            }
            int first = RunChild(fixture.Root, "recover", server.Endpoint);
            int second = RunChild(fixture.Root, "recover", server.Endpoint);
            int after = CountLocalEvent(local, "offline-pending-restart")
                + CountLocalEvent(local + ".1", "offline-pending-restart");
            check("Telemetry restart: upload-only backlog preserves one local copy" + (rotated ? " across rotation and a partial trailing line" : " in the current log"),
                capture == 0 && localPendingCleared && uploadPendingRetained && before == 1
                    && first == 0 && second == 0 && after == 1
                    && server.CountEvent("offline-pending-restart") == 1,
                "exits=" + capture + "," + first + "," + second + " localPendingCleared=" + localPendingCleared
                    + " uploadPendingRetained=" + uploadPendingRetained + " before=" + before + " after=" + after
                    + " remote=" + server.CountEvent("offline-pending-restart"));
        }
    }

    private static void PendingFilesMatchIdenticalEventsOneToOne(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture())
        using (var server = new UploadRecorder())
        {
            const string line = "{\"t\":1,\"lvl\":\"info\",\"cat\":\"storage-audit\",\"ev\":\"identical-restart-record\"}\n";
            File.WriteAllText(Path.Combine(fixture.Root, "IFZ.Telemetry.local.pending.jsonl"), line + line + line);
            File.WriteAllText(Path.Combine(fixture.Root, "IFZ.Telemetry.pending.jsonl"), line + line);
            int first = RunChild(fixture.Root, "recover", server.Endpoint);
            int second = RunChild(fixture.Root, "recover", server.Endpoint);
            int copies = CountLocalEvent(Path.Combine(fixture.Root, "IFZ.Telemetry.jsonl"), "identical-restart-record");
            check("Telemetry restart: matching upload and local backlogs preserves legitimate identical events exactly once",
                first == 0 && second == 0 && copies == 3,
                "exits=" + first + "," + second + " localCopies=" + copies);
            check("Telemetry restart: local-only copies cannot become an upload retry",
                server.CountEvent("identical-restart-record") == 2,
                "uploadedCopies=" + server.CountEvent("identical-restart-record"));
        }
    }

    private static int RunChild(string root, string phase, string endpoint)
    {
        using (Process child = Process.Start(ChildStart(root, phase, endpoint)))
        {
            Task<string> output = child.StandardOutput.ReadToEndAsync();
            Task<string> error = child.StandardError.ReadToEndAsync();
            if (!child.WaitForExit(15000)) { child.Kill(true); child.WaitForExit(); return -2; }
            Task.WaitAll(output, error);
            if (child.ExitCode != 0) Console.WriteLine("Telemetry restart child: " + output.Result + error.Result);
            return child.ExitCode;
        }
    }

    private static ProcessStartInfo ChildStart(string root, string phase, string endpoint)
    {
        string executable = Environment.ProcessPath;
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(FullAuditTelemetryPersistenceRegressionTests).Assembly.Location);
        start.ArgumentList.Add("--telemetry-restart-child"); start.ArgumentList.Add(root);
        start.ArgumentList.Add(phase); start.ArgumentList.Add(endpoint);
        return start;
    }

    private static void CompletedAppendSurvivesInterruptedBacklogCleanup(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture())
        using (var server = new UploadRecorder())
        {
            string local = Path.Combine(fixture.Root, "IFZ.Telemetry.jsonl");
            string pending = Path.Combine(fixture.Root, "IFZ.Telemetry.local.pending.jsonl");
            bool appendReached = false, cleanupReached = false, stopped = false;
            long appendMilliseconds = -1, cleanupMilliseconds = -1;
            int captureExit = -1;
            bool exitedBeforeStop = false;
            string captureOutput = "", captureError = "";
            using (var append = new StorageStall(local))
            // This positive boundary includes a fresh runtime and telemetry startup.
            // Absence probes retain the short default observation window.
            using (Process capture = Process.Start(ChildStart(fixture.Root, "capture", server.Endpoint)))
            {
                var watch = Stopwatch.StartNew();
                Task<string> output = capture.StandardOutput.ReadToEndAsync();
                Task<string> error = capture.StandardError.ReadToEndAsync();
                try
                {
                    appendReached = append.WaitForBreak(15000);
                    appendMilliseconds = watch.ElapsedMilliseconds;
                    if (appendReached && File.Exists(pending))
                        using (var cleanup = new StorageStall(pending, false))
                        {
                            append.Dispose();
                            watch.Restart();
                            cleanupReached = cleanup.WaitForBreak(15000);
                            cleanupMilliseconds = watch.ElapsedMilliseconds;
                            exitedBeforeStop = capture.HasExited;
                            if (!capture.HasExited) capture.Kill(true);
                            stopped = capture.WaitForExit(5000);
                        }
                }
                finally
                {
                    if (!stopped) exitedBeforeStop = capture.HasExited;
                    if (!capture.HasExited) capture.Kill(true);
                    capture.WaitForExit();
                    append.Dispose();
                    Task.WaitAll(output, error);
                    captureExit = capture.ExitCode;
                    captureOutput = output.Result; captureError = error.Result;
                }
            }
            int before = CountLocalEvent(local, "acked-local-restart");
            bool retained = File.Exists(pending);
            int first = RunChild(fixture.Root, "recover", server.Endpoint);
            int second = RunChild(fixture.Root, "recover", server.Endpoint);
            int after = CountLocalEvent(local, "acked-local-restart");
            bool boundary = appendReached && cleanupReached && stopped && retained && before == 1;
            if (!boundary || first != 0 || second != 0 || after != 1 || server.CountEvent("acked-local-restart") != 1)
                Console.WriteLine("Telemetry crash child: appendMs=" + appendMilliseconds + " cleanupMs=" + cleanupMilliseconds
                    + " exitedBeforeStop=" + exitedBeforeStop + " exit=" + captureExit
                    + " stdout=" + captureOutput + " stderr=" + captureError);
            check("Telemetry crash: an appended event is not duplicated when the process dies before backlog cleanup",
                boundary && first == 0 && second == 0 && after == 1,
                "append=" + appendReached + " cleanup=" + cleanupReached + " stopped=" + stopped
                    + " pending=" + retained + " before=" + before + " after=" + after
                    + " exits=" + first + "," + second + " appendMs=" + appendMilliseconds + " cleanupMs=" + cleanupMilliseconds);
            check("Telemetry crash: recovering the interrupted local cleanup uploads the event only once",
                boundary && server.CountEvent("acked-local-restart") == 1,
                "remote=" + server.CountEvent("acked-local-restart"));
        }
    }

    private static void AcknowledgedErrorsRemainRateLimited(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture())
        using (var server = new UploadRecorder())
        {
            ((List<string>)Get("Endpoints")).Add(server.Endpoint);
            Set("_enabled", true);
            bool drained = true;
            for (int i = 0; i < 6; i++)
            {
                Telemetry.Error("storage-audit", "same-acknowledged-error", new InvalidOperationException("rate-limit-fixture"));
                drained &= WaitForTelemetry();
            }
            int remote = server.CountEvent("same-acknowledged-error");
            int local = CountLocalEvent(Path.Combine(fixture.Root, "IFZ.Telemetry.jsonl"), "same-acknowledged-error");
            check("Telemetry rate: remote acknowledgement cannot reset the same error's 60-second allowance",
                drained && remote == 3 && local == 3,
                "drained=" + drained + " remote=" + remote + " local=" + local);

            ExpireRecentHistory();
            Telemetry.Error("storage-audit", "same-acknowledged-error", new InvalidOperationException("rate-limit-fixture"));
            drained &= WaitForTelemetry();
            check("Telemetry rate: the same error can be recorded again after its history expires",
                drained && server.CountEvent("same-acknowledged-error") == 4,
                "remote=" + server.CountEvent("same-acknowledged-error"));
        }
    }

    private static void ExpiredDiagnosticKeysAreReleased(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture())
        {
            for (int i = 0; i < 430; i++) Telemetry.Event("storage-audit", "dynamic-key-" + i);
            ExpireRecentHistory();
            Telemetry.Event("storage-audit", "after-expired-history");
            IDictionary history = (IDictionary)Get("Recent");
            bool captured = ((List<JObject>)Get("Queue")).Exists(ev => (string)ev["ev"] == "after-expired-history");
            check("Telemetry rate: expired dynamic diagnostic names are released while fresh events are retained",
                captured && history.Count == 1, "captured=" + captured + " retainedKeys=" + history.Count);
        }
    }

    private static void ExpireRecentHistory()
    {
        IDictionary history = (IDictionary)Get("Recent");
        var keys = new List<object>();
        foreach (object key in history.Keys) keys.Add(key);
        float expired = (float)typeof(Telemetry).GetMethod("Now", Private).Invoke(null, null) - 61f;
        foreach (object key in keys)
        {
            if (history[key] is Queue<float> times)
            {
                times.Clear(); times.Enqueue(expired);
            }
            else history[key] = expired;
        }
    }

    private static void SuppressedErrorsDoNotStartDiskWork(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture())
        using (var server = new UploadRecorder())
        {
            ((List<string>)Get("Endpoints")).Add(server.Endpoint); Set("_enabled", true);
            bool drained = true;
            for (int i = 0; i < 3; i++)
            {
                Telemetry.Error("storage-audit", "suppressed-error-disk", new InvalidOperationException("rate-limit-fixture"));
                drained &= WaitForTelemetry();
            }
            bool touched;
            using (var sink = new StorageStall(Path.Combine(fixture.Root, "IFZ.Telemetry.local.pending.jsonl")))
            {
                Telemetry.Error("storage-audit", "suppressed-error-disk", new InvalidOperationException("rate-limit-fixture"));
                touched = sink.WaitForBreak();
                sink.Dispose();
                drained &= WaitForTelemetry();
            }
            check("Telemetry rate: a suppressed error cannot start another disk persistence cycle",
                drained && !touched && server.CountEvent("suppressed-error-disk") == 3,
                "diskTouched=" + touched + " remote=" + server.CountEvent("suppressed-error-disk"));
        }
    }

    private static void WarningHistoryCannotBeResetByOtherNames(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture())
        using (var server = new UploadRecorder())
        {
            ((List<string>)Get("Endpoints")).Add(server.Endpoint); Set("_enabled", true);
            Telemetry.WarnOnce("first-warning-before-many-names", "warning-cache-fixture");
            for (int i = 0; i < 201; i++) Telemetry.WarnOnce("other-warning-name-" + i, "warning-cache-fixture");
            Telemetry.WarnOnce("first-warning-before-many-names", "warning-cache-fixture");
            Telemetry.Flush(true);
            bool drained = WaitForTelemetry();
            int remote = server.CountEvent("first-warning-before-many-names");
            int local = CountLocalEvent(Path.Combine(fixture.Root, "IFZ.Telemetry.jsonl"), "first-warning-before-many-names");
            check("Telemetry rate: many different warnings cannot clear another warning's 60-second suppression",
                drained && remote == 1 && local == 1, "remote=" + remote + " local=" + local);
        }
    }

    private static void DiagnosticNamesHaveIndependentAllowances(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture())
        {
            for (int i = 0; i < 3; i++) Telemetry.Event("colony.repairs", "failed");
            Telemetry.Event("colony", "repairs.failed");
            Telemetry.Flush(true); WaitForDisk();
            int copies = CountLocalEvent(Path.Combine(fixture.Root, "IFZ.Telemetry.jsonl"), "repairs.failed");
            check("Telemetry rate: category and event names cannot share another event's suppression allowance",
                copies == 1, "independentLocalCopies=" + copies);
        }
    }

    private static void ActiveDiagnosticHistoryRemainsBounded(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture())
        {
            for (int i = 0; i < 2100; i++) Telemetry.Event("storage-audit", "active-name-" + i);
            IDictionary recent = (IDictionary)Get("Recent");
            bool bounded = recent.Count <= 2048;
            ExpireRecentHistory();
            Telemetry.Event("storage-audit", "admitted-after-history-expiry");
            bool recovered = ((List<JObject>)Get("Queue")).Exists(ev => (string)ev["ev"] == "admitted-after-history-expiry");
            check("Telemetry rate: a storm of live event names stays bounded and admission recovers after expiry",
                bounded && recovered, "bounded=" + bounded + " recovered=" + recovered);

            for (int i = 0; i < 2100; i++) Telemetry.WarnOnce("active-warning-" + i, "history-cap-fixture");
            IDictionary warnings = (IDictionary)Get("WarnSeen");
            bool warningsBounded = warnings.Count <= 2048;
            var names = new List<object>();
            foreach (object key in warnings.Keys) names.Add(key);
            float expired = (float)typeof(Telemetry).GetMethod("Now", Private).Invoke(null, null) - 61f;
            foreach (object key in names) warnings[key] = expired;
            ExpireRecentHistory();
            Telemetry.WarnOnce("warning-after-history-expiry", "history-cap-fixture");
            bool warningRecovered = ((List<JObject>)Get("Queue")).Exists(ev => (string)ev["ev"] == "warning-after-history-expiry");
            check("Telemetry rate: a storm of warning names stays bounded and fresh warnings resume after expiry",
                warningsBounded && warningRecovered, "bounded=" + warningsBounded + " recovered=" + warningRecovered);
        }
    }

    private static bool WaitForTelemetry()
    {
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < 8000)
        {
            if (WaitForDisk() && !(bool)Get("_busy")) return true;
            Thread.Sleep(5);
        }
        return false;
    }

    private static void BlockedStorageDoesNotBlockGameplay(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture())
        {
            using (var sink = new StorageStall(Path.Combine(fixture.Root, "IFZ.Telemetry.jsonl")))
            {
                Telemetry.Event("storage-audit", "blocked-write", f => f["data"] = new string('x', 256 * 1024));
                Task flushing = Task.Run(() => Telemetry.Flush(true));
                bool reachedStorage = sink.WaitForBreak();
                bool flushResponsive = flushing.Wait(300);
                Task collecting = Task.Run(() => Telemetry.Event("storage-audit", "while-disk-blocked"));
                bool collectionResponsive = collecting.Wait(300);
                Task shutdown = Task.Run(() => Telemetry.Shutdown());
                bool shutdownResponsive = shutdown.Wait(750);
                check("Telemetry disk: flush returns while the real local sink is blocked",
                    reachedStorage && flushResponsive, "sink=" + reachedStorage + " flushReturned=" + flushResponsive);
                check("Telemetry disk: slow storage cannot hold the event collection lock",
                    reachedStorage && collectionResponsive, "eventReturned=" + collectionResponsive);
                check("Telemetry disk: shutdown has a bounded wait even when storage stalls",
                    reachedStorage && shutdownResponsive, "shutdownReturned=" + shutdownResponsive);
                sink.Dispose();
                Task.WaitAll(new[] { flushing, collecting, shutdown }, 5000);
                WaitForDisk();
                string pending = Path.Combine(fixture.Root, "IFZ.Telemetry.pending.jsonl");
                string saved = File.Exists(pending) ? File.ReadAllText(pending) : "";
                check("Telemetry disk: queued shutdown persistence retains events collected behind a stalled write",
                    saved.Contains("blocked-write") && saved.Contains("while-disk-blocked"),
                    "pendingBytes=" + saved.Length);
            }
        }
    }

    private static void FailedStorageCanRecover(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture())
        {
            string absent = Path.Combine(fixture.Root, "temporarily-unavailable");
            Set("_storageDirectory", absent);
            Telemetry.Event("storage-audit", "recover-after-write-failure");
            Telemetry.Flush(true);
            WaitForDisk();
            Directory.CreateDirectory(absent);
            Telemetry.Flush(true);
            WaitForDisk();
            string local = Path.Combine(absent, "IFZ.Telemetry.jsonl");
            string pending = Path.Combine(absent, "IFZ.Telemetry.pending.jsonl");
            string text = File.Exists(local) ? File.ReadAllText(local) : "";
            int occurrences = text.Split(new[] { "recover-after-write-failure" }, StringSplitOptions.None).Length - 1;
            check("Telemetry disk: failed local writes are retried after storage recovers",
                occurrences == 1 && File.Exists(pending) && File.ReadAllText(pending).Contains("recover-after-write-failure"),
                "localCopies=" + occurrences + " pending=" + File.Exists(pending));
            Telemetry.Flush(true);
            WaitForDisk();
            string repeated = File.Exists(local) ? File.ReadAllText(local) : "";
            check("Telemetry disk: a successful local write is not duplicated by later forced flushes",
                repeated == text && occurrences == 1, "bytes=" + repeated.Length);
        }
    }

    private static void LocalOnlyPersistsPastTheUploadBatch(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture())
        {
            for (int i = 0; i < 6; i++)
                Telemetry.Event("storage-audit", "local-batch-" + i, f => f["data"] = new string('x', 24 * 1024));
            Telemetry.Flush(true);
            WaitForDisk();
            Telemetry.Flush(true);
            WaitForDisk();
            string local = Path.Combine(fixture.Root, "IFZ.Telemetry.jsonl");
            string text = File.Exists(local) ? File.ReadAllText(local) : "";
            bool all = true;
            for (int i = 0; i < 6; i++) all &= text.Contains("local-batch-" + i);
            check("Telemetry disk: local-only mode records every queued event beyond one upload batch",
                all && Telemetry.Queued == 6, "bytes=" + text.Length + " queued=" + Telemetry.Queued);
        }
    }

    private static void UploadAcknowledgementRetainsFailedLocalWrite(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture())
        {
            string absent = Path.Combine(fixture.Root, "unavailable-until-after-ack");
            Set("_storageDirectory", absent);
            Telemetry.Event("storage-audit", "local-retry-after-upload-ack");
            Telemetry.Flush(true);
            WaitForDisk();
            var queue = (List<JObject>)Get("Queue");
            var batch = new JArray(queue[0]);
            queue.Clear(); Set("_inFlight", batch); Set("_busy", true);
            typeof(Telemetry).GetMethod("CompleteUpload", Private).Invoke(null, new object[] { batch, true });
            WaitForDisk();
            Directory.CreateDirectory(absent);
            Telemetry.Flush(true);
            WaitForDisk();
            string local = Path.Combine(absent, "IFZ.Telemetry.jsonl");
            check("Telemetry disk: an upload acknowledgement cannot erase an unrecorded local event",
                Telemetry.Queued == 0 && File.Exists(local) && File.ReadAllText(local).Contains("local-retry-after-upload-ack"),
                "queued=" + Telemetry.Queued + " local=" + File.Exists(local));
        }
    }

    private static void ReloadAppliesUploadConfiguration(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture())
        {
            Telemetry.Event("storage-audit", "keep-across-config-reload");
            string session = Telemetry.SessionId;
            Telemetry.Boot(new List<string> { "http://127.0.0.1:32101" }, null, true);
            var endpoints = (List<string>)Get("Endpoints");
            bool enabled = Telemetry.Enabled && endpoints.Count == 1 && endpoints[0] == "http://127.0.0.1:32101";
            Telemetry.Boot(new List<string> { "http://127.0.0.1:32102" }, null, false);
            check("Telemetry config: reapply updates upload enabled state and replaces endpoint targets",
                enabled && !Telemetry.Enabled && endpoints.Count == 1 && endpoints[0] == "http://127.0.0.1:32102",
                "firstEnabled=" + enabled + " enabledNow=" + Telemetry.Enabled + " targets=" + endpoints.Count);
            check("Telemetry config: reapply preserves session and captured diagnostic events",
                Telemetry.SessionId == session && Telemetry.Queued == 1, "queued=" + Telemetry.Queued);
        }
    }

    private static void DisabledUploadCannotStartAfterConfigurationReturns(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture())
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                string endpoint = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port;
                Telemetry.Boot(new List<string> { endpoint }, null, true);
                MethodInfo prepare = typeof(Telemetry).GetMethod("PrepareUploadRequest", Private);
                MethodInfo send = typeof(Telemetry).GetMethod("SendTo", Private);
                if (prepare == null || send == null)
                {
                    check("Telemetry config: a request prepared before disable cannot start afterward",
                        false, "upload request registration boundary is missing");
                    return;
                }

                var request = (HttpWebRequest)prepare.Invoke(null, new object[] { endpoint });
                Telemetry.Boot(new List<string>(), null, false);
                bool sent = (bool)send.Invoke(null, new object[] { request, "{}" });
                Task<TcpClient> accept = listener.AcceptTcpClientAsync();
                bool arrived = accept.Wait(400);
                check("Telemetry config: a request prepared before disable cannot start afterward",
                    request != null && !sent && !arrived && !Telemetry.Enabled,
                    "prepared=" + (request != null) + " sent=" + sent + " arrived=" + arrived
                        + " enabled=" + Telemetry.Enabled);
            }
            finally { listener.Stop(); }
        }
    }

    private static void IncompleteLocalLineCannotSwallowTheNextBatch(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture())
        {
            string local = Path.Combine(fixture.Root, "IFZ.Telemetry.jsonl");
            File.WriteAllText(local, "{\"events\":[{\"ev\":\"interrupted");
            Telemetry.Event("storage-audit", "recover-after-partial-line");
            Telemetry.Flush(true);
            WaitForDisk();
            bool recovered = false;
            foreach (string line in File.ReadAllLines(local))
                try
                {
                    JObject payload = JObject.Parse(line);
                    foreach (JObject ev in (JArray)payload["events"]) recovered |= (string)ev["ev"] == "recover-after-partial-line";
                }
                catch (Exception) { }
            check("Telemetry disk: an interrupted local JSON line cannot corrupt the next complete batch",
                recovered, "recoverableBatch=" + recovered);
        }
    }

    private static void UploadCannotOutrunDurableSnapshot(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture())
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            TcpClient accepted = null;
            try
            {
                Set("_enabled", true);
                ((List<string>)Get("Endpoints")).Add("http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port);
                using (var stall = new StorageStall(Path.Combine(fixture.Root, "IFZ.Telemetry.jsonl")))
                {
                    Telemetry.Event("storage-audit", "durable-before-upload");
                    Telemetry.Flush(true);
                    bool stalled = stall.WaitForBreak();
                    Telemetry.Event("storage-audit", "arrived-during-persistence");
                    stall.Dispose();
                    var accept = listener.AcceptTcpClientAsync();
                    bool request = accept.Wait(3000);
                    string body = "";
                    if (request)
                    {
                        accepted = accept.Result;
                        NetworkStream stream = accepted.GetStream(); stream.ReadTimeout = 3000;
                        var header = new StringBuilder();
                        while (header.Length < 16384)
                        {
                            int next = stream.ReadByte(); if (next < 0) break;
                            header.Append((char)next);
                            if (header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal)) break;
                        }
                        int length = 0;
                        foreach (string line in header.ToString().Split(new[] { "\r\n" }, StringSplitOptions.None))
                            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) int.TryParse(line.Substring(15).Trim(), out length);
                        byte[] bytes = new byte[length];
                        int read = 0;
                        while (read < bytes.Length)
                        {
                            int count = stream.Read(bytes, read, bytes.Length - read); if (count <= 0) break; read += count;
                        }
                        body = Encoding.UTF8.GetString(bytes, 0, read);
                    }
                    string pending = Path.Combine(fixture.Root, "IFZ.Telemetry.pending.jsonl");
                    string text = File.Exists(pending) ? File.ReadAllText(pending) : "";
                    check("Telemetry disk: events arriving during persistence cannot upload ahead of their durable snapshot",
                        stalled && request && body.Contains("durable-before-upload")
                            && (!body.Contains("arrived-during-persistence") || text.Contains("arrived-during-persistence")),
                        "stalled=" + stalled + " request=" + request + " uploadedLater=" + body.Contains("arrived-during-persistence")
                            + " persistedLater=" + text.Contains("arrived-during-persistence"));
                    if (accepted != null)
                    {
                        byte[] response = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK");
                        accepted.GetStream().Write(response, 0, response.Length);
                    }
                }
            }
            finally
            {
                if (accepted != null) accepted.Dispose();
                listener.Stop();
                var watch = Stopwatch.StartNew();
                while ((bool)Get("_busy") && watch.ElapsedMilliseconds < 5000) Thread.Sleep(5);
                WaitForDisk();
            }
        }
    }

    private static void LocalRetryRemainsBounded(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture())
        {
            for (int i = 0; i < 430; i++) Telemetry.Event("storage-audit", "bounded-local-" + i);
            Telemetry.Flush(true);
            WaitForDisk();
            string local = Path.Combine(fixture.Root, "IFZ.Telemetry.jsonl");
            string text = File.Exists(local) ? File.ReadAllText(local) : "";
            var names = new HashSet<string>();
            foreach (string line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                foreach (JObject ev in (JArray)JObject.Parse(line)["events"]) names.Add((string)ev["ev"]);
            check("Telemetry disk: local retry backlog keeps the newest 400 events once each",
                names.Count == 400 && !names.Contains("bounded-local-29") && names.Contains("bounded-local-30")
                    && names.Contains("bounded-local-429") && Telemetry.Queued == 400,
                "uniqueLocal=" + names.Count + " queued=" + Telemetry.Queued);
        }
    }

    private static object Get(string name) { return typeof(Telemetry).GetField(name, Private).GetValue(null); }
    private static void Set(string name, object value) { typeof(Telemetry).GetField(name, Private).SetValue(null, value); }

    private static bool WaitForDisk()
    {
        FieldInfo busy = typeof(Telemetry).GetField("_diskBusy", Private);
        if (busy == null) return true;
        var watch = Stopwatch.StartNew();
        while ((bool)busy.GetValue(null) && watch.ElapsedMilliseconds < 5000) Thread.Sleep(5);
        return !(bool)busy.GetValue(null);
    }

    internal sealed class StorageStall : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Overlapped
        {
            internal IntPtr Internal, InternalHigh;
            internal uint Offset, OffsetHigh;
            internal IntPtr Event;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(SafeFileHandle file, uint code, IntPtr input, uint inputBytes,
            IntPtr output, uint outputBytes, out uint returned, IntPtr overlapped);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string name, uint access, uint sharing, IntPtr security,
            uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CancelIoEx(SafeFileHandle file, IntPtr overlapped);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetOverlappedResult(SafeFileHandle file, IntPtr overlapped, out uint transferred, bool wait);

        private readonly ManualResetEvent Broken = new ManualResetEvent(false);
        private readonly SafeFileHandle Guard;
        private IntPtr Address;

        internal StorageStall(string path, bool initialize = true)
        {
            if (initialize) File.WriteAllText(path, "");
            Guard = CreateFile(path, 0xC0000000, 7, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero);
            if (Guard.IsInvalid) throw new IOException("Cannot open storage oplock handle: " + Marshal.GetLastWin32Error());
            Address = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(Overlapped)));
            Marshal.StructureToPtr(new Overlapped { Event = Broken.SafeWaitHandle.DangerousGetHandle() }, Address, false);
            uint returned;
            bool complete = DeviceIoControl(Guard, 0x90008, IntPtr.Zero, 0, IntPtr.Zero, 0, out returned, Address);
            int error = Marshal.GetLastWin32Error();
            if (complete || error != 997)
            {
                Dispose();
                throw new IOException("Cannot request storage oplock: " + error);
            }
        }

        internal bool WaitForBreak(int timeout = 2500) { return Broken.WaitOne(timeout); }

        public void Dispose()
        {
            if (Address == IntPtr.Zero) return;
            uint transferred;
            CancelIoEx(Guard, Address);
            GetOverlappedResult(Guard, Address, out transferred, true);
            Guard.Dispose();
            Marshal.FreeHGlobal(Address); Address = IntPtr.Zero;
            Broken.Dispose();
        }
    }

    private sealed class UploadRecorder : IDisposable
    {
        private readonly TcpListener Listener = new TcpListener(IPAddress.Loopback, 0);
        private readonly List<JObject> Events = new List<JObject>();
        private readonly Thread Worker;
        private volatile bool Stopping;
        internal readonly string Endpoint;

        internal UploadRecorder()
        {
            Listener.Start();
            Endpoint = "http://127.0.0.1:" + ((IPEndPoint)Listener.LocalEndpoint).Port;
            Worker = new Thread(Serve) { IsBackground = true }; Worker.Start();
        }

        internal int CountEvent(string name)
        {
            lock (Events) return Events.FindAll(ev => (string)ev["ev"] == name).Count;
        }

        private void Serve()
        {
            try
            {
                while (!Stopping)
                    using (TcpClient client = Listener.AcceptTcpClient())
                    using (NetworkStream stream = client.GetStream())
                    {
                        stream.ReadTimeout = 3000;
                        var header = new StringBuilder();
                        while (header.Length < 16384)
                        {
                            int next = stream.ReadByte(); if (next < 0) break;
                            header.Append((char)next);
                            if (header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal)) break;
                        }
                        int length = 0;
                        foreach (string line in header.ToString().Split(new[] { "\r\n" }, StringSplitOptions.None))
                            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) int.TryParse(line.Substring(15).Trim(), out length);
                        byte[] data = new byte[length]; int read = 0;
                        while (read < length)
                        {
                            int count = stream.Read(data, read, length - read); if (count <= 0) break; read += count;
                        }
                        JObject body = JObject.Parse(Encoding.UTF8.GetString(data, 0, read));
                        lock (Events) foreach (JObject ev in (JArray)body["events"]) Events.Add(ev);
                        byte[] response = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK");
                        stream.Write(response, 0, response.Length);
                    }
            }
            catch (Exception) { }
        }

        public void Dispose()
        {
            Stopping = true; Listener.Stop(); Worker.Join(4000);
        }
    }

    private sealed class Fixture : IDisposable
    {
        internal readonly string Root = Path.Combine(Path.GetTempPath(), "ifz-telemetry-persistence-" + Guid.NewGuid().ToString("N"));
        private readonly Dictionary<string, object> Saved = new Dictionary<string, object>();
        private readonly List<JObject> Queue = (List<JObject>)Get("Queue");
        private readonly List<JObject> OldQueue;
        private readonly List<string> Endpoints = (List<string>)Get("Endpoints");
        private readonly List<string> OldEndpoints;
        private readonly HashSet<JObject> Written = (HashSet<JObject>)Get("LocallyWritten");
        private readonly List<JObject> OldWritten;
        private readonly List<JObject> PendingLocal;
        private readonly List<JObject> OldPendingLocal;
        private readonly IDictionary Recent = (IDictionary)Get("Recent");
        private readonly List<DictionaryEntry> OldRecent = new List<DictionaryEntry>();
        private readonly IDictionary WarnSeen = (IDictionary)Get("WarnSeen");
        private readonly List<DictionaryEntry> OldWarnSeen = new List<DictionaryEntry>();

        internal Fixture()
        {
            WaitForDisk();
            foreach (string name in new[] { "_booted", "_enabled", "_storageDirectory", "_busy", "_shuttingDown",
                "_inFlight", "_retryPending", "_retryStep", "_nextRetry", "_nextFlush", "_endpoint", "_recoverLocalPending" })
                Saved[name] = Get(name);
            OldQueue = new List<JObject>(Queue); OldEndpoints = new List<string>(Endpoints); OldWritten = new List<JObject>(Written);
            foreach (DictionaryEntry entry in Recent) OldRecent.Add(entry);
            Recent.Clear();
            foreach (DictionaryEntry entry in WarnSeen) OldWarnSeen.Add(entry);
            WarnSeen.Clear();
            FieldInfo pendingLocal = typeof(Telemetry).GetField("PendingLocal", Private);
            if (pendingLocal != null)
            {
                PendingLocal = (List<JObject>)pendingLocal.GetValue(null);
                OldPendingLocal = new List<JObject>(PendingLocal); PendingLocal.Clear();
            }
            Queue.Clear(); Endpoints.Clear(); Written.Clear();
            Directory.CreateDirectory(Root);
            Set("_booted", true); Set("_enabled", false); Set("_storageDirectory", Root);
            Set("_busy", false); Set("_shuttingDown", false); Set("_inFlight", null);
            Set("_recoverLocalPending", false);
            Set("_retryPending", false); Set("_retryStep", 0); Set("_nextRetry", 0f);
        }

        public void Dispose()
        {
            WaitForDisk();
            Queue.Clear(); Queue.AddRange(OldQueue); Endpoints.Clear(); Endpoints.AddRange(OldEndpoints);
            Written.Clear(); foreach (JObject ev in OldWritten) Written.Add(ev);
            if (PendingLocal != null) { PendingLocal.Clear(); PendingLocal.AddRange(OldPendingLocal); }
            Recent.Clear(); foreach (DictionaryEntry entry in OldRecent) Recent.Add(entry.Key, entry.Value);
            WarnSeen.Clear(); foreach (DictionaryEntry entry in OldWarnSeen) WarnSeen.Add(entry.Key, entry.Value);
            foreach (var pair in Saved) Set(pair.Key, pair.Value);
            if (Directory.Exists(Root)) Directory.Delete(Root, true);
        }
    }
}
