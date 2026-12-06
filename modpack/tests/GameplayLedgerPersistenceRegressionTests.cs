using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using IFZ.ModPack;
using Newtonsoft.Json.Linq;

internal static class GameplayLedgerPersistenceRegressionTests
{
    private static void Save(string root, string id)
    {
        GameplayPersistence.NativeSavePrefix();
        CommitNativeSave(root, id, 0f);
        GameplayPersistence.NativeSavedPostfix(true, Path.Combine(root, "Saves", id));
    }

    private static bool CommitNativeSave(string root, string id, float ammo, bool rejectIdentity = false,
        bool blockPreparedMove = false, bool blockOldMove = false)
    {
        string temporaryRoot = NativeTempRoot(root);
        string temporary = Path.Combine(temporaryRoot, id);
        string native = Path.Combine(root, "Saves", id);
        if (Directory.Exists(temporary)) Directory.Delete(temporary, true);
        Directory.CreateDirectory(temporary);
        File.WriteAllText(Path.Combine(temporary, "info.json"), new JObject {
            ["Version"] = "0.26.11.21 10 BETA", ["Name"] = id, ["DateTime"] = DateTime.UtcNow,
            ["Coordinates"] = new JObject { ["x"] = 1, ["y"] = 2 }, ["Zoom"] = 15,
            ["Padding"] = 2, ["ExpeditionSize"] = 9, ["PlayedVersions"] = new JArray("0.26.11.21 10 BETA")
        }.ToString());
        File.WriteAllText(Path.Combine(temporary, "data.json"), new JObject {
            ["Resources"] = new JArray(new JObject {
                ["resourceType"] = (int)Gameplay.GameResources.ResourceID.res_ammo, ["value"] = ammo })
        }.ToString());
        SafeFileHandle directoryLock = null;
        try
        {
            if (rejectIdentity) Directory.CreateDirectory(Path.Combine(temporary, "IFZ.ModPack.snapshot"));
            MethodInfo prepared = typeof(GameplayPersistence).GetMethod("NativeSnapshotPreparedPostfix");
            if (prepared != null) prepared.Invoke(null, new object[] { temporary });
            if (blockPreparedMove || blockOldMove)
            {
                directoryLock = LockDirectoryMove(blockOldMove ? native : temporary);
                if (directoryLock.IsInvalid) throw new InvalidOperationException("The native directory failure fixture could not acquire its lock");
            }
            // SaveGame replaces the target only after its metadata preparation succeeds.
            if (Directory.Exists(native))
            {
                MethodInfo delete = typeof(GameplayPersistence).GetMethod("NativeSnapshotDeletePrefix");
                if (delete == null || (bool)delete.Invoke(null, new object[] { native })) Directory.Delete(native, true);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(native));
            MethodInfo move = typeof(GameplayPersistence).GetMethod("NativeSnapshotMovePrefix");
            if (move == null || (bool)move.Invoke(null, new object[] { temporary, native })) Directory.Move(temporary, native);
            return true;
        }
        catch (TargetInvocationException)
        { return false; } // SaveHandler.SaveGame catches exceptions from the production save boundaries.
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        finally
        {
            if (directoryLock != null) directoryLock.Dispose();
            // Native SaveGame always removes its prepared directory in finally, even
            // when the final move failed. Observe results only after this cleanup.
            if (Directory.Exists(temporary)) Directory.Delete(temporary, true);
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle OpenDirectory(string path, uint access, uint share,
        IntPtr security, uint disposition, uint flags, IntPtr template);

    private static SafeFileHandle LockDirectoryMove(string path)
    {
        // Permit normal reads/writes, but make the real Windows directory rename fail.
        return OpenDirectory(path, 0x80000000, 3, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
    }

    private static string NativeTempRoot(string root)
    {
        string temporaryRoot = Path.Combine(root, "TempSaves");
        FieldInfo tempField = typeof(Ifz.SaveHandler).GetField("SavesTempPath", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        PropertyInfo tempProperty = typeof(Ifz.SaveHandler).GetProperty("SavesTempPath", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        if (tempField != null) temporaryRoot = (string)tempField.GetValue(null);
        else if (tempProperty != null) temporaryRoot = (string)tempProperty.GetValue(null, null);
        return temporaryRoot;
    }

    private static void LoadNative(string id)
    {
        Ifz.SaveHandler.LastMapPlayed = id;
        Ifz.SaveHandler.MarkedToLoadSave = true;
        GameplayPersistence.NativeInitPostfix();
        GameplayPersistence.NativeLoadedPostfix(true);
    }

    public static void Run(Action<string, bool, string> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "ifz-ledger-persistence-" + Guid.NewGuid().ToString("N"));
        string previousRoot = UnityEngine.Application.persistentDataPath;
        float previousNow = Controllers.Time.TimeController.GameplayTime;
        int previousDay = Controllers.Time.TimeController.Day;
        bool previousPaused = Controllers.Time.TimeController.IsPaused;
        bool previousMarked = Ifz.SaveHandler.MarkedToLoadSave;
        string previousSave = Ifz.SaveHandler.LastMapPlayed;
        Func<string, float, bool> previousSink = ContractBoard.RewardSink;
        var config = new ModPackConfig { Enabled = true, Multiplayer = new MultiplayerSection { Enabled = false },
            Security = new SecuritySection(), Contracts = new ContractSection() };
        try
        {
            UnityEngine.Application.persistentDataPath = root;
            Controllers.Time.TimeController.GameplayTime = 100f;
            Controllers.Time.TimeController.Day = 5;
            Controllers.Time.TimeController.IsPaused = false;
            GameBridge.Reset();
            GameplayPersistence.Apply(config); SecurityPatches.Apply(config); ContractPatches.Apply(config);
            GameplayPersistence.ResetSession();
            ContractBoard.Arm(config.Contracts, 5);
            for (int i = 0; i < 4; i++) SecurityControl.OnLairCleared(config.Security);
            SecurityControl.OnRaidLanded(config.Security);
            SecurityControl.TryCallOffRaid(config.Security, 0f);
            SecurityControl.DecayToDay(5, config.Security);
            SecurityControl.DecayToDay(7, config.Security);
            ContractBoard.OnDay(6, -1f, -1f, -1f, -1, 110f);
            ContractBoard.OnDay(7, -1f, -1f, -1f, -1, 120f);
            Controllers.Time.TimeController.GameplayTime = 120f;
            Controllers.Time.TimeController.Day = 7;
            GameplayPersistence.NativeSavePrefix();
            SecurityControl.OnLairCleared(config.Security);
            ContractBoard.ResetSession();
            CommitNativeSave(root, "ledgers", 0f);
            GameplayPersistence.NativeSavedPostfix(true, Path.Combine(root, "Saves", "ledgers"));
            string directory = Path.Combine(root, "IFZ.ModPack", "Saves", "ledgers");
            string path = Path.Combine(directory, "gameplay.json");
            string saved = File.ReadAllText(path);
            Controllers.Time.TimeController.GameplayTime = 500f;
            LoadNative("ledgers");
            check("Gameplay ledger persistence: native save/load preserves spent and decayed security from the frozen snapshot",
                Math.Abs(SecurityControl.Security - 0.25f) < 0.001f && SecurityControl.LairsCleared == 4
                    && SecurityControl.Breaches == 1 && SecurityControl.RaidsCalledOff == 1,
                "rating=" + SecurityControl.Security + " lairs=" + SecurityControl.LairsCleared);
            Contract active = ContractBoard.Active;
            check("Gameplay ledger persistence: unfinished chores retain their original target, baseline, deadline and schedule",
                active != null && active.Kind == ContractKind.HoldNights && active.IssuedDay == 6
                    && active.DueDay == 9 && active.Baseline == 6f && active.Target == 3f && active.Progress == 1f
                    && active.RewardResource == "res_ammo" && active.RewardAmount == 30f
                    && ContractBoard.Issued == 1 && ContractBoard.Completed == 0 && ContractBoard.NextIssueDay == 9,
                "same native save identity restores both ledgers");
            SecurityPatches.CaptureHideouts(new Gameplay.Units.Enemy.Hideouts.HideoutsController { ClearedCount = 20 });
            SecurityPatches.Tick(); ContractPatches.Tick();
            check("Gameplay ledger persistence: the first resumed tick neither reseeds security nor discards an unfinished chore",
                Math.Abs(SecurityControl.Security - 0.25f) < 0.001f
                    && ContractBoard.Active != null && ContractBoard.Active.IssuedDay == 6 && ContractBoard.NextIssueDay == 9,
                "the load clock is rebased while saved deadlines remain absolute game days");
            SecurityControl.OnLairCleared(config.Security);
            GameplayPersistence.NativeLoadedPostfix(true); GameplayPersistence.Tick();
            check("Gameplay ledger persistence: repeated native completion cannot roll the restored ledgers backward",
                Math.Abs(SecurityControl.Security - 0.43f) < 0.001f && SecurityControl.LairsCleared == 5,
                "loading completion consumes the pending directory exactly once");

            int payments = 0;
            ContractBoard.RewardSink = delegate(string resource, float amount)
            { payments++; return resource == "res_ammo" && amount == 30f; };
            ContractBoard.OnDay(9, -1f, -1f, -1f, -1, 510f);
            check("Gameplay ledger persistence: a restored unfinished chore pays its saved reward exactly once",
                payments == 1 && ContractBoard.Completed == 1 && ContractBoard.Issued == 2,
                "the saved hold-nights objective finishes without a replacement deadline");
            Controllers.Time.TimeController.Day = 9; Controllers.Time.TimeController.GameplayTime = 510f;
            Save(root, "completed");
            Controllers.Time.TimeController.GameplayTime = 800f; LoadNative("completed");
            ContractPatches.Tick();
            ContractBoard.OnDay(9, -1f, -1f, -1f, -1, 801f);
            check("Gameplay ledger persistence: completed chores and the successor survive reload without a duplicate payout",
                payments == 1 && ContractBoard.Completed == 1 && ContractBoard.Issued == 2
                    && ContractBoard.Active != null && ContractBoard.Active.IssuedDay == 9
                    && ContractBoard.NextIssueDay == 12,
                "completion counters and the next issue day come from the same save snapshot");
            SecurityControl.Reset();
            Save(root, "zero-security"); LoadNative("zero-security");
            SecurityPatches.CaptureHideouts(new Gameplay.Units.Enemy.Hideouts.HideoutsController { ClearedCount = 20 });
            SecurityPatches.Tick();
            check("Gameplay ledger persistence: an authoritative zero rating is not replaced by historical cleared lairs",
                SecurityControl.Security == 0f && SecurityControl.LairsCleared == 0,
                "zero and an absent legacy ledger have different meanings");

            Controllers.Time.TimeController.Day = 12; Controllers.Time.TimeController.GameplayTime = 810f;
            ContractBoard.RewardSink = delegate(string resource, float amount) { return false; };
            ContractBoard.OnDay(12, -1f, -1f, -1f, -1, 810f);
            Save(root, "pending-reward");
            Controllers.Time.TimeController.GameplayTime = 1000f; LoadNative("pending-reward");
            bool pending = ContractBoard.Active != null && ContractBoard.Active.IssuedDay == 9
                && ContractBoard.Active.Progress == 3f && ContractBoard.Completed == 1;
            ContractBoard.RewardSink = delegate(string resource, float amount) { payments++; return true; };
            ContractBoard.OnDay(13, -1f, -1f, -1f, -1, 1010f);
            ContractBoard.OnDay(13, -1f, -1f, -1f, -1, 1011f);
            check("Gameplay ledger persistence: a reward blocked by storage remains pending across reload and retries once",
                pending && payments == 2 && ContractBoard.Completed == 2,
                "payout failure does not discard the objective or duplicate a later successful payment");

            JObject legacy = JObject.Parse(saved); legacy.Remove("Security"); legacy.Remove("Contracts");
            File.WriteAllText(path, legacy.ToString());
            bool loaded = GameplayPersistence.Load(directory, new object[0], 900f, 7, config);
            SecurityPatches.CaptureHideouts(new Gameplay.Units.Enemy.Hideouts.HideoutsController { ClearedCount = 2 });
            Controllers.Time.TimeController.Day = 7; SecurityPatches.Tick();
            ContractBoard.OnDay(7, -1f, -1f, -1f, -1, 900f);
            check("Gameplay ledger persistence: legacy saves without the optional ledgers retain the original initialization path",
                loaded && Math.Abs(SecurityControl.Security - 0.36f) < 0.001f
                    && ContractBoard.Active == null && ContractBoard.Issued == 0 && ContractBoard.NextIssueDay == 8,
                "missing new fields clear stale state and permit native lair seeding");
            GameplayPersistence.Load(directory, new object[0], 900f, 7, config);
            Controllers.Time.TimeController.GameplayTime = 900f;
            Save(root, "legacy-before-tick"); LoadNative("legacy-before-tick");
            SecurityPatches.CaptureHideouts(new Gameplay.Units.Enemy.Hideouts.HideoutsController { ClearedCount = 2 });
            SecurityPatches.Tick();
            check("Gameplay ledger persistence: re-saving a legacy world before its first tick preserves pending native lair seeding",
                Math.Abs(SecurityControl.Security - 0.36f) < 0.001f,
                "an uninitialized legacy ledger cannot become an authoritative saved zero");

            JObject invalid = JObject.Parse(saved);
            invalid["Security"] = new JObject { ["Rating"] = -1f, ["LairsCleared"] = 4, ["LastDecayDay"] = 7 };
            File.WriteAllText(path, invalid.ToString());
            loaded = GameplayPersistence.Load(directory, new object[0], 900f, 7, config);
            check("Gameplay ledger persistence: invalid security rejects the complete snapshot and clears stale ledgers",
                !loaded && GameplayPersistence.LastLoadError.Length > 0 && SecurityControl.Security == 0f
                    && ContractBoard.Active == null && ContractBoard.Issued == 0,
                "an invalid optional ledger cannot be ignored while claiming a successful load");
            invalid = JObject.Parse(saved);
            invalid["Contracts"] = new JObject { ["Issued"] = 1, ["LastDay"] = 7, ["NextIssueDay"] = 9,
                ["Active"] = new JObject { ["Kind"] = 99, ["IssuedDay"] = 6, ["DueDay"] = 9,
                    ["Target"] = 3f, ["Baseline"] = 6f, ["RewardAmount"] = 30f, ["RewardResource"] = "res_ammo" } };
            File.WriteAllText(path, invalid.ToString());
            loaded = GameplayPersistence.Load(directory, new object[0], 900f, 7, config);
            check("Gameplay ledger persistence: unknown chore kinds cannot enter the resumed payout path",
                !loaded && GameplayPersistence.LastLoadError.Length > 0 && ContractBoard.Active == null,
                "saved objectives are validated before either ledger is restored");
            InFlightSaves(check, config, root);
            LateInstallationSaves(check, config, root);
            PreparedMoveBoundaries(check, root);
            AtomicNativeReplacement(check, root);
            SnapshotCaptureFailure(check, config, root);
            SidecarWriteFailure(check, config, root);
        }
        finally
        {
            GameplayPersistence.RemoveAll(); SecurityPatches.RemoveAll(); ContractPatches.RemoveAll();
            ContractBoard.RewardSink = previousSink;
            UnityEngine.Application.persistentDataPath = previousRoot;
            Controllers.Time.TimeController.GameplayTime = previousNow;
            Controllers.Time.TimeController.Day = previousDay; Controllers.Time.TimeController.IsPaused = previousPaused;
            Ifz.SaveHandler.MarkedToLoadSave = previousMarked; Ifz.SaveHandler.LastMapPlayed = previousSave;
            GameBridge.Reset();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static void InFlightSaves(Action<string, bool, string> check, ModPackConfig config, string root)
    {
        int paid = 0;
        ContractBoard.RewardSink = delegate(string resource, float amount) { paid++; return true; };
        Action prepare = delegate
        {
            GameplayPersistence.ResetSession();
            ContractBoard.Arm(config.Contracts, 1);
            ContractBoard.OnDay(2, -1f, -1f, -1f, -1, 200f);
            Controllers.Time.TimeController.Day = 5; Controllers.Time.TimeController.GameplayTime = 500f;
            paid = 0;
        };
        prepare();
        var serialize = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        object scope; GameplayPersistence.NativeSaveScopedPrefix(out scope);
        int nativeSavedRewards = -1;
        Task<bool> successful = Task.Run(async delegate
        {
            await serialize.Task;
            nativeSavedRewards = paid;
            CommitNativeSave(root, "inflight-success", 0f);
            GameplayPersistence.NativeSavedPostfix(true, Path.Combine(root, "Saves", "inflight-success"));
            return true;
        });
        GameplayPersistence.NativeSaveTaskPostfix(scope, successful);
        ContractPatches.Tick();
        check("Gameplay save boundary: an asynchronous native save defers chore payouts before resource serialization",
            paid == 0 && ContractBoard.Completed == 0 && ContractBoard.Active != null && ContractBoard.Active.IssuedDay == 2,
            "the Unity tick runs outside the save AsyncLocal execution context");
        serialize.SetResult(true); successful.GetAwaiter().GetResult();
        ContractPatches.Tick(); ContractPatches.Tick();
        check("Gameplay save boundary: successful native completion releases the pending chore exactly once",
            paid == 1 && ContractBoard.Completed == 1 && nativeSavedRewards == 0,
            "the reward enters the live world only after its native resource snapshot is frozen");
        paid = nativeSavedRewards; LoadNative("inflight-success");
        ContractPatches.Tick(); ContractPatches.Tick();
        check("Gameplay save boundary: reloading native resources and the frozen chore cannot duplicate the same reward",
            paid == 1 && ContractBoard.Completed == 1,
            "native resources were captured before the deferred reward, so the restored pending chore pays once");

        prepare();
        var failed = new TaskCompletionSource<bool>();
        GameplayPersistence.NativeSaveScopedPrefix(out scope); GameplayPersistence.NativeSaveTaskPostfix(scope, failed.Task);
        ContractPatches.Tick(); bool failureDeferred = paid == 0;
        failed.SetResult(false); ContractPatches.Tick();
        check("Gameplay save boundary: an unsuccessful native task without a saved signal releases deferred rewards",
            failureDeferred && paid == 1 && ContractBoard.Completed == 1,
            "native failure cannot leave daily chores blocked forever");

        prepare();
        var cancelled = new TaskCompletionSource<bool>();
        GameplayPersistence.NativeSaveScopedPrefix(out scope); GameplayPersistence.NativeSaveTaskPostfix(scope, cancelled.Task);
        ContractPatches.Tick(); bool cancelDeferred = paid == 0;
        cancelled.SetCanceled(); ContractPatches.Tick();
        check("Gameplay save boundary: native task cancellation releases deferred rewards without changing cancellation",
            cancelDeferred && cancelled.Task.IsCanceled && paid == 1,
            "task cancellation is a terminal save boundary even without OnSavedSignal");

        prepare();
        var faulted = new TaskCompletionSource<bool>();
        var failure = new IOException("native serialization failed");
        GameplayPersistence.NativeSaveScopedPrefix(out scope); GameplayPersistence.NativeSaveTaskPostfix(scope, faulted.Task);
        ContractPatches.Tick(); bool faultDeferred = paid == 0;
        faulted.SetException(failure); ContractPatches.Tick();
        check("Gameplay save boundary: native task faults release deferred rewards and preserve the original exception",
            faultDeferred && paid == 1 && faulted.Task.IsFaulted
                && ReferenceEquals(faulted.Task.Exception.InnerException, failure),
            "cleanup failures before the native saved signal must also release the save guard");

        prepare();
        GameplayPersistence.NativeSaveScopedPrefix(out scope);
        ContractPatches.Tick(); bool missingDeferred = paid == 0;
        GameplayPersistence.NativeSaveTaskPostfix(scope, null); ContractPatches.Tick();
        check("Gameplay save boundary: a missing native task releases its scope instead of wedging chore settlement",
            missingDeferred && paid == 1, "invalid native completion still ends the mod's save scope");

        prepare();
        GameplayPersistence.NativeSaveScopedPrefix(out scope);
        ContractPatches.Tick(); bool synchronousDeferred = paid == 0;
        MethodInfo finalizer = typeof(GameplayPersistence).GetMethod("NativeSaveFinalizer", BindingFlags.Public | BindingFlags.Static);
        object preserved = finalizer == null ? null : finalizer.Invoke(null, new object[] { scope, failure });
        ContractPatches.Tick();
        check("Gameplay save boundary: synchronous native failure releases its scope and propagates the same exception",
            synchronousDeferred && finalizer != null && ReferenceEquals(preserved, failure) && paid == 1,
            "the Harmony finalizer owns failure before a native Task can be returned");
        GameplayPersistence.NativeSaveScopedPostfix(null);

        prepare();
        var first = new TaskCompletionSource<bool>(); var second = new TaskCompletionSource<bool>();
        GameplayPersistence.NativeSaveScopedPrefix(out scope); GameplayPersistence.NativeSaveTaskPostfix(scope, first.Task);
        GameplayPersistence.NativeSaveScopedPrefix(out scope); GameplayPersistence.NativeSaveTaskPostfix(scope, second.Task);
        second.SetResult(true); ContractPatches.Tick(); bool overlapDeferred = paid == 0;
        first.SetResult(false); ContractPatches.Tick();
        check("Gameplay save boundary: overlapping native saves defer payouts until the final scope completes",
            overlapDeferred && paid == 1, "reverse completion cannot release an earlier outstanding snapshot");

        prepare();
        var oldWorld = new TaskCompletionSource<bool>(); var newWorld = new TaskCompletionSource<bool>();
        GameplayPersistence.NativeSaveScopedPrefix(out scope); GameplayPersistence.NativeSaveTaskPostfix(scope, oldWorld.Task);
        prepare();
        GameplayPersistence.NativeSaveScopedPrefix(out scope); GameplayPersistence.NativeSaveTaskPostfix(scope, newWorld.Task);
        oldWorld.SetResult(false); ContractPatches.Tick(); bool newWorldDeferred = paid == 0;
        newWorld.SetResult(false); ContractPatches.Tick();
        check("Gameplay save boundary: a prior world's completion cannot release a newer world's save guard",
            newWorldDeferred && paid == 1, "world reset retires old scope identities without decrementing new work");

        prepare();
        var abandoned = new TaskCompletionSource<bool>();
        GameplayPersistence.NativeSaveScopedPrefix(out scope); GameplayPersistence.NativeSaveTaskPostfix(scope, abandoned.Task);
        prepare(); ContractPatches.Tick(); abandoned.SetCanceled();
        check("Gameplay save boundary: world initialization clears an unfinished old save's settlement guard",
            paid == 1 && abandoned.Task.IsCanceled, "an unrelated world's save cannot stall the new colony");
    }

    private static void LateInstallationSaves(Action<string, bool, string> check, ModPackConfig config, string root)
    {
        bool wasStarted = ZenjectExtensions.Installers.GameInitializer.IsGameStarted;
        bool wasNewGame = Ifz.SaveHandler.NewGameNoSave, wasLoading = Ifz.SaveHandler.LoadingData;
        string loadError = Ifz.SaveHandler.LoadSaveExceptionStackTrace;
        int paid = 0;
        try
        {
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = false;
            Ifz.SaveHandler.NewGameNoSave = false; Ifz.SaveHandler.LoadingData = false;
            Ifz.SaveHandler.LoadSaveExceptionStackTrace = null;
            GameplayPersistence.ResetSession();
            ContractBoard.Arm(config.Contracts, 1);
            ContractBoard.OnDay(2, -1f, -1f, -1f, -1, 200f);
            for (int i = 0; i < 4; i++) SecurityControl.OnLairCleared(config.Security);
            Controllers.Time.TimeController.Day = 5; Controllers.Time.TimeController.GameplayTime = 500f;
            Save(root, "late-install-source");
            string directory = Path.Combine(root, "IFZ.ModPack", "Saves", "late-install-source");
            ContractBoard.RewardSink = delegate(string resource, float amount) { paid++; return true; };

            var nativeSave = new TaskCompletionSource<bool>();
            object scope; GameplayPersistence.NativeSaveScopedPrefix(out scope);
            GameplayPersistence.NativeSaveTaskPostfix(scope, nativeSave.Task);
            GameplayPersistence.Load(directory, new object[0], 500f, 5, config);
            ContractPatches.Tick();
            bool deferredAcrossLoad = paid == 0 && ContractBoard.Completed == 0;
            nativeSave.SetResult(false); ContractPatches.Tick();
            check("Gameplay save boundary: same-world ledger restoration retains the outstanding native save guard",
                deferredAcrossLoad && paid == 1 && ContractBoard.Completed == 1,
                "restoring ledger state is not a native world transition");

            GameplayPersistence.RemoveAll(); GameplayPersistence.Apply(config);
            ContractPatches.Apply(config);
            Ifz.SaveHandler.MarkedToLoadSave = true; Ifz.SaveHandler.LastMapPlayed = "late-install-source";
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = true; paid = 0;
            var serialize = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            GameplayPersistence.NativeSaveScopedPrefix(out scope);
            bool restoredBeforeSerialization = SecurityControl.LairsCleared == 4 && ContractBoard.Active != null
                && ContractBoard.Active.IssuedDay == 2;
            Task<bool> successful = Task.Run(async delegate
            {
                await serialize.Task;
                CommitNativeSave(root, "late-install-result", 0f);
                GameplayPersistence.NativeSavedPostfix(true, Path.Combine(root, "Saves", "late-install-result"));
                return true;
            });
            GameplayPersistence.NativeSaveTaskPostfix(scope, successful);
            GameplayPersistence.Tick(); ContractPatches.Tick();
            bool deferredDuringSerialization = paid == 0;
            serialize.SetResult(true); successful.GetAwaiter().GetResult();
            JObject snapshot = JObject.Parse(File.ReadAllText(Path.Combine(root, "IFZ.ModPack", "Saves",
                "late-install-result", "gameplay.json")));
            JToken savedContract = snapshot["Contracts"]?["Active"];
            check("Gameplay save boundary: the first late-installed save restores ledgers before freezing its snapshot",
                restoredBeforeSerialization && deferredDuringSerialization
                    && (int?)snapshot["Security"]?["LairsCleared"] == 4
                    && savedContract != null && savedContract.Type == JTokenType.Object
                    && (int?)savedContract["IssuedDay"] == 2,
                "a save requested before the first Unity tick preserves the loaded ledgers and defers settlement");
        }
        finally
        {
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = wasStarted;
            Ifz.SaveHandler.NewGameNoSave = wasNewGame; Ifz.SaveHandler.LoadingData = wasLoading;
            Ifz.SaveHandler.LoadSaveExceptionStackTrace = loadError;
        }
    }

    private static void PreparedMoveBoundaries(Action<string, bool, string> check, string root)
    {
        bool started = ZenjectExtensions.Installers.GameInitializer.IsGameStarted;
        ZenjectExtensions.Installers.GameInitializer.IsGameStarted = false; GameplayPersistence.Tick();
        object scope; GameplayPersistence.NativeSaveScopedPrefix(out scope);
        string temporary = Path.Combine(NativeTempRoot(root), "move-boundary");
        string native = Path.Combine(root, "Saves", "move-boundary");
        string unrelated = Path.Combine(root, "metadata-outside-native-temp");
        Directory.CreateDirectory(temporary); Directory.CreateDirectory(unrelated);
        MethodInfo prepared = typeof(GameplayPersistence).GetMethod("NativeSnapshotPreparedPostfix");
        MethodInfo move = typeof(GameplayPersistence).GetMethod("NativeSnapshotMovePrefix");
        bool moved = false;
        try
        {
            if (prepared != null) prepared.Invoke(null, new object[] { temporary });
            string marker = Path.Combine(temporary, "IFZ.ModPack.snapshot");
            string identity = File.Exists(marker) ? File.ReadAllText(marker) : null;
            bool outsideRejected = false;
            try { if (prepared != null) prepared.Invoke(null, new object[] { unrelated }); }
            catch (TargetInvocationException e) when (e.InnerException is InvalidDataException) { outsideRejected = true; }
            check("Gameplay save identity: metadata preparation rejects paths outside the actual native temporary root",
                outsideRejected && !File.Exists(Path.Combine(unrelated, "IFZ.ModPack.snapshot")),
                "metadata rename calls cannot write a save marker outside the pending native attempt");
            bool passThrough = move == null || (bool)move.Invoke(null, new object[] { unrelated, unrelated + "-target" });
            check("Gameplay save identity: unrelated native directory operations retain their original implementation",
                passThrough && Directory.Exists(unrelated) && !Directory.Exists(unrelated + "-target"),
                "compression, metadata rename and recursive helpers remain native operations");
            if (identity != null) File.WriteAllText(marker, new string('f', 32));
            bool invalidRejected = false;
            try { if (move != null) move.Invoke(null, new object[] { temporary, native }); }
            catch (TargetInvocationException e) when (e.InnerException is InvalidDataException) { invalidRejected = true; }
            check("Gameplay save identity: a changed temporary identity is rejected before the target move",
                invalidRejected && Directory.Exists(temporary) && !Directory.Exists(native),
                "the source marker must belong to the pending native resource snapshot");
            if (identity != null) File.WriteAllText(marker, identity);
            Directory.CreateDirectory(Path.GetDirectoryName(native)); File.WriteAllText(native, "occupied");
            bool refused = false;
            try { if (move != null) move.Invoke(null, new object[] { temporary, native }); }
            catch (TargetInvocationException e) when (e.InnerException is IOException || e.InnerException is UnauthorizedAccessException) { refused = true; }
            check("Gameplay save identity: a real native rename failure propagates without copying or removing the prepared source",
                refused && Directory.Exists(temporary) && File.ReadAllText(native) == "occupied",
                "a file occupying the native target must make SaveGame report failure");
            File.Delete(native);
            bool runOriginal = move == null || (bool)move.Invoke(null, new object[] { temporary, native });
            moved = !runOriginal && !Directory.Exists(temporary) && Directory.Exists(native);
            check("Gameplay save identity: the scoped atomic native move preserves the prepared identity",
                moved && identity != null && File.ReadAllText(Path.Combine(native, "IFZ.ModPack.snapshot")) == identity,
                "successful rename skips the original copy-and-swallow helper");
        }
        finally
        {
            GameplayPersistence.NativeSavedPostfix(moved, native);
            GameplayPersistence.NativeSaveTaskPostfix(scope, Task.FromResult(moved));
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = started;
        }
    }

    private static void AtomicNativeReplacement(Action<string, bool, string> check, string root)
    {
        const string id = "atomic-native-replace";
        Save(root, id);
        string native = Path.Combine(root, "Saves", id);
        string sidecar = Path.Combine(root, "IFZ.ModPack", "Saves", id, "gameplay.json");
        string oldData = File.ReadAllText(Path.Combine(native, "data.json"));
        string oldIdentity = File.ReadAllText(Path.Combine(native, "IFZ.ModPack.snapshot"));
        string oldProgress = File.ReadAllText(sidecar);
        foreach (bool blockOld in new[] { false, true })
        {
            Save(root, id);
            oldData = File.ReadAllText(Path.Combine(native, "data.json"));
            oldIdentity = File.ReadAllText(Path.Combine(native, "IFZ.ModPack.snapshot"));
            oldProgress = File.ReadAllText(sidecar);
            object scope; GameplayPersistence.NativeSaveScopedPrefix(out scope);
            bool result = CommitNativeSave(root, id, 37f, false, !blockOld, blockOld);
            GameplayPersistence.NativeSavedPostfix(result, native);
            GameplayPersistence.NativeSaveTaskPostfix(scope, Task.FromResult(result));
            bool oldIntact = File.Exists(Path.Combine(native, "data.json"))
                && File.ReadAllText(Path.Combine(native, "data.json")) == oldData
                && File.ReadAllText(Path.Combine(native, "IFZ.ModPack.snapshot")) == oldIdentity;
            check(blockOld
                    ? "Gameplay native replacement: failure to preserve the old directory leaves the complete previous save intact"
                    : "Gameplay native replacement: failed candidate rename restores the complete old save after native finally cleanup",
                !result && oldIntact && File.ReadAllText(sidecar) == oldProgress
                    && !Directory.Exists(Path.Combine(NativeTempRoot(root), id)),
                "result=" + result + " oldIntact=" + oldIntact + " targetExists=" + Directory.Exists(native)
                    + " candidateExists=" + Directory.Exists(Path.Combine(NativeTempRoot(root), id)));
        }
        Save(root, id);
        oldData = File.ReadAllText(Path.Combine(native, "data.json"));
        oldIdentity = File.ReadAllText(Path.Combine(native, "IFZ.ModPack.snapshot"));
        oldProgress = File.ReadAllText(sidecar);
        object rejectedScope; GameplayPersistence.NativeSaveScopedPrefix(out rejectedScope);
        bool candidateCommitted = CommitNativeSave(root, id, 37f);
        GameplayPersistence.NativeSavedPostfix(false, native);
        GameplayPersistence.NativeSaveTaskPostfix(rejectedScope, Task.FromResult(false));
        check("Gameplay native replacement: a native failure after placement restores the previous snapshot instead of abandoning its backup",
            candidateCommitted && File.ReadAllText(Path.Combine(native, "data.json")) == oldData
                && File.ReadAllText(Path.Combine(native, "IFZ.ModPack.snapshot")) == oldIdentity
                && File.ReadAllText(sidecar) == oldProgress,
            "native initialization may fail after the move but before its saved signal");
        object successScope; GameplayPersistence.NativeSaveScopedPrefix(out successScope);
        bool replaced = CommitNativeSave(root, id, 37f);
        GameplayPersistence.NativeSavedPostfix(replaced, native);
        GameplayPersistence.NativeSaveTaskPostfix(successScope, Task.FromResult(replaced));
        string newIdentity = File.Exists(Path.Combine(native, "IFZ.ModPack.snapshot"))
            ? File.ReadAllText(Path.Combine(native, "IFZ.ModPack.snapshot")) : null;
        check("Gameplay native replacement: success commits the new native snapshot and matching progress before removing its old backup",
            replaced && (float)JObject.Parse(File.ReadAllText(Path.Combine(native, "data.json")))["Resources"][0]["value"] == 37f
                && newIdentity != null && newIdentity != oldIdentity
                && (string)JObject.Parse(File.ReadAllText(sidecar))["NativeSnapshotId"] == newIdentity
                && Directory.GetDirectories(NativeTempRoot(root), ".ifz-previous-*").Length == 0,
            "the subsequent original helper call must not copy a source already committed by the deletion boundary");
        object retainedScope; GameplayPersistence.NativeSaveScopedPrefix(out retainedScope);
        bool retainedCommit = CommitNativeSave(root, id, 49f);
        string retainedId = File.ReadAllText(Path.Combine(native, "IFZ.ModPack.snapshot"));
        string retainedBackup = Path.Combine(NativeTempRoot(root), ".ifz-previous-" + retainedId);
        using (var locked = new FileStream(Path.Combine(retainedBackup, "data.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            GameplayPersistence.NativeSavedPostfix(retainedCommit, native);
            GameplayPersistence.NativeSaveTaskPostfix(retainedScope, Task.FromResult(retainedCommit));
        }
        check("Gameplay native replacement: old-backup cleanup failure retains recovery material without failing the complete new save",
            retainedCommit && Directory.Exists(retainedBackup)
                && (float)JObject.Parse(File.ReadAllText(Path.Combine(native, "data.json")))["Resources"][0]["value"] == 49f
                && (string)JObject.Parse(File.ReadAllText(sidecar))["NativeSnapshotId"] == retainedId,
            "the failed cleanup never removes or invalidates the new native snapshot and its matching progress");
        Directory.Delete(retainedBackup, true);
        object unrelatedScope; GameplayPersistence.NativeSaveScopedPrefix(out unrelatedScope);
        string unrelated = Path.Combine(root, "unrelated-native-cleanup"); Directory.CreateDirectory(unrelated);
        string temporary = Path.Combine(NativeTempRoot(root), "unrelated-delete-scope"); Directory.CreateDirectory(temporary);
        GameplayPersistence.NativeSnapshotPreparedPostfix(temporary);
        MethodInfo delete = typeof(GameplayPersistence).GetMethod("NativeSnapshotDeletePrefix");
        bool runOriginal = delete == null || (bool)delete.Invoke(null, new object[] { unrelated });
        check("Gameplay native replacement: unrelated directory cleanup retains native handling",
            runOriginal && Directory.Exists(unrelated) && Directory.Exists(temporary),
            "only the prepared slot's exact final target can enter replacement handling");
        GameplayPersistence.NativeSavedPostfix(false, native);
        GameplayPersistence.NativeSaveTaskPostfix(unrelatedScope, Task.FromResult(false));
        Directory.Delete(temporary, true);
    }

    private static void SnapshotCaptureFailure(Action<string, bool, string> check, ModPackConfig config, string root)
    {
        bool started = ZenjectExtensions.Installers.GameInitializer.IsGameStarted;
        string owner = NetCoop.CurrentOwner, purseOwner = NetTreasury.CurrentOwner;
        try
        {
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = false;
            GameplayPersistence.Tick();
            GameplayPersistence.ResetSession();
            NetCoop.EnsureWorldId();
            using (var purse = new FunctionalRoomAuditRegressionTests.CapacityPurse())
            {
                NetCoop.Enter("p1");
                purse.Container.Stock[Gameplay.GameResources.ResourceID.res_ammo] = 17f;
                foreach (bool failCoop in new[] { false, true })
                {
                    string kind = failCoop ? "coop" : "gameplay";
                    string id = "capture-failure-" + kind;
                    Save(root, id);
                    string native = Path.Combine(root, "Saves", id);
                    string sidecar = Path.Combine(root, "IFZ.ModPack", "Saves", id);
                    string oldData = File.ReadAllText(Path.Combine(native, "data.json"));
                    string oldIdentity = File.ReadAllText(Path.Combine(native, "IFZ.ModPack.snapshot"));
                    string oldGameplay = File.ReadAllText(Path.Combine(sidecar, "gameplay.json"));
                    string oldCoop = File.ReadAllText(Path.Combine(sidecar, "coop.json"));
                    if (failCoop) purse.Container.FailReads = true;
                    else MinefieldControl.Mines.Add(new Mine { Radius = float.NaN });
                    object scope; GameplayPersistence.NativeSaveScopedPrefix(out scope);
                    bool result = CommitNativeSave(root, id, 37f);
                    GameplayPersistence.NativeSavedPostfix(result, native);
                    GameplayPersistence.NativeSaveTaskPostfix(scope, Task.FromResult(result));
                    check("Gameplay snapshot capture: " + kind + " failure aborts before replacing an existing native checkpoint",
                        !result && File.ReadAllText(Path.Combine(native, "data.json")) == oldData
                            && File.ReadAllText(Path.Combine(native, "IFZ.ModPack.snapshot")) == oldIdentity
                            && File.ReadAllText(Path.Combine(sidecar, "gameplay.json")) == oldGameplay
                            && File.ReadAllText(Path.Combine(sidecar, "coop.json")) == oldCoop
                            && !GameplayPersistence.NativeSaveInProgress,
                        "result=" + result + "; the previous native, gameplay and co-op snapshots must remain one recoverable checkpoint");
                    string freshId = id + "-new";
                    GameplayPersistence.NativeSaveScopedPrefix(out scope);
                    result = CommitNativeSave(root, freshId, 37f);
                    GameplayPersistence.NativeSavedPostfix(result, Path.Combine(root, "Saves", freshId));
                    GameplayPersistence.NativeSaveTaskPostfix(scope, Task.FromResult(result));
                    check("Gameplay snapshot capture: " + kind + " failure cannot create a native-only new slot",
                        !result && !Directory.Exists(Path.Combine(root, "Saves", freshId))
                            && !Directory.Exists(Path.Combine(root, "IFZ.ModPack", "Saves", freshId))
                            && !GameplayPersistence.NativeSaveInProgress,
                        "an incomplete snapshot must fail through the native save result, then release its settlement guard");
                    purse.Container.FailReads = false; MinefieldControl.Mines.Clear();
                    GameplayPersistence.NativeSaveScopedPrefix(out scope);
                    result = CommitNativeSave(root, id, 49f);
                    GameplayPersistence.NativeSavedPostfix(result, native);
                    GameplayPersistence.NativeSaveTaskPostfix(scope, Task.FromResult(result));
                    string identity = File.ReadAllText(Path.Combine(native, "IFZ.ModPack.snapshot"));
                    check("Gameplay snapshot capture: a later complete " + kind + " retry commits all matching sidecars",
                        result && identity != oldIdentity
                            && (string)JObject.Parse(File.ReadAllText(Path.Combine(sidecar, "gameplay.json")))["NativeSnapshotId"] == identity
                            && (string)JObject.Parse(File.ReadAllText(Path.Combine(sidecar, "coop.json")))["NativeSnapshotId"] == identity,
                        "recovery replaces the whole checkpoint after the failing input is corrected");
                }
            }
        }
        finally
        {
            MinefieldControl.Mines.Clear(); NetCoop.ResetSaveState();
            NetCoop.Enter(owner); NetTreasury.Enter(purseOwner);
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = started;
        }
    }

    private static void SidecarWriteFailure(Action<string, bool, string> check, ModPackConfig config, string root)
    {
        bool started = ZenjectExtensions.Installers.GameInitializer.IsGameStarted;
        float unscaledTime = UnityEngine.Time.unscaledTime;
        var popupFields = new Dictionary<FieldInfo, object>();
        foreach (string name in new[] { "_popup", "_settingsType", "_popupShow", "_settingsText", "_settingsAction", "_bindFailures" })
        {
            FieldInfo field = typeof(DecisionPanel).GetField(name, BindingFlags.Static | BindingFlags.NonPublic);
            popupFields[field] = field.GetValue(null);
        }
        var popup = new DecisionRecoveryRegressionTests.Popup();
        try
        {
            DecisionPanel.Reset(); DecisionRecoveryRegressionTests.Bind(popup);
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = false;
            GameplayPersistence.Tick();
            GameplayPersistence.ResetSession();
            ContractBoard.Arm(config.Contracts, 1);
            ContractBoard.OnDay(2, -1f, -1f, -1f, -1, 200f);
            Controllers.Time.TimeController.Day = 2; Controllers.Time.TimeController.GameplayTime = 200f;
            Save(root, "sidecar-failure");
            string directory = Path.Combine(root, "IFZ.ModPack", "Saves", "sidecar-failure");
            string path = Path.Combine(directory, "gameplay.json");
            string pending = File.ReadAllText(path);
            float ammo = 0f;
            ContractBoard.RewardSink = delegate(string resource, float amount) { ammo += amount; return true; };
            ContractBoard.OnDay(5, -1f, -1f, -1f, -1, 500f);
            Controllers.Time.TimeController.Day = 5; Controllers.Time.TimeController.GameplayTime = 500f;
            check("Gameplay save identity: the native overwrite starts after the pending chore was paid",
                ammo == 30f && ContractBoard.Completed == 1 && JObject.Parse(pending)["Contracts"]["Active"].Type == JTokenType.Object,
                "one completed reward must already be present in the native snapshot");
            object scope; GameplayPersistence.NativeSaveScopedPrefix(out scope);
            CommitNativeSave(root, "sidecar-failure", ammo);
            using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Task<bool> completion = Task.Run(delegate
                {
                    GameplayPersistence.NativeSavedPostfix(true, Path.Combine(root, "Saves", "sidecar-failure"));
                    return true;
                });
                GameplayPersistence.NativeSaveTaskPostfix(scope, completion);
                completion.GetAwaiter().GetResult();
            }
            check("Gameplay save identity: a real sidecar replacement failure preserves the previous file",
                File.ReadAllText(path) == pending, "FileShare.Read denies replacement after the native directory was committed");
            check("Gameplay save failure: asynchronous completion never opens a native popup off the main tick",
                popup.Attempts == 0, "the worker only records the failed sidecar commit");
            GameplayPersistence.Tick();
            check("Gameplay save failure: a stopped world's next main tick explains the partial save in the native popup",
                popup.Open && popup.Title != null && popup.Title.Contains("未保存")
                    && popup.Body != null && popup.Body.Contains("重新保存"),
                "the original game may report success, so the mod must visibly report its missing progress");
            ammo = (float)JObject.Parse(File.ReadAllText(Path.Combine(root, "Saves", "sidecar-failure", "data.json")))["Resources"][0]["value"];
            LoadNative("sidecar-failure"); ContractPatches.Tick();
            check("Gameplay save identity: native success with a failed sidecar cannot replay a paid chore",
                ammo == 30f && ContractBoard.Active == null && GameplayPersistence.LastLoadError.Length > 0,
                "native ammo=" + ammo + " loadError=" + GameplayPersistence.LastLoadError);
            popup.ResetPopup(); popup.Attempts = 0;
            Save(root, "retry-success"); GameplayPersistence.Tick();
            check("Gameplay save failure: a later complete save does not repeat an already delivered error",
                popup.Attempts == 0, "success retires the pending failure without showing an invented success popup");

            string legacyId = "legacy-prepare-failure";
            CommitNativeSave(root, legacyId, 17f);
            string legacyDirectory = Path.Combine(root, "IFZ.ModPack", "Saves", legacyId);
            Directory.CreateDirectory(legacyDirectory);
            string legacyPath = Path.Combine(legacyDirectory, "gameplay.json");
            JObject oldLegacy = JObject.Parse(pending); oldLegacy.Remove("NativeSnapshotId");
            File.WriteAllText(legacyPath, oldLegacy.ToString());
            string oldNative = File.ReadAllText(Path.Combine(root, "Saves", legacyId, "data.json"));
            string oldSidecar = File.ReadAllText(legacyPath);
            GameplayPersistence.NativeSaveScopedPrefix(out scope);
            bool committed = CommitNativeSave(root, legacyId, 30f, true);
            GameplayPersistence.NativeSavedPostfix(committed, Path.Combine(root, "Saves", legacyId));
            GameplayPersistence.NativeSaveTaskPostfix(scope, Task.FromResult(committed));
            check("Gameplay save identity: legacy upgrade identity failure aborts before replacing native or sidecar data",
                !committed && File.ReadAllText(legacyPath) == oldSidecar
                    && File.ReadAllText(Path.Combine(root, "Saves", legacyId, "data.json")) == oldNative,
                "a directory at the temporary marker path must make SaveGame report failure before its target move");

            // Legacy files predate the identity marker. Their other history survives migration.
            JObject legacy = JObject.Parse(pending); legacy.Remove("NativeSnapshotId");
            legacy["Security"] = new JObject { ["Rating"] = 0.4f, ["LairsCleared"] = 4, ["LastDecayDay"] = 5 };
            File.WriteAllText(path, legacy.ToString()); CommitNativeSave(root, "sidecar-failure", 30f);
            bool loaded = GameplayPersistence.Load(directory, new object[0], 500f, 5, config);
            check("Gameplay save identity: legacy migration keeps history while retiring an unbound payable chore",
                loaded && ContractBoard.Active == null && ContractBoard.Issued == 1
                    && SecurityControl.LairsCleared == 4 && Math.Abs(SecurityControl.Security - 0.4f) < 0.001f,
                "an old active reward has no native generation proof and cannot be replayed");
            Save(root, "notice-retry"); popup.ResetPopup(); popup.Fail = true; popup.Attempts = 0;
            UnityEngine.Time.unscaledTime = 100f;
            using (var locked = new FileStream(Path.Combine(root, "IFZ.ModPack", "Saves", "notice-retry", "gameplay.json"),
                FileMode.Open, FileAccess.Read, FileShare.None)) Save(root, "notice-retry");
            GameplayPersistence.Tick(); int firstAttempts = popup.Attempts;
            UnityEngine.Time.unscaledTime = 101f; GameplayPersistence.Tick();
            check("Gameplay save failure: an unavailable native warning does not retry every frame",
                firstAttempts == 1 && popup.Attempts == 1, "the pending warning waits between native popup attempts");
            popup.Fail = false; UnityEngine.Time.unscaledTime = 105f; GameplayPersistence.Tick();
            check("Gameplay save failure: a temporarily unavailable native popup receives the retained warning after recovery",
                popup.Open && popup.Attempts == 2 && popup.Title.Contains("未保存"),
                "a failed native bind cannot consume the only visible save-failure notification");
            popup.ResetPopup(); popup.Fail = true; popup.Attempts = 0; UnityEngine.Time.unscaledTime = 200f;
            using (var locked = new FileStream(Path.Combine(root, "IFZ.ModPack", "Saves", "notice-retry", "gameplay.json"),
                FileMode.Open, FileAccess.Read, FileShare.None)) Save(root, "notice-retry");
            GameplayPersistence.Tick();
            UnityEngine.Time.unscaledTime = 201f; Save(root, "notice-retry");
            popup.Fail = false; UnityEngine.Time.unscaledTime = 205f; GameplayPersistence.Tick();
            check("Gameplay save failure: complete recovery retires an undelivered warning before its next retry",
                popup.Attempts == 1 && !popup.Open, "a later complete save clears the failed attempt's pending notification");
            popup.Fail = true; popup.Attempts = 0; UnityEngine.Time.unscaledTime = 300f;
            using (var locked = new FileStream(Path.Combine(root, "IFZ.ModPack", "Saves", "notice-retry", "gameplay.json"),
                FileMode.Open, FileAccess.Read, FileShare.None)) Save(root, "notice-retry");
            foreach (float time in new[] { 300f, 305f, 310f, 315f, 320f })
            { UnityEngine.Time.unscaledTime = time; GameplayPersistence.Tick(); }
            check("Gameplay save failure: a persistently unavailable popup has a bounded retry count",
                popup.Attempts == 3, "after three spaced attempts the existing native notice line remains the fallback");
            Save(root, "dispose-error");
            popup.ResetPopup(); popup.Attempts = 0;
            using (var locked = new FileStream(Path.Combine(root, "IFZ.ModPack", "Saves", "dispose-error", "gameplay.json"),
                FileMode.Open, FileAccess.Read, FileShare.None)) Save(root, "dispose-error");
            GameplayPersistence.RemoveAll(); GameplayPersistence.Tick();
            check("Gameplay save failure: disposing persistence discards an undelivered prior-world warning",
                popup.Attempts == 0, "removing the module cannot leak an old save failure into another session");
        }
        finally
        {
            DecisionPanel.Reset();
            foreach (var field in popupFields) field.Key.SetValue(null, field.Value);
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = started;
            UnityEngine.Time.unscaledTime = unscaledTime;
        }
    }
}
