using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using IFZ.ModPack;
using Newtonsoft.Json.Linq;

internal static class GameplayLedgerPersistenceRegressionTests
{
    private static void Save(string root, string id)
    {
        GameplayPersistence.NativeSavePrefix();
        GameplayPersistence.NativeSavedPostfix(true, Path.Combine(root, "Saves", id));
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
}
