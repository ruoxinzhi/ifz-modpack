using System;
using System.Reflection;
using System.IO;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Runtime.InteropServices;
using IFZ.ModPack;
using MapOperator.Runtime.Providers.Downloaders;

internal static class FullAuditAsyncLifecycleRegressionTests
{
    public static void Run(Action<string, bool, string> check)
    {
        RetryDoesNotCrossReload(check, false);
        RetryDoesNotCrossReload(check, true);
        RetryCancellationStopsWait(check);
        UpdaterLoaderTarget(check);
        UpdaterLiteralPath(check);
        UpdaterLiteralPath(check, "-bepinex", "Updater lifecycle: BepInEx updates the assembly currently loaded by the adapter", true);
        UpdaterRollbackOnNativeFailure(check);
        UpdaterLiteralPath(check, "-\u6d4b\u8bd5\u5b89\u88c5",
            "Updater lifecycle: Unicode install directory names survive the real installer launcher");
        UpdaterLiteralPath(check, "-\u6d4b\u8bd5\u5b89\u88c5 (renamed)&^!",
            "Updater lifecycle: Unicode and shell metacharacters in a renamed install path remain literal");
        UpdaterLiteralEnvironmentPath(check);
        UpdaterStaleWorker(check, false, false);
        UpdaterStaleWorker(check, true, false);
        UpdaterStaleWorker(check, false, true);
        UpdaterStaleWorker(check, true, true);
        MissingInstallerFails(check);
    }

    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Static;

    private static void UpdaterLoaderTarget(Action<string, bool, string> check)
    {
        MethodInfo target = typeof(AutoUpdate).GetMethod("InstallTargetRelativePath", Hidden);
        MethodInfo scriptBuilder = typeof(AutoUpdate).GetMethod("ApplyScript", Hidden, null,
            new[] { typeof(string) }, null);
        if (target == null || scriptBuilder == null)
        {
            check("Updater loader target: the active assembly install directory drives the swap script",
                false, "loader-aware target resolver is missing");
            return;
        }
        string root = Path.Combine(Path.GetTempPath(), "ifz-updater-target-" + Guid.NewGuid().ToString("N"));
        string managedAssembly = Path.Combine(root, "Infection Free Zone_Data", "Managed", "IFZ.ModPack.dll");
        string pluginAssembly = Path.Combine(root, "BepInEx", "plugins", "IFZ.ModPack", "IFZ.ModPack.dll");
        string managed = (string)target.Invoke(null, new object[] { root, managedAssembly });
        string bepinex = (string)target.Invoke(null, new object[] { root, pluginAssembly });
        bool escaped = false;
        try { target.Invoke(null, new object[] { root, Path.Combine(root, "..", "outside", "IFZ.ModPack.dll") }); }
        catch (TargetInvocationException) { escaped = true; }
        string script = (string)scriptBuilder.Invoke(null, new object[] { bepinex });
        bool ascii = true;
        foreach (char ch in script) if (ch > 127) { ascii = false; break; }
        check("Updater loader target: Managed and BepInEx assemblies resolve to their own installed path",
            managed == Path.Combine("Infection Free Zone_Data", "Managed", "IFZ.ModPack.dll")
                && bepinex == Path.Combine("BepInEx", "plugins", "IFZ.ModPack", "IFZ.ModPack.dll")
                && escaped && ascii && script.Contains("target.txt"),
            "managed=" + managed + " bepinex=" + bepinex + " escaped=" + escaped);
    }

    private static void UpdaterStaleWorker(Action<string, bool, string> check, bool reapply, bool download)
    {
        var saved = new Dictionary<FieldInfo, object>();
        foreach (FieldInfo field in typeof(AutoUpdate).GetFields(Hidden))
            if (!field.IsInitOnly && !field.IsLiteral) saved[field] = field.GetValue(null);
        string oldData = UnityEngine.Application.dataPath;
        FieldInfo assemblyLocation = typeof(AutoUpdate).GetField("ActiveAssemblyLocation", Hidden);
        object oldAssemblyLocation = assemblyLocation.GetValue(null);
        IWebProxy oldProxy = WebRequest.DefaultWebProxy;
        RemoteCertificateValidationCallback oldValidation = ServicePointManager.ServerCertificateValidationCallback;
        string root = Path.Combine(Path.GetTempPath(), "ifz-update-worker-" + Guid.NewGuid().ToString("N"));
        using (var server = new UpdateEndpoint(download))
        {
            try
            {
                UnityEngine.Application.dataPath = Path.Combine(root, "Infection Free Zone_Data");
                Directory.CreateDirectory(UnityEngine.Application.dataPath);
                Directory.CreateDirectory(Path.Combine(UnityEngine.Application.dataPath, "Managed"));
                File.WriteAllBytes(Path.Combine(UnityEngine.Application.dataPath, "Managed", "IFZ.ModPack.dll"), new byte[] { 1 });
                assemblyLocation.SetValue(null, (Func<string>)delegate
                { return Path.Combine(UnityEngine.Application.dataPath, "Managed", "IFZ.ModPack.dll"); });
                WebRequest.DefaultWebProxy = new WebProxy(server.Address);
                ServicePointManager.ServerCertificateValidationCallback = delegate(object sender,
                    X509Certificate cert, X509Chain chain, SslPolicyErrors errors)
                { return cert != null && cert.GetCertHashString() == server.Certificate.GetCertHashString(); };
                SetUpdate("_cleaned", true); SetUpdate("_busy", 0); SetUpdate("_state", 0);
                AutoUpdate.Boot(new UpdateSection { Enabled = true, Repo = "audit/old" });
                if (download)
                {
                    SetUpdate("_remote", "99.0.0"); SetUpdate("_assetName", "IFZ.ModPack.dll");
                    SetUpdate("_assetUrl", "https://github.com/audit/update-worker.dll");
                }
                typeof(AutoUpdate).GetMethod(download ? "StartDownload" : "StartCheck", Hidden).Invoke(null, null);
                bool started = server.Arrived.WaitOne(5000);
                AutoUpdate.Disable();
                if (reapply) AutoUpdate.Boot(new UpdateSection { Enabled = true, Repo = "audit/new" });
                string statusAfterChange = AutoUpdate.Status;
                server.Release.Set();
                bool finished = SpinWait.SpinUntil(() => (int)GetUpdate("_busy") == 0, 5000);
                string staged = Path.Combine(AutoUpdate.UpdateDir(), "staged", "IFZ.ModPack.dll");
                check("Updater worker: " + (download ? "download" : "check")
                    + " from an old configuration cannot publish or stage after " + (reapply ? "reapply" : "disable"),
                    started && finished && server.Error == null && AutoUpdate.Status == statusAfterChange
                        && (int)GetUpdate("_state") == 0 && !File.Exists(staged),
                    "started=" + started + " finished=" + finished + " state=" + GetUpdate("_state")
                        + " staged=" + File.Exists(staged) + " endpoint=" + (server.Error == null ? "ok" : server.Error.Message));
            }
            finally
            {
                server.Release.Set();
                SpinWait.SpinUntil(() => (int)GetUpdate("_busy") == 0, 5000);
                WebRequest.DefaultWebProxy = oldProxy;
                ServicePointManager.ServerCertificateValidationCallback = oldValidation;
                UnityEngine.Application.dataPath = oldData;
                assemblyLocation.SetValue(null, oldAssemblyLocation);
                foreach (var entry in saved) entry.Key.SetValue(null, entry.Value);
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }
    }

    private static object GetUpdate(string name) { return typeof(AutoUpdate).GetField(name, Hidden).GetValue(null); }
    private static void SetUpdate(string name, object value) { typeof(AutoUpdate).GetField(name, Hidden).SetValue(null, value); }

    private static void MissingInstallerFails(Action<string, bool, string> check)
    {
        string missing = Path.Combine(Path.GetTempPath(), "ifz-no-installer-" + Guid.NewGuid().ToString("N"));
        Exception failure = null;
        try { typeof(AutoUpdate).GetMethod("LaunchInstaller", Hidden).Invoke(null, new object[] { missing }); }
        catch (TargetInvocationException error) { failure = error.InnerException; }
        check("Updater installer: a missing apply script reports failure instead of promising installation",
            failure is IOException, "failure=" + (failure == null ? "none" : failure.GetType().Name));
    }

    private sealed class UpdateEndpoint : IDisposable
    {
        internal readonly ManualResetEvent Arrived = new ManualResetEvent(false), Release = new ManualResetEvent(false);
        internal readonly X509Certificate2 Certificate;
        internal readonly string Address;
        internal Exception Error;
        private readonly TcpListener Listener = new TcpListener(IPAddress.Loopback, 0);
        private readonly Thread Worker;
        private readonly bool Download;

        internal UpdateEndpoint(bool download)
        {
            Download = download;
            using (RSA key = RSA.Create(2048))
            {
                var request = new CertificateRequest("CN=ifz-update-audit", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                using (var temporary = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1)))
                    Certificate = new X509Certificate2(temporary.Export(X509ContentType.Pfx));
            }
            Listener.Start(); Address = "http://127.0.0.1:" + ((IPEndPoint)Listener.LocalEndpoint).Port;
            Worker = new Thread(Serve) { IsBackground = true }; Worker.Start();
        }

        private static void ReadHeaders(Stream stream)
        {
            int seen = 0;
            while (seen < 4)
            {
                int value = stream.ReadByte();
                if (value < 0) throw new EndOfStreamException();
                int expected = seen == 0 || seen == 2 ? 13 : 10;
                seen = value == expected ? seen + 1 : value == 13 ? 1 : 0;
            }
        }

        private void Serve()
        {
            try
            {
                using (TcpClient client = Listener.AcceptTcpClient())
                using (NetworkStream connection = client.GetStream())
                {
                    connection.ReadTimeout = 8000; connection.WriteTimeout = 8000;
                    ReadHeaders(connection);
                    byte[] connected = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n");
                    connection.Write(connected, 0, connected.Length);
                    using (var tls = new SslStream(connection, false))
                    {
                        tls.AuthenticateAsServer(Certificate, false, SslProtocols.Tls12, false);
                        ReadHeaders(tls); Arrived.Set();
                        if (!Release.WaitOne(8000)) throw new TimeoutException("worker did not release response");
                        byte[] payload = Download ? new byte[] { 1, 2, 3 } : Encoding.UTF8.GetBytes(
                            "{\"tag_name\":\"v99.0.0\",\"prerelease\":false,\"assets\":[{\"name\":\"IFZ.ModPack.dll\",\"browser_download_url\":\"https://github.com/audit/worker.dll\"}]}");
                        byte[] headers = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: " + payload.Length + "\r\nConnection: close\r\n\r\n");
                        tls.Write(headers, 0, headers.Length); tls.Write(payload, 0, payload.Length); tls.Flush();
                    }
                }
            }
            catch (Exception error) { Error = error; Arrived.Set(); }
        }

        public void Dispose()
        {
            Release.Set(); Listener.Stop();
            if (!Worker.Join(5000)) throw new TimeoutException("loopback update endpoint did not stop");
            Arrived.Dispose(); Release.Dispose(); Certificate.Dispose();
        }
    }

    private static void UpdaterLiteralPath(Action<string, bool, string> check)
    {
        UpdaterLiteralPath(check, "!path",
            "Updater lifecycle: an exclamation mark in the install path remains literal during replacement");
    }

    private static void UpdaterLiteralEnvironmentPath(Action<string, bool, string> check)
    {
        const string variable = "IFZ_UPDATER_LITERAL_PATH";
        string previous = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, "expanded-path-is-wrong");
            UpdaterLiteralPath(check, "-percent%" + variable + "%directory",
                "Updater lifecycle: percent-delimited install directory names are not environment expansion");
        }
        finally { Environment.SetEnvironmentVariable(variable, previous); }
    }

    private static void UpdaterLiteralPath(Action<string, bool, string> check, string suffix, string name)
    { UpdaterLiteralPath(check, suffix, name, false); }

    private static void UpdaterRollbackOnNativeFailure(Action<string, bool, string> check)
    {
        const string name = "Updater lifecycle: a native copy failure rolls back managed and native files";
        string root = Path.Combine(Path.GetTempPath(), "ifz-update-rollback-" + Guid.NewGuid().ToString("N"));
        string update = Path.Combine(root, "IFZ.ModPack", "update");
        string managed = Path.Combine(root, "Infection Free Zone_Data", "Managed");
        string staged = Path.Combine(update, "staged", "IFZ.ModPack.dll");
        string nativeStage = Path.Combine(update, "staged", "native", "win-x64");
        string destination = Path.Combine(managed, "IFZ.ModPack.dll");
        string nativeDestination = Path.Combine(root, "IFZ.ModPack", "native", "win-x64");
        Process process = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(staged));
            Directory.CreateDirectory(managed);
            Directory.CreateDirectory(nativeStage);
            byte[] oldManaged = { 9, 9, 9, 9 };
            byte[] newManaged = { 1, 1, 1, 1 };
            File.WriteAllBytes(destination, oldManaged);
            File.WriteAllBytes(staged, newManaged);
            File.WriteAllBytes(Path.Combine(nativeStage, "msvcp140.dll"), new byte[] { 2 });
            File.WriteAllBytes(Path.Combine(nativeStage, "vcruntime140.dll"), new byte[] { 3 });
            File.WriteAllBytes(Path.Combine(nativeStage, "vcruntime140_1.dll"), new byte[] { 4 });
            // A directory at the final staged filename passes the existence check but
            // makes the native copy fail after earlier files have already been written.
            Directory.CreateDirectory(Path.Combine(nativeStage, "datachannel.dll"));
            MethodInfo resolver = typeof(AutoUpdate).GetMethod("InstallTargetRelativePath", Hidden);
            MethodInfo scriptBuilder = typeof(AutoUpdate).GetMethod("ApplyScript", Hidden, null,
                new[] { typeof(string) }, null);
            MethodInfo launch = typeof(AutoUpdate).GetMethod("LaunchInstaller", Hidden);
            if (resolver == null || scriptBuilder == null || launch == null)
            {
                check(name, false, "updater rollback API missing");
                return;
            }
            string relative = (string)resolver.Invoke(null, new object[] { root, destination });
            File.WriteAllText(Path.Combine(update, "target.txt"), relative, Encoding.ASCII);
            File.WriteAllText(Path.Combine(update, "apply-update.cmd"),
                (string)scriptBuilder.Invoke(null, new object[] { relative }), Encoding.ASCII);
            process = (Process)launch.Invoke(null, new object[] { update });
            bool exited = process.WaitForExit(10000);
            if (!exited) StopInstaller(process);
            byte[] actual = File.ReadAllBytes(destination);
            bool managedRestored = actual.Length == oldManaged.Length;
            for (int i = 0; managedRestored && i < actual.Length; i++) managedRestored &= actual[i] == oldManaged[i];
            bool nativesClean = !Directory.Exists(nativeDestination)
                || Directory.GetFiles(nativeDestination, "*", SearchOption.TopDirectoryOnly).Length == 0;
            string result = File.Exists(Path.Combine(update, "last-result.txt"))
                ? File.ReadAllText(Path.Combine(update, "last-result.txt")) : "";
            check(name, exited && process.ExitCode == 4 && managedRestored
                    && nativesClean && result.StartsWith("rollback-ok", StringComparison.Ordinal),
                "exit=" + (exited ? process.ExitCode.ToString() : "timeout")
                    + " managed=" + managedRestored + " nativesClean=" + nativesClean
                    + " result=" + result.Trim());
        }
        finally
        {
            if (process != null) StopInstaller(process);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static void UpdaterLiteralPath(Action<string, bool, string> check, string suffix,
                                          string name, bool bepinex)
    {
        string root = Path.Combine(Path.GetTempPath(), "ifz-update-" + Guid.NewGuid().ToString("N") + suffix);
        string update = Path.Combine(root, "IFZ.ModPack", "update");
        string managed = Path.Combine(root, "Infection Free Zone_Data", "Managed");
        string staged = Path.Combine(update, "staged", "IFZ.ModPack.dll");
        string nativeStage = Path.Combine(update, "staged", "native", "win-x64");
        string nativeDestination = Path.Combine(root, "IFZ.ModPack", "native", "win-x64");
        string plugins = Path.Combine(root, "BepInEx", "plugins", "IFZ.ModPack");
        string destination = Path.Combine(bepinex ? plugins : managed, "IFZ.ModPack.dll");
        string otherDestination = Path.Combine(bepinex ? managed : plugins, "IFZ.ModPack.dll");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(staged)); Directory.CreateDirectory(managed);
            Directory.CreateDirectory(nativeStage);
            Directory.CreateDirectory(plugins); Directory.CreateDirectory(Path.GetDirectoryName(otherDestination));
            byte[] content = { 1, 2, 3, 4, 5 };
            File.WriteAllBytes(staged, content); File.WriteAllBytes(destination, new byte[] { 9 });
            string[] nativeNames = { "datachannel.dll", "msvcp140.dll", "vcruntime140.dll", "vcruntime140_1.dll" };
            for (int i = 0; i < nativeNames.Length; i++)
                File.WriteAllBytes(Path.Combine(nativeStage, nativeNames[i]), new byte[] { (byte)(20 + i) });
            File.WriteAllBytes(otherDestination, new byte[] { 8 });
            MethodInfo resolver = typeof(AutoUpdate).GetMethod("InstallTargetRelativePath", Hidden);
            MethodInfo scriptBuilder = typeof(AutoUpdate).GetMethod("ApplyScript", Hidden, null,
                new[] { typeof(string) }, null);
            if (resolver == null || scriptBuilder == null)
            {
                check(name, false, "loader-aware target API is missing");
                return;
            }
            string relative = (string)resolver.Invoke(null, new object[] { root, destination });
            File.WriteAllText(Path.Combine(update, "target.txt"), relative, Encoding.ASCII);
            string script = Path.Combine(update, "apply-update.cmd");
            File.WriteAllText(script, (string)scriptBuilder.Invoke(null, new object[] { relative }), Encoding.ASCII);
            using (var process = (Process)typeof(AutoUpdate).GetMethod("LaunchInstaller", Hidden).Invoke(null, new object[] { update }))
            {
                try
                {
                    bool exited = process.WaitForExit(10000);
                    if (!exited) StopInstaller(process);
                    bool same = File.ReadAllBytes(destination).Length == content.Length;
                    if (same)
                    {
                        byte[] actual = File.ReadAllBytes(destination);
                        for (int i = 0; i < content.Length; i++) same &= actual[i] == content[i];
                    }
                    string result = Path.Combine(update, "last-result.txt");
                    bool otherUnchanged = File.ReadAllBytes(otherDestination).Length == 1
                        && File.ReadAllBytes(otherDestination)[0] == 8;
                    bool natives = true;
                    for (int i = 0; i < nativeNames.Length; i++)
                    {
                        string file = Path.Combine(nativeDestination, nativeNames[i]);
                        natives &= File.Exists(file) && File.ReadAllBytes(file).Length == 1
                            && File.ReadAllBytes(file)[0] == (byte)(20 + i);
                    }
                    check(name, exited && process.ExitCode == 0 && same && otherUnchanged
                            && natives && !File.Exists(staged),
                        "exited=" + exited + " code=" + (exited ? process.ExitCode.ToString() : "timeout")
                            + " bytesMatch=" + same + " natives=" + natives + " otherUnchanged=" + otherUnchanged
                            + " staged=" + File.Exists(staged)
                            + " result=" + (File.Exists(result) ? File.ReadAllText(result).Split(' ')[0] : "missing"));
                }
                finally
                {
                    StopInstaller(process);
                }
            }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static void StopInstaller(Process process)
    {
        var sleepers = new List<Process>();
        try
        {
            if (!process.HasExited)
            {
                // ApplyScript's only external child is ping. Kill(true) requests its
                // termination, but waiting for cmd alone does not wait for that child.
                foreach (Process candidate in Process.GetProcessesByName("ping"))
                {
                    bool keep = false;
                    try
                    {
                        ProcessInformation info; int length;
                        if (NtQueryInformationProcess(candidate.Handle, 0, out info, Marshal.SizeOf(typeof(ProcessInformation)), out length) == 0
                            && info.ParentId.ToInt64() == process.Id)
                        {
                            sleepers.Add(candidate); keep = true;
                            Console.WriteLine("Updater cleanup: root=" + process.Id + " ping=" + candidate.Id);
                        }
                    }
                    catch (InvalidOperationException) { } // The candidate exited during enumeration.
                    catch (System.ComponentModel.Win32Exception) { } // An unrelated process is not accessible.
                    finally { if (!keep) candidate.Dispose(); }
                }
                try { process.Kill(true); }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
            if (!process.WaitForExit(5000)) throw new TimeoutException("update installer did not stop after termination");
            foreach (Process sleeper in sleepers)
                if (!sleeper.WaitForExit(5000)) throw new TimeoutException("update installer sleep process did not stop after termination");
            if (sleepers.Count > 0) Console.WriteLine("Updater cleanup: root and " + sleepers.Count + " ping processes exited");
        }
        finally { foreach (Process sleeper in sleepers) sleeper.Dispose(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        internal IntPtr Reserved1, PebBaseAddress, Reserved2, Reserved3, ProcessId, ParentId;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr process, int informationClass,
        out ProcessInformation information, int informationLength, out int returnLength);

    private static void RetryDoesNotCrossReload(Action<string, bool, string> check, bool reapply)
    {
        int calls = RequestsDispatcher.Calls, failures = RequestsDispatcher.FailNext;
        bool always = RequestsDispatcher.FailAlways;
        try
        {
            DownloadRetryPatches.Apply(new ModPackConfig
            {
                Enabled = true,
                DownloadRetry = new DownloadRetrySection { Enabled = true, MaxAttempts = 3, DelaySeconds = 0f }
            });
            RequestsDispatcher.Calls = 0; RequestsDispatcher.FailNext = 0; RequestsDispatcher.FailAlways = false;
            var task = new TaskCompletionSource<Response>(TaskCreationOptions.RunContinuationsAsynchronously);
            object wrapped = task.Task;
            DownloadRetryPatches.GetResponsePostfix(new RequestsDispatcher(), new URLRequest(),
                CancellationToken.None, ref wrapped);
            DownloadRetryPatches.RemoveAll();
            if (reapply) DownloadRetryPatches.Apply(new ModPackConfig
            {
                Enabled = true,
                DownloadRetry = new DownloadRetrySection { Enabled = true, MaxAttempts = 3, DelaySeconds = 0f }
            });
            task.SetException(new InvalidOperationException("original map download failed"));
            Exception failure = null;
            try { ((Task<Response>)wrapped).GetAwaiter().GetResult(); }
            catch (Exception error) { failure = error; }
            check("Download lifecycle: a request from the prior application cannot retry after " + (reapply ? "reapply" : "disable"),
                RequestsDispatcher.Calls == 0 && failure is InvalidOperationException
                    && failure.Message == "original map download failed",
                "calls=" + RequestsDispatcher.Calls + " failure=" + (failure == null ? "none" : failure.GetType().Name));
        }
        finally
        {
            DownloadRetryPatches.RemoveAll();
            RequestsDispatcher.Calls = calls; RequestsDispatcher.FailNext = failures; RequestsDispatcher.FailAlways = always;
        }
    }

    private static void RetryCancellationStopsWait(Action<string, bool, string> check)
    {
        int calls = RequestsDispatcher.Calls, failures = RequestsDispatcher.FailNext;
        bool always = RequestsDispatcher.FailAlways;
        try
        {
            DownloadRetryPatches.Apply(new ModPackConfig
            {
                Enabled = true,
                DownloadRetry = new DownloadRetrySection
                {
                    Enabled = true,
                    MaxAttempts = 3,
                    DelaySeconds = 30f
                }
            });
            RequestsDispatcher.Calls = 0; RequestsDispatcher.FailNext = 0;
            RequestsDispatcher.FailAlways = false;
            var source = new TaskCompletionSource<Response>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            object wrapped = source.Task;
            DownloadRetryPatches.GetResponsePostfix(new RequestsDispatcher(), new URLRequest(),
                CancellationToken.None, ref wrapped);
            source.SetException(new InvalidOperationException("transient map download failure"));
            FieldInfo waitsField = typeof(DownloadRetryPatches).GetField("_waitCancels", Hidden);
            object waits = waitsField == null ? null : waitsField.GetValue(null);
            PropertyInfo count = waits == null ? null : waits.GetType().GetProperty("Count");
            var clock = Stopwatch.StartNew();
            int active = 0;
            while (clock.ElapsedMilliseconds < 1500)
            {
                active = count == null ? 0 : (int)count.GetValue(waits, null);
                if (active > 0) break;
                Thread.Sleep(10);
            }
            var released = Stopwatch.StartNew();
            DownloadRetryPatches.RemoveAll();
            Exception failure = null;
            try { ((Task<Response>)wrapped).GetAwaiter().GetResult(); }
            catch (Exception error) { failure = error; }
            released.Stop();
            check("Download lifecycle: disabling cancels an in-flight retry delay promptly",
                active > 0 && released.ElapsedMilliseconds < 750
                    && RequestsDispatcher.Calls == 0
                    && failure is OperationCanceledException,
                "active=" + active + " elapsed=" + released.ElapsedMilliseconds
                    + " calls=" + RequestsDispatcher.Calls
                    + " failure=" + (failure == null ? "none" : failure.GetType().Name));
        }
        finally
        {
            DownloadRetryPatches.RemoveAll();
            RequestsDispatcher.Calls = calls; RequestsDispatcher.FailNext = failures;
            RequestsDispatcher.FailAlways = always;
        }
    }
}
