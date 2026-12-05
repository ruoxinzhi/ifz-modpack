using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using IFZ.ModPack;

// Native entry-point signatures and pending autosave state from the checked game corpus.
public sealed class AutoSaveController
{
    private bool _needToSave = true;
    public bool NeedsSave { get { return _needToSave; } }
    public void TryRunAutoSave(bool stopGameplay, bool checkIfCanLimitAutoSaves) { }
}

namespace UI.EscMenu
{
    public sealed class SaveWindow
    {
        private Task OnSaveBtnClicked() { return Task.CompletedTask; }
    }
}

namespace Controllers.Time
{
    public sealed class MigrationConvoyController
    {
        public bool PopupPaused, TimeBlocked, KeyboardBlocked;
        public void ShowStartMigrationPopup(object structure)
        { PopupPaused = TimeBlocked = KeyboardBlocked = true; }
    }
}

internal static class GuestSaveAuthorityRegressionTests
{
    private const BindingFlags Private = BindingFlags.Static | BindingFlags.NonPublic;

    private static bool Admission(bool automatic, out object scope, out Task<bool> result)
    {
        MethodInfo guard = typeof(GameplayPersistence).GetMethod("NativeSaveAdmissionPrefix");
        if (guard == null)
        {
            GameplayPersistence.NativeSaveScopedPrefix(out scope);
            result = null;
            return true;
        }
        object[] args = { automatic, null, null };
        bool run = (bool)guard.Invoke(null, args);
        scope = args[1]; result = args[2] as Task<bool>;
        return run;
    }

    public static void Run(Action<string, bool, string> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "ifz-guest-save-authority-" + Guid.NewGuid().ToString("N"));
        string oldRoot = UnityEngine.Application.persistentDataPath;
        bool oldStarted = ZenjectExtensions.Installers.GameInitializer.IsGameStarted;
        FieldInfo configField = typeof(GameplayPersistence).GetField("_config", Private);
        var oldConfig = configField.GetValue(null) as ModPackConfig;
        var networkFields = new Dictionary<FieldInfo, object>();
        foreach (string name in new[] { "_hosting", "_session", "_guestRecovery", "_guestReadySent" })
        {
            FieldInfo field = typeof(NetPatches).GetField(name, Private);
            networkFields.Add(field, field.GetValue(null));
        }
        var popupFields = new Dictionary<FieldInfo, object>();
        foreach (string name in new[] { "_popup", "_settingsType", "_popupShow", "_settingsText", "_settingsAction", "_bindFailures" })
        {
            FieldInfo field = typeof(DecisionPanel).GetField(name, Private);
            popupFields.Add(field, field.GetValue(null));
        }
        var popup = new DecisionRecoveryRegressionTests.Popup();
        var guest = new NetSession(NetRole.Client, ModPackInfo.Version);
        var config = new ModPackConfig { Enabled = true };
        try
        {
            UnityEngine.Application.persistentDataPath = root;
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = false;
            typeof(NetSession).GetField("_phase", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(guest, NetPhase.Active);
            typeof(NetPatches).GetField("_hosting", Private).SetValue(null, false);
            typeof(NetPatches).GetField("_session", Private).SetValue(null, guest);
            typeof(NetPatches).GetField("_guestRecovery", Private).SetValue(null, false);
            typeof(NetPatches).GetField("_guestReadySent", Private).SetValue(null, true);
            GameplayPersistence.Apply(config);
            DecisionPanel.Reset(); DecisionRecoveryRegressionTests.Bind(popup);
            string native = Path.Combine(root, "Saves", "same-city-autoSave_day");
            string sidecar = Path.Combine(root, "IFZ.ModPack", "Saves", "same-city-autoSave_day");
            Directory.CreateDirectory(native); Directory.CreateDirectory(sidecar);
            string nativePath = Path.Combine(native, "data.json");
            string coopPath = Path.Combine(sidecar, "coop.json");
            string gameplayPath = Path.Combine(sidecar, "gameplay.json");
            File.WriteAllText(nativePath, "original local native world");
            File.WriteAllText(coopPath, "original local colony and purse");
            File.WriteAllText(gameplayPath, "original local progression");
            foreach (bool recovering in new[] { false, true })
            {
                typeof(NetPatches).GetField("_session", Private).SetValue(null, recovering ? null : guest);
                typeof(NetPatches).GetField("_guestRecovery", Private).SetValue(null, recovering);
                object scope; Task<bool> result;
                bool run = Admission(true, out scope, out result);
                if (run)
                {
                    // Native autosave uses this fixed city/day slot without player ownership.
                    File.WriteAllText(nativePath, "guest shadow world");
                    result = Task.FromResult(true);
                }
                GameplayPersistence.NativeSaveTaskPostfix(scope, result);
                check("Guest save authority: " + (recovering ? "recovering" : "connected")
                        + " guests cannot overwrite their earlier local city save",
                    !run && result != null && result.IsCompleted && !result.Result
                        && File.ReadAllText(nativePath) == "original local native world"
                        && File.ReadAllText(coopPath) == "original local colony and purse"
                        && File.ReadAllText(gameplayPath) == "original local progression"
                        && !GameplayPersistence.NativeSaveInProgress,
                    "native data and both sidecars stay intact; no successful guest save is invented");
                File.WriteAllText(nativePath, "original local native world");
            }

            MethodInfo auto = typeof(GameplayPersistence).GetMethod("NativeAutoSavePrefix");
            var autosave = new AutoSaveController();
            bool autoRuns = auto == null || (bool)auto.Invoke(null, new object[] { autosave });
            check("Guest save authority: scheduled autosave is consumed before native pause and disk work",
                !autoRuns && !autosave.NeedsSave && popup.Attempts == 0,
                "guests neither repeat the pending save every frame nor receive daily save-failure popups");

            MethodInfo manual = typeof(GameplayPersistence).GetMethod("NativeManualSavePrefix");
            object[] manualArgs = { null };
            bool manualRuns = manual == null || (bool)manual.Invoke(null, manualArgs);
            Task manualResult = manualArgs[0] as Task;
            check("Guest save authority: manual native save explains host ownership before showing a saving spinner",
                !manualRuns && manualResult != null && manualResult.IsCompleted
                    && popup.Open && popup.Body != null && popup.Body.Contains("房主")
                    && File.ReadAllText(nativePath) == "original local native world",
                "the original native message tells the guest who saves this room");

            MethodInfo migration = typeof(GameplayPersistence).GetMethod("NativeMigrationPrefix");
            foreach (bool recovering in new[] { false, true })
            {
                typeof(NetPatches).GetField("_session", Private).SetValue(null, recovering ? null : guest);
                typeof(NetPatches).GetField("_guestRecovery", Private).SetValue(null, recovering);
                popup.ResetPopup();
                var convoy = new Controllers.Time.MigrationConvoyController();
                bool migrationRuns = migration == null || (bool)migration.Invoke(null, null);
                if (migrationRuns) convoy.ShowStartMigrationPopup(new object());
                check("Guest save authority: " + (recovering ? "recovering" : "connected")
                        + " guests cannot enter migration's native save wait",
                    !migrationRuns && !convoy.PopupPaused && !convoy.TimeBlocked && !convoy.KeyboardBlocked
                        && popup.Open && popup.Body != null && popup.Body.Contains("房主")
                        && popup.Body.Contains("迁徙"),
                    "reject before the native popup locks time and keyboard while waiting for a suppressed autosave");
            }

            foreach (bool host in new[] { false, true })
            {
                typeof(NetPatches).GetField("_session", Private).SetValue(null, null);
                typeof(NetPatches).GetField("_guestRecovery", Private).SetValue(null, false);
                typeof(NetPatches).GetField("_guestReadySent", Private).SetValue(null, false);
                typeof(NetPatches).GetField("_hosting", Private).SetValue(null, host);
                object scope; Task<bool> result;
                bool run = Admission(false, out scope, out result);
                GameplayPersistence.NativeSaveTaskPostfix(scope, Task.FromResult(false));
                autosave = new AutoSaveController();
                autoRuns = auto == null || (bool)auto.Invoke(null, new object[] { autosave });
                manualArgs = new object[] { null };
                manualRuns = manual == null || (bool)manual.Invoke(null, manualArgs);
                bool migrationRuns = migration == null || (bool)migration.Invoke(null, null);
                check("Guest save authority: " + (host ? "host" : "single-player") + " native saving remains available",
                    run && result == null && autoRuns && autosave.NeedsSave && manualRuns && manualArgs[0] == null
                        && migrationRuns,
                    "authority keeps manual saving, automatic saving and native migration behavior");
            }
        }
        finally
        {
            GameplayPersistence.RemoveAll();
            foreach (var entry in networkFields) entry.Key.SetValue(null, entry.Value);
            DecisionPanel.Reset();
            foreach (var entry in popupFields) entry.Key.SetValue(null, entry.Value);
            UnityEngine.Application.persistentDataPath = oldRoot;
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = oldStarted;
            if (oldConfig != null) GameplayPersistence.Apply(oldConfig);
            guest.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
