using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using IFZ.ModPack;

internal static class FullAuditLoggerPersistenceRegressionTests
{
    internal static void Run(Action<string, bool, string> check)
    {
        MainThreadWrite(check);
        SharedStateAndShutdown(check, false);
        SharedStateAndShutdown(check, true);
        ShutdownCannotRestartDiskWorker(check);
    }

    private static void ShutdownCannotRestartDiskWorker(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture())
        using (var stall = new FullAuditTelemetryPersistenceRegressionTests.StorageStall(fixture.Path))
        {
            ModPackLog.Shutdown();
            string marker = "late-after-shutdown-" + Guid.NewGuid().ToString("N");
            var clock = Stopwatch.StartNew();
            ModPackLog.Info(marker);
            long elapsed = clock.ElapsedMilliseconds;
            bool writerStarted = stall.WaitForBreak(300);
            System.Reflection.FieldInfo field = typeof(ModPackLog).GetField("_diskThread",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            bool noWriter = field == null || field.GetValue(null) == null;
            check("Logger lifecycle: a diagnostic after shutdown returns promptly without restarting disk work",
                elapsed < 300 && !writerStarted && noWriter,
                "elapsedMs=" + elapsed + " storageBreak=" + writerStarted + " writer=" + !noWriter);
        }
    }

    private static void MainThreadWrite(Action<string, bool, string> check)
    {
        using (var fixture = new Fixture())
        using (var returned = new ManualResetEvent(false))
        {
            var stall = new FullAuditTelemetryPersistenceRegressionTests.StorageStall(fixture.Path);
            bool blocked = false;
            var release = new Thread(() =>
            {
                blocked = stall.WaitForBreak();
                returned.WaitOne(650);
                stall.Dispose();
            });
            release.Start();
            string marker = "main-storage-audit-" + Guid.NewGuid().ToString("N");
            var clock = Stopwatch.StartNew();
            ModPackLog.Info(marker);
            long elapsed = clock.ElapsedMilliseconds; returned.Set();
            bool joined = release.Join(5000);
            bool durable = WaitForLine(fixture.Path, marker);
            check("Logger disk: a real stalled append cannot block a main-thread gameplay log",
                blocked && joined && elapsed < 300 && durable,
                "oplock=" + blocked + " elapsedMs=" + elapsed + " retained=" + durable);
        }
    }

    private static void SharedStateAndShutdown(Action<string, bool, string> check, bool shutdown)
    {
        using (var fixture = new Fixture())
        using (var returned = new ManualResetEvent(false))
        {
            var stall = new FullAuditTelemetryPersistenceRegressionTests.StorageStall(fixture.Path);
            string marker = "worker-storage-audit-" + Guid.NewGuid().ToString("N");
            var logger = new Thread(() => ModPackLog.Info(marker)); logger.Start();
            bool blocked = stall.WaitForBreak();
            var release = new Thread(() => { returned.WaitOne(650); stall.Dispose(); }); release.Start();
            var clock = Stopwatch.StartNew();
            string directory = null;
            if (shutdown) ModPackLog.Shutdown(); else directory = ModPackLog.PersistentDirectory;
            long elapsed = clock.ElapsedMilliseconds; returned.Set();
            bool joined = release.Join(5000) && logger.Join(5000);
            bool durable = WaitForLine(fixture.Path, marker);
            check("Logger disk: a stalled file cannot hold " + (shutdown ? "shutdown" : "the shared path lock"),
                blocked && joined && elapsed < (shutdown ? 400 : 300) && durable
                    && (shutdown || directory == fixture.Root),
                "oplock=" + blocked + " elapsedMs=" + elapsed + " retained=" + durable);
        }
    }

    private static bool WaitForLine(string path, string marker)
    {
        return SpinWait.SpinUntil(() =>
        {
            try { return File.Exists(path) && File.ReadAllText(path).Contains(marker); }
            catch (IOException) { return false; }
        }, 3000);
    }

    private sealed class Fixture : IDisposable
    {
        internal readonly string Root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ifz-logger-audit-" + Guid.NewGuid().ToString("N"));
        internal string Path { get { return System.IO.Path.Combine(Root, "IFZ.ModPack.log"); } }
        private readonly string OldPath = UnityEngine.Application.persistentDataPath;
        internal Fixture()
        {
            ModPackLog.Shutdown(); Directory.CreateDirectory(Root);
            UnityEngine.Application.persistentDataPath = Root;
            ModPackLog.InitializeOnMainThread();
        }
        public void Dispose()
        {
            ModPackLog.Shutdown();
            UnityEngine.Application.persistentDataPath = OldPath;
            ModPackLog.InitializeOnMainThread();
            Directory.Delete(Root, true);
        }
    }
}
