using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;

namespace IFZ.ModPack
{
    /// <summary>
    /// Download retry layer: the game's own downloader (RequestsDispatcher.GetResponse)
    /// already fails over between its servers, but all of that happens back-to-back within
    /// a few seconds. When the connection to the data service is being reset (2026-11-15:
    /// SecureChannelFailure / "connection was reset"), every attempt inside one call fails
    /// together, the game reports CRASH - DOWNLOAD, and the new map is generated EMPTY -
    /// no buildings, no roads, no HQ candidates.
    ///
    /// This layer does NOT replace any game logic. A postfix wraps the Task&lt;Response&gt;
    /// the game returns and, when it faults (anything except a cancellation), waits a bit
    /// and re-invokes the original downloader - giving the vanilla server failover a fresh
    /// window seconds later. Re-invocations are marked per-request so the postfix never
    /// wraps itself (the retry count stays exactly MaxAttempts, not exponential).
    /// </summary>
    [Serializable]
    public class DownloadRetrySection
    {
        /// <summary>OFF by default so a new section never changes existing test contracts.</summary>
        public bool Enabled = false;
        /// <summary>Total tries per request (the game's own failover runs inside each try).</summary>
        public int MaxAttempts = 3;
        /// <summary>Seconds to wait between tries; resets give the network time to recover.</summary>
        public float DelaySeconds = 3f;
    }

    public static class DownloadRetryPatches
    {
        private const string HarmonyId = "ifz.modpack.download";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static bool _applied;
        private static DownloadRetrySection _s;
        private static MethodInfo _getResponse;
        private static int _generation;

        /// <summary>Requests already inside a retry wrapper - the postfix must not wrap its
        /// own re-invocations, otherwise attempts would multiply per nesting level.</summary>
        private static readonly ConcurrentDictionary<object, byte> _inflight =
            new ConcurrentDictionary<object, byte>();
        private static readonly ConcurrentDictionary<CancellationTokenSource, byte> _waitCancels =
            new ConcurrentDictionary<CancellationTokenSource, byte>();

        private static readonly MethodInfo _wrapGeneric = typeof(DownloadRetryPatches).GetMethod(
            "WrapGeneric", BindingFlags.NonPublic | BindingFlags.Static);

        public static bool Applied { get { return _applied; } }

        public static int Apply(ModPackConfig cfg)
        {
            RemoveAll();
            if (cfg == null || !cfg.Enabled) return 0;
            DownloadRetrySection section = cfg.DownloadRetry;
            if (section == null || !section.Enabled)
            {
                ModPackLog.VerboseInfo("download retry disabled by config");
                return 0;
            }
            if (section.MaxAttempts < 1) section.MaxAttempts = 1;
            _s = section;

            Type dispatcher = ReflectionUtil.FindType(
                "MapOperator.Runtime.Providers.Downloaders.RequestsDispatcher");
            if (dispatcher == null)
            {
                ModPackLog.Warn("download retry unavailable: RequestsDispatcher not found");
                return 0;
            }
            _getResponse = dispatcher.GetMethod("GetResponse",
                BindingFlags.Public | BindingFlags.Instance);
            if (_getResponse == null)
            {
                ModPackLog.Warn("download retry unavailable: GetResponse not found");
                return 0;
            }

            Harmony.Patch(_getResponse, null, new HarmonyMethod(typeof(DownloadRetryPatches)
                .GetMethod("GetResponsePostfix", BindingFlags.Public | BindingFlags.Static)));
            _applied = true;
            ModPackLog.Info("download retry armed | attempts=" + section.MaxAttempts
                            + " delay=" + section.DelaySeconds.ToString("0.#") + "s");
            return 1;
        }

        public static void RemoveAll()
        {
            Interlocked.Increment(ref _generation);
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception e) { ModPackLog.Warn("download retry unpatch failed: " + e.Message); }
            _applied = false;
            _s = null;
            _getResponse = null;
            _inflight.Clear();
            foreach (CancellationTokenSource wait in _waitCancels.Keys)
            {
                try { wait.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        }

        public static void GetResponsePostfix(object __instance, object request,
            CancellationToken token, ref object __result)
        {
            if (_s == null || __result == null || request == null) return;
            if (_inflight.ContainsKey(request)) return;   // our own re-invocation: leave it raw
            Type t = TaskType(__result.GetType());
            if (t == null) return;
            _inflight[request] = 1;
            try
            {
                MethodInfo closed = _wrapGeneric.MakeGenericMethod(t.GetGenericArguments()[0]);
                __result = closed.Invoke(null, new object[] { __result, __instance, request, token });
            }
            catch (Exception)
            {
                _inflight.TryRemove(request, out _);      // wrapper never started - unmark
                throw;
            }
        }

        private static async Task<T> WrapGeneric<T>(Task<T> task, object instance,
            object request, CancellationToken token)
        {
            int generation = Volatile.Read(ref _generation);
            DownloadRetrySection settings = _s;
            MethodInfo downloader = _getResponse;
            int max = settings == null ? 1 : settings.MaxAttempts;
            float delay = settings == null ? 3f : settings.DelaySeconds;
            using (CancellationTokenSource waitCancel =
                CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                try
                {
                    for (int attempt = 1; ; attempt++)
                    {
                        try
                        {
                            return await task;
                        }
                        catch (Exception e) when (!(e is OperationCanceledException))
                        {
                            if (generation != Volatile.Read(ref _generation)) throw;
                            if (attempt >= max || waitCancel.IsCancellationRequested)
                            {
                                ModPackLog.Warn("download failed after " + attempt + " attempt(s): "
                                                + e.Message + " - the map may come out empty");
                                throw;
                            }
                            ModPackLog.Warn("download attempt " + attempt + "/" + max
                                            + " failed (" + e.GetType().Name + ") - retrying in "
                                            + delay.ToString("0.#") + "s");
                            _waitCancels.TryAdd(waitCancel, 1);
                            try
                            {
                                // Teardown may have incremented the generation before this
                                // delay registered itself. Cancel immediately so a late entry
                                // can never wait outside RemoveAll's cancellation snapshot.
                                if (generation != Volatile.Read(ref _generation)
                                    || waitCancel.IsCancellationRequested)
                                    waitCancel.Cancel();
                                await Task.Delay(TimeSpan.FromSeconds(delay), waitCancel.Token);
                            }
                            finally { _waitCancels.TryRemove(waitCancel, out _); }
                            if (generation != Volatile.Read(ref _generation)) throw;
                            // Re-invoke the (patched) downloader: the vanilla multi-server
                            // failover runs fresh inside every try. The postfix sees the request
                            // in _inflight and returns this call's task unwrapped.
                            task = (Task<T>)downloader.Invoke(instance,
                                new object[] { request, token });
                        }
                    }
                }
                finally
                {
                    if (generation == Volatile.Read(ref _generation))
                        _inflight.TryRemove(request, out _);
                }
            }
        }

        /// <summary>The runtime type of an async task is an internal state-machine box
        /// deriving from Task&lt;T&gt; - walk to the first Task&lt;T&gt; ancestor.</summary>
        private static Type TaskType(Type t)
        {
            while (t != null && (!t.IsGenericType || t.GetGenericTypeDefinition() != typeof(Task<>)))
                t = t.BaseType;
            return t;
        }
    }
}
