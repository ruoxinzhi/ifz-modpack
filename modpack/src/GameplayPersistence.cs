using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Newtonsoft.Json;

namespace IFZ.ModPack
{
    [Serializable]
    public sealed class GameplayProgress
    {
        public int Schema = 1;
        public string NativeSnapshotId;
        public InfectionProgress Infection;
        public VeteranProgress Veterancy;
        public SpecializationProgress Specialization;
        public FactionProgress Faction;
        public Dictionary<string, FactionProgress> FactionColonies;
        public CombatProgress Combat;
        public MinefieldProgress Minefield;
        public DecoyProgress Decoy;
        public List<SquadDeploymentProgress> Deployments;
        public SecurityProgress Security;
        public ContractProgress Contracts;
    }

    [Serializable]
    public sealed class SecurityProgress
    {
        public float Rating;
        public int LairsCleared, Breaches, RaidsCalledOff, LastDecayDay = -1;
    }

    [Serializable]
    public sealed class ContractProgress
    {
        public int LastDay = -1, NextIssueDay, Issued, Completed, Failed;
        public ContractProgressEntry Active;
    }

    [Serializable]
    public sealed class ContractProgressEntry
    {
        public int Kind, IssuedDay, DueDay;
        public float Target, Baseline, Progress, RewardAmount;
        public string RewardResource;
    }

    [Serializable]
    public sealed class MinefieldProgress
    {
        public int Placed, Detonations, Kills;
        public List<MinefieldProgressEntry> Mines = new List<MinefieldProgressEntry>();
    }

    [Serializable]
    public sealed class MinefieldProgressEntry
    {
        public float X, Y, Z, Radius, Damage, ArmRemaining;
    }

    [Serializable]
    public sealed class DecoyProgress
    {
        public bool Active;
        public string Owner, SquadId;
        public string[] MemberIds = new string[0];
        public float X, Y, Z, HoursLeft, PaidHoursLeft, AmmoPerHour, CooldownHours, HourSeconds;
        public int Redirects;
    }

    [Serializable]
    public sealed class SquadDeploymentProgress
    {
        public string Owner, SquadId;
        public string[] MemberIds = new string[0];
        public byte Action;
        public float X, Y, Z, Elapsed, Timeout;
    }

    [Serializable]
    public sealed class InfectionProgress
    {
        public int Infected, Deaths, Cured, Doses;
        public float HourAccum;
        public List<InfectionProgressEntry> Cases = new List<InfectionProgressEntry>();
    }

    [Serializable]
    public sealed class InfectionProgressEntry
    {
        public string Id;
        public float Severity, IncubationRemaining, DrugCheckRemaining;
    }

    [Serializable]
    public sealed class VeteranProgress
    {
        public int TotalKills, Promotions, ShellShocks;
        public List<VeteranProgressEntry> People = new List<VeteranProgressEntry>();
    }

    [Serializable]
    public sealed class VeteranProgressEntry
    {
        public string Id;
        public int Kills, Rank;
        public float Stress, ShellShockRemaining;
    }

    [Serializable]
    public sealed class SpecializationProgress
    {
        public int Specialisations;
        public List<SpecializationProgressEntry> People = new List<SpecializationProgressEntry>();
    }

    [Serializable]
    public sealed class SpecializationProgressEntry
    {
        public string Id;
        public int RangedKills, MeleeKills, Hits, Role;
    }

    [Serializable]
    public sealed class CombatProgress
    {
        public List<CombatProgressEntry> People = new List<CombatProgressEntry>();
    }

    [Serializable]
    public sealed class CombatProgressEntry
    {
        public string Id;
        public List<float> WoundDps = new List<float>();
        public List<float> WoundRemaining = new List<float>();
        public int Stagger;
        public int MagazineShots;
        public float ReloadRemaining;
        public float LastStandRemaining;
    }

    [Serializable]
    public sealed class FactionProgress
    {
        public int LastDay = -1, LastDemandDay = -1, DemandFaction, DemandExpiresOnDay = -1;
        public int Conceded, Refused, Suppressed, StrikeDays;
        public List<FactionProgressEntry> Factions = new List<FactionProgressEntry>();
    }

    [Serializable]
    public sealed class FactionProgressEntry
    {
        public int Faction, ComplianceUntilDay;
        public float Loyalty;
    }

    /// <summary>Freeze mod progress at the native save boundary and commit only after native success.</summary>
    public static class GameplayPersistence
    {
        private const string HarmonyId = "ifz.modpack.gameplay.persistence";
        private const string FileName = "gameplay.json";
        private const string NativeSnapshotFileName = "IFZ.ModPack.snapshot";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static readonly AsyncLocal<PendingSave> CurrentSave = new AsyncLocal<PendingSave>();
        private static readonly AsyncLocal<WorkLoadScope> CurrentWorkLoad = new AsyncLocal<WorkLoadScope>();
        private static readonly object SaveGuardLock = new object();
        private static readonly HashSet<PendingSave> InFlightSaves = new HashSet<PendingSave>();
        private static ModPackConfig _config;
        private static string _savesRoot, _nativeRoot, _loadingDirectory;
        private static string _lastLoadError = "";
        private static SaveFailureNotice _pendingSaveError;
        private static bool _wasGameStarted, _observedWorldBoundary;
        private static FieldInfo _gameStartedField;
        private static int _generation;
        private static int _workLoadGeneration;
        public static bool NativeWorkRestoreBound { get; private set; }
        internal static bool RestoringNativeWorkforce
        {
            get
            {
                WorkLoadScope scope = CurrentWorkLoad.Value;
                return _config != null && _config.Enabled && scope != null
                    && scope.Generation == Volatile.Read(ref _workLoadGeneration);
            }
        }

        private sealed class WorkLoadScope
        {
            public WorkLoadScope Previous;
            public int Generation;
        }

        private sealed class PendingSave
        {
            public GameplayProgress Progress;
            public string CoopSnapshot;
            public bool ClearCoopSnapshot;
            public string SavesRoot, NativeRoot, TempRoot, PreparedDirectory, NativeSnapshotId;
            public string PreviousDirectory, CommittedDirectory;
            public int Generation, Consumed, Finished;
            public Action CompleteSaveNotice;
            public Exception CaptureError;
        }

        private sealed class SaveScope
        {
            public PendingSave Previous, Pending;
        }

        private sealed class SaveFailureNotice
        {
            public string Message;
            public int Attempts;
            public float RetryAt;
            public bool InFlight;
        }

        public static string LastLoadError { get { return _lastLoadError; } }
        internal static bool HasUnsavedWarning { get { return Volatile.Read(ref _pendingSaveError) != null; } }

        internal static void ShowUnsavedWarning()
        {
            ShowUnsavedWarning(Volatile.Read(ref _pendingSaveError));
        }

        private static void ShowUnsavedWarning(SaveFailureNotice notice)
        {
            if (notice == null || notice.InFlight
                || !ReferenceEquals(Volatile.Read(ref _pendingSaveError), notice)) return;
            notice.InFlight = true;
            Action release = delegate
            {
                if (!ReferenceEquals(Volatile.Read(ref _pendingSaveError), notice)) return;
                notice.InFlight = false;
                notice.RetryAt = UnityEngine.Time.unscaledTime + 5f;
            };
            if (DecisionPanel.ShowMessage(notice.Message, "模组进度未保存", "知道了",
                delegate { Interlocked.CompareExchange(ref _pendingSaveError, null, notice); }, release, null,
                delegate { return ReferenceEquals(Volatile.Read(ref _pendingSaveError), notice); })) return;
            release();
            NetPatches.PushNotice("模组进度未完整保存。请打开消息页查看未保存警告。", 8f);
        }
        internal static bool NativeSaveInProgress
        {
            get { lock (SaveGuardLock) return InFlightSaves.Count != 0; }
        }
        internal static bool NativeLoadInProgress
        {
            get { return ReadBool(SaveHandlerType(), "LoadingData"); }
        }

        public static int Apply(ModPackConfig config)
        {
            RemoveHooks();
            NativeWorkRestoreBound = false;
            _config = config;
            if (config == null || !config.Enabled) { RemoveAll(); return 0; }
            CacheRoots();
            Type initializer = ReflectionUtil.FindType("ZenjectExtensions.Installers.GameInitializer");
            _gameStartedField = initializer == null ? null
                : initializer.GetField("IsGameStarted", BindingFlags.Public | BindingFlags.Static);
            int applied = 0;
            Type handler = SaveHandlerType();
            if (handler != null)
            {
                applied += Patch(handler.GetMethod("SaveGame", BindingFlags.Public | BindingFlags.Static),
                    "NativeSaveAdmissionPrefix", "NativeSaveTaskPostfix", "NativeSaveFinalizer");
                applied += Patch(handler.GetMethod("Init", BindingFlags.Public | BindingFlags.Static),
                    null, "NativeInitPostfix");
                applied += Patch(handler.GetMethod("MarkLoadingSaveAsFinished", BindingFlags.Public | BindingFlags.Static),
                    null, "NativeLoadedPostfix");
                applied += Patch(handler.GetMethod("SerializeSaveInfoByDirPath", BindingFlags.Public | BindingFlags.Static),
                    null, "NativeSnapshotPreparedPostfix");
            }
            Type directoryHelper = ReflectionUtil.FindType("DirectoryHelper");
            if (directoryHelper != null)
            {
                applied += Patch(directoryHelper.GetMethod("MoveDirectory", BindingFlags.Public | BindingFlags.Static),
                    "NativeSnapshotMovePrefix", null);
                applied += Patch(directoryHelper.GetMethod("DeleteDirectory", BindingFlags.Public | BindingFlags.Static),
                    "NativeSnapshotDeletePrefix", null);
            }
            Type autosave = ReflectionUtil.FindType("AutoSaveController");
            if (autosave != null) applied += Patch(autosave.GetMethod("TryRunAutoSave", BindingFlags.Instance | BindingFlags.Public),
                "NativeAutoSavePrefix", null);
            Type saveWindow = ReflectionUtil.FindType("UI.EscMenu.SaveWindow");
            if (saveWindow != null) applied += Patch(saveWindow.GetMethod("OnSaveBtnClicked", BindingFlags.Instance | BindingFlags.NonPublic),
                "NativeManualSavePrefix", null);
            Type migration = ReflectionUtil.FindType("Controllers.Time.MigrationConvoyController");
            if (migration != null) applied += Patch(migration.GetMethod("ShowStartMigrationPopup", BindingFlags.Instance | BindingFlags.Public),
                "NativeMigrationPrefix", null);
            Type saved = ReflectionUtil.FindType("Serialization.OnSavedSignal");
            if (saved != null)
            {
                foreach (ConstructorInfo constructor in saved.GetConstructors())
                {
                    bool result = false, target = false;
                    foreach (ParameterInfo parameter in constructor.GetParameters())
                    {
                        if (parameter.Name == "result" && parameter.ParameterType == typeof(bool)) result = true;
                        if (parameter.Name == "targetSaveFolderPath" && parameter.ParameterType == typeof(string)) target = true;
                    }
                    if (result && target) applied += Patch(constructor, null, "NativeSavedPostfix");
                }
            }
            if (applied < 10) ModPackLog.Warn("gameplay persistence: native save hooks incomplete (" + applied + "/10)");
            Type serializer = ReflectionUtil.FindType("Serialization.SaveLoaders.WorkSerializer");
            const BindingFlags instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            MethodInfo load = serializer == null ? null : serializer.GetMethod("Load", instance, null, Type.EmptyTypes, null);
            MethodInfo prepare = serializer == null ? null : serializer.GetMethod("GetWorkBase", instance);
            PropertyInfo capacity = prepare == null ? null : prepare.ReturnType.GetProperty("MaxWorkers", instance);
            Type workers = ReflectionUtil.FindType("Gameplay.Units.Workers.WorkSystem.WorkController");
            MethodInfo automatic = workers == null ? null : workers.GetMethod("AssignWorker", instance);
            if (load != null && load.ReturnType == typeof(Task) && prepare != null && prepare.GetParameters().Length == 1
                && serializer.GetField("_gameCustomize", instance) != null
                && capacity != null && capacity.PropertyType == typeof(int) && capacity.CanWrite
                && automatic != null && automatic.ReturnType == typeof(void) && automatic.GetParameters().Length == 1)
            {
                applied += Patch(load, "NativeWorkLoadPrefix", "NativeWorkLoadPostfix", "NativeWorkLoadFinalizer");
                applied += Patch(prepare, null, "NativeWorkPreparedPostfix");
                applied += Patch(automatic, "NativeAutomaticAssignmentPrefix", null);
                NativeWorkRestoreBound = true;
            }
            else ModPackLog.Warn("gameplay persistence: native workforce restore hooks incomplete");
            return applied;
        }

        public static void NativeWorkLoadPrefix(out object __state)
        {
            __state = null;
            if (_config == null || !_config.Enabled) return;
            var scope = new WorkLoadScope { Previous = CurrentWorkLoad.Value, Generation = Volatile.Read(ref _workLoadGeneration) };
            CurrentWorkLoad.Value = scope;
            __state = scope;
        }

        public static void NativeWorkLoadPostfix(object __state)
        {
            // The native async body keeps its captured scope; only its caller is restored here.
            WorkLoadScope scope = __state as WorkLoadScope;
            if (scope != null) CurrentWorkLoad.Value = scope.Previous;
        }

        public static Exception NativeWorkLoadFinalizer(Exception __exception, object __state)
        {
            NativeWorkLoadPostfix(__state);
            return __exception;
        }

        public static bool NativeAutomaticAssignmentPrefix() { return !RestoringNativeWorkforce; }

        public static void NativeWorkPreparedPostfix(object __instance, object __0, object __result)
        {
            if (!RestoringNativeWorkforce || __result == null) return;
            object mode = GameBridge.Member(GameBridge.Member(__instance, "_gameCustomize"), "WorkManagement");
            if (!(mode is int)) throw new InvalidOperationException("Native work management binding unavailable during restore");
            if ((int)mode != 1) return;
            object saved = GameBridge.Member(__0, "MaxWorkers");
            if (!(saved is int) || (int)saved < 0) throw new InvalidDataException("Invalid saved native worker capacity");
            PropertyInfo capacity = __result.GetType().GetProperty("MaxWorkers", BindingFlags.Instance | BindingFlags.Public);
            if (capacity == null || capacity.PropertyType != typeof(int) || !capacity.CanWrite)
                throw new InvalidOperationException("Native worker capacity setter unavailable during restore");
            // Keep the native setter's notifications while the loader still owns assignment.
            capacity.SetValue(__result, saved, null);
        }

        private static int Patch(MethodBase target, string prefix, string postfix, string finalizer = null)
        {
            if (target == null) return 0;
            Harmony.Patch(target, prefix == null ? null : new HarmonyMethod(typeof(GameplayPersistence).GetMethod(prefix)),
                postfix == null ? null : new HarmonyMethod(typeof(GameplayPersistence).GetMethod(postfix)), null,
                finalizer == null ? null : new HarmonyMethod(typeof(GameplayPersistence).GetMethod(finalizer)));
            return 1;
        }

        private static void CacheRoots()
        {
            string persistent = UnityEngine.Application.persistentDataPath;
            _savesRoot = Path.GetFullPath(Path.Combine(persistent, "IFZ.ModPack", "Saves"));
            _nativeRoot = Path.GetFullPath(Path.Combine(persistent, "Saves"));
        }

        public static void NativeSavePrefix()
        {
            // A save may be the first callback after installing into an already loaded
            // world. Restore its sidecars before freezing the matching native snapshot.
            Tick();
            PendingSave pending = null;
            if (_config != null && _config.Enabled)
            {
                pending = new PendingSave { Generation = Volatile.Read(ref _generation), NativeSnapshotId = Guid.NewGuid().ToString("N") };
                try
                {
                    CacheRoots();
                    pending.SavesRoot = _savesRoot; pending.NativeRoot = _nativeRoot;
                    string temporary = ReadStatic(SaveHandlerType(), "SavesTempPath") as string;
                    if (string.IsNullOrWhiteSpace(temporary)) throw new InvalidDataException("Native temporary save root is unavailable");
                    pending.TempRoot = Path.GetFullPath(temporary).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    pending.CompleteSaveNotice = NetPatches.BeginHostSaveNotice();
                    lock (SaveGuardLock) InFlightSaves.Add(pending);
                }
                catch (Exception e)
                {
                    pending.CaptureError = e;
                    ModPackLog.Warn("save roots could not be resolved: " + e.Message);
                }
                try
                {
                    float now = GameBridge.Now;
                    var progress = new GameplayProgress
                    {
                        Infection = InfectionControl.Capture(now), Veterancy = VeterancyControl.Capture(now),
                        Specialization = SpecControl.Capture(), Combat = CombatPatches.Capture(now),
                        Faction = FactionControl.CaptureFor(GameplayColonies.HostOwner),
                        FactionColonies = FactionControl.CaptureAll(),
                        Minefield = MinefieldControl.Capture(now),
                        Decoy = DecoyControl.Capture(now),
                        Deployments = GameplayPresentation.CaptureDeployments(),
                        Security = SecurityPatches.Capture(), Contracts = ContractBoard.Capture()
                    };
                    Validate(progress);
                    if (pending != null) pending.Progress = progress;
                }
                catch (Exception e)
                {
                    if (pending.CaptureError == null) pending.CaptureError = e;
                    ModPackLog.Warn("gameplay progress snapshot failed: " + e.Message);
                }
                try
                {
                    if (pending != null && NetPatches.WorldAuthority)
                    {
                        if (NetPatches.Hosting || NetCoop.HasSaveState)
                            pending.CoopSnapshot = NetCoop.CaptureSaveSnapshot();
                        else pending.ClearCoopSnapshot = true;
                    }
                }
                catch (Exception e)
                {
                    if (pending.CaptureError == null) pending.CaptureError = e;
                    ModPackLog.Warn("co-op snapshot failed: " + e.Message);
                }
            }
            CurrentSave.Value = pending;
        }

        public static void NativeSaveScopedPrefix(out object __state)
        {
            var scope = new SaveScope { Previous = CurrentSave.Value };
            __state = scope;
            NativeSavePrefix();
            scope.Pending = CurrentSave.Value;
        }

        private static bool GuestSaveBlocked()
        {
            return _config != null && _config.Enabled && !NetPatches.WorldAuthority;
        }

        private static void ExplainGuestSave()
        {
            const string message = "本房间的地图、基地和联机进度由房主统一保存。请让房主保存后再离开；客机不会写入或覆盖本地存档。";
            if (!DecisionPanel.ShowMessage(message, "联机存档", "知道了", null))
                NetPatches.PushNotice(message, 8f);
        }

        public static bool NativeSaveAdmissionPrefix(bool autoSave, out object __state, ref Task<bool> __result)
        {
            if (!GuestSaveBlocked())
            {
                NativeSaveScopedPrefix(out __state);
                return true;
            }
            // Even a disconnected guest owns only a shadow world. Never overwrite a
            // local authoritative city slot, and do not start a native save scope.
            __state = new SaveScope { Previous = CurrentSave.Value };
            __result = Task.FromResult(false);
            if (!autoSave) ExplainGuestSave();
            return false;
        }

        public static bool NativeAutoSavePrefix(object __instance)
        {
            if (!GuestSaveBlocked()) return true;
            FieldInfo pending = __instance == null ? null : __instance.GetType().GetField("_needToSave",
                BindingFlags.Instance | BindingFlags.NonPublic);
            if (pending != null) pending.SetValue(__instance, false);
            return false;
        }

        public static bool NativeManualSavePrefix(ref Task __result)
        {
            if (!GuestSaveBlocked()) return true;
            ExplainGuestSave();
            __result = Task.CompletedTask;
            return false;
        }

        public static bool NativeMigrationPrefix()
        {
            if (!GuestSaveBlocked()) return true;
            const string message = "迁徙会切换地图并先保存当前世界，客机不能单独执行。请先与房主商量，由房主保存并安排后续游戏。";
            if (!DecisionPanel.ShowMessage(message, "联机迁徙", "知道了", null))
                NetPatches.PushNotice(message, 8f);
            return false;
        }

        public static void NativeSaveScopedPostfix(object __state)
        {
            // SaveGame returns its Task before the first incomplete await finishes. Its
            // ExecutionContext retains the snapshot while the caller regains its prior scope.
            SaveScope scope = __state as SaveScope;
            CurrentSave.Value = scope == null ? __state as PendingSave : scope.Previous;
        }

        public static void NativeSaveTaskPostfix(object __state, Task<bool> __result)
        {
            SaveScope scope = __state as SaveScope;
            PendingSave pending = scope == null ? CurrentSave.Value : scope.Pending;
            NativeSaveScopedPostfix(__state);
            if (pending == null) return;
            if (__result == null) { CompleteSave(pending); return; }
            // SaveGame can fault before constructing OnSavedSignal (for example during
            // native cleanup). Observe completion without replacing or consuming its Task.
            try
            {
                __result.ContinueWith(delegate(Task<bool> task) { CompleteSave(pending); }, CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            catch { CompleteSave(pending); throw; }
        }

        public static Exception NativeSaveFinalizer(object __state, Exception __exception)
        {
            if (__exception != null)
            {
                SaveScope scope = __state as SaveScope;
                PendingSave pending = scope == null ? CurrentSave.Value : scope.Pending;
                NativeSaveScopedPostfix(__state);
                CompleteSave(pending);
            }
            return __exception;
        }

        private static void CompleteSave(PendingSave pending)
        {
            if (pending == null || Interlocked.Exchange(ref pending.Finished, 1) != 0) return;
            bool current = pending.Generation == Volatile.Read(ref _generation);
            lock (SaveGuardLock) InFlightSaves.Remove(pending);
            if (current && pending.CompleteSaveNotice != null) pending.CompleteSaveNotice();
        }

        public static void NativeSnapshotPreparedPostfix(string dirPath)
        {
            PendingSave pending = CurrentSave.Value;
            if (pending == null) return; // Save-info renames outside SaveGame retain native behavior.
            // SaveGame catches this before deleting the previous native checkpoint.
            if (pending.CaptureError != null)
                throw new InvalidDataException("The mod snapshot could not be captured; the previous save was preserved",
                    pending.CaptureError);
            string temporary = Path.GetFullPath(dirPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (pending.Generation != Volatile.Read(ref _generation) || pending.TempRoot == null
                || !string.Equals(Path.GetDirectoryName(temporary), pending.TempRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Native save preparation is outside its temporary save root");
            // This callback runs inside SaveGame's try, before it deletes the old target.
            // Let I/O failures reach its catch so legacy native/sidecar pairs stay untouched.
            File.WriteAllText(Path.Combine(temporary, NativeSnapshotFileName), pending.NativeSnapshotId, new UTF8Encoding(false));
            pending.PreparedDirectory = temporary;
        }

        public static bool NativeSnapshotDeletePrefix(string targetDir)
        {
            PendingSave pending = CurrentSave.Value;
            string target;
            if (!NativeSnapshotTarget(pending, targetDir, out target)) return true;
            ValidatePreparedSnapshot(pending);
            string previous = Path.Combine(pending.TempRoot, ".ifz-previous-" + pending.NativeSnapshotId);
            // Intercept the native delete before it can partially erase a locked old
            // save. Keep it outside Saves so native UI never lists it as another slot.
            Directory.Move(target, previous);
            pending.PreviousDirectory = previous;
            try { Directory.Move(pending.PreparedDirectory, target); }
            catch (Exception moveError)
            {
                try { Directory.Move(previous, target); pending.PreviousDirectory = null; }
                catch (Exception restoreError)
                {
                    ModPackLog.Warn("native save replacement failed; previous save retained at " + previous);
                    throw new IOException("Native save replacement and restoration failed; previous save retained at " + previous,
                        new AggregateException(moveError, restoreError));
                }
                throw;
            }
            pending.CommittedDirectory = target;
            return false;
        }

        private static bool NativeSnapshotTarget(PendingSave pending, string targetDir, out string target)
        {
            target = null;
            if (pending == null || pending.PreparedDirectory == null) return false;
            try { target = Path.GetFullPath(targetDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)); }
            catch { return false; }
            return string.Equals(Path.GetDirectoryName(target), pending.NativeRoot, StringComparison.OrdinalIgnoreCase)
                && string.Equals(Path.GetFileName(pending.PreparedDirectory), Path.GetFileName(target), StringComparison.OrdinalIgnoreCase);
        }

        private static void ValidatePreparedSnapshot(PendingSave pending)
        {
            if (pending.Generation != Volatile.Read(ref _generation)
                || !string.Equals(ReadSnapshotIdFile(Path.Combine(pending.PreparedDirectory, NativeSnapshotFileName)),
                    pending.NativeSnapshotId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Native temporary save identity does not match the pending snapshot");
        }

        public static bool NativeSnapshotMovePrefix(string sourceDir, string targetDir)
        {
            PendingSave pending = CurrentSave.Value;
            string source, target;
            if (!NativeSnapshotTarget(pending, targetDir, out target)) return true;
            try { source = Path.GetFullPath(sourceDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)); }
            catch { return true; } // Unrelated native helper calls keep their original error handling.
            if (!string.Equals(source, pending.PreparedDirectory, StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(target, pending.CommittedDirectory, StringComparison.OrdinalIgnoreCase))
            {
                if (!string.Equals(ReadSnapshotIdFile(Path.Combine(target, NativeSnapshotFileName)),
                    pending.NativeSnapshotId, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Committed native save identity changed before completion");
                return false;
            }
            ValidatePreparedSnapshot(pending);
            // New slots have no old directory to intercept. Rename their complete
            // prepared snapshot and propagate any failure to native SaveGame.
            Directory.Move(source, target);
            pending.CommittedDirectory = target;
            return false;
        }

        private static void RestorePreviousSnapshot(PendingSave pending)
        {
            if (pending.PreviousDirectory == null) return;
            try
            {
                if (!string.Equals(ReadSnapshotIdFile(Path.Combine(pending.CommittedDirectory, NativeSnapshotFileName)),
                    pending.NativeSnapshotId, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The failed native candidate is no longer the current snapshot");
                Directory.Move(pending.CommittedDirectory, pending.PreparedDirectory);
                try { Directory.Move(pending.PreviousDirectory, pending.CommittedDirectory); }
                catch
                {
                    // Keep both complete copies if restoration itself fails. The native
                    // finally has already run and must not erase this recovery material.
                    if (!Directory.Exists(pending.CommittedDirectory) && !File.Exists(pending.CommittedDirectory))
                        Directory.Move(pending.PreparedDirectory, pending.CommittedDirectory);
                    throw;
                }
                pending.PreviousDirectory = null;
                try { Directory.Delete(pending.PreparedDirectory, true); }
                catch (Exception e) { ModPackLog.Warn("failed native candidate cleanup retained at " + pending.PreparedDirectory + ": " + e.Message); }
            }
            catch (Exception e)
            {
                ModPackLog.Warn("native save restoration failed; previous save retained at " + pending.PreviousDirectory + ": " + e.Message);
            }
        }

        private static void DeletePreviousSnapshot(PendingSave pending)
        {
            if (pending.PreviousDirectory == null) return;
            try { Directory.Delete(pending.PreviousDirectory, true); pending.PreviousDirectory = null; }
            catch (Exception e) { ModPackLog.Warn("completed native save retained its previous copy at " + pending.PreviousDirectory + ": " + e.Message); }
        }

        public static void NativeSavedPostfix(bool result, string targetSaveFolderPath)
        {
            PendingSave pending = CurrentSave.Value;
            CurrentSave.Value = null;
            if (pending == null || Interlocked.Exchange(ref pending.Consumed, 1) != 0) return;
            if (!result) RestorePreviousSnapshot(pending);
            CompleteSave(pending);
            if (pending.Generation != Volatile.Read(ref _generation) || !result) return;
            string directory;
            try
            {
                if (string.IsNullOrWhiteSpace(targetSaveFolderPath))
                    throw new InvalidDataException("Native save did not report a target directory");
                string native = Path.GetFullPath(targetSaveFolderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (!string.Equals(Path.GetDirectoryName(native), pending.NativeRoot, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Native save target is outside its save directory");
                directory = NetCoop.ResolveSaveDirectory(pending.SavesRoot, Path.GetFileName(native), false, null, false);
                if (directory == null) throw new InvalidDataException("Native save identity is invalid");
            }
            catch (Exception e) { ReportSaveFailure("mod progress was not saved: " + e.Message); return; }
            string snapshotId;
            try
            {
                snapshotId = ReadNativeSnapshotId(directory);
                if (pending.PreparedDirectory == null || !string.Equals(snapshotId, pending.NativeSnapshotId, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Native save does not contain its prepared snapshot identity");
            }
            catch (Exception e)
            {
                ReportSaveFailure("mod progress was not saved: native snapshot identity could not be verified: " + e.Message);
                return;
            }
            bool saved = true;
            if (pending.Progress != null)
            {
                pending.Progress.NativeSnapshotId = snapshotId;
                try { WriteAtomic(directory, pending.Progress); }
                catch (Exception e) { saved = false; ReportSaveFailure("gameplay progress was not saved: " + e.Message); }
            }
            try
            {
                if (pending.CoopSnapshot != null) NetCoop.WriteSaveSnapshot(directory, pending.CoopSnapshot, snapshotId);
                else if (pending.ClearCoopSnapshot) NetCoop.DeleteSaveSnapshot(directory);
            }
            catch (Exception e) { saved = false; ReportSaveFailure("co-op progress was not saved: " + e.Message); }
            if (saved)
            {
                Interlocked.Exchange(ref _pendingSaveError, null);
                DeletePreviousSnapshot(pending);
            }
            else if (pending.PreviousDirectory != null)
                ModPackLog.Warn("partial mod save retained the previous native snapshot at " + pending.PreviousDirectory);
        }

        private static void ReportSaveFailure(string detail)
        {
            ModPackLog.Warn(detail);
            Interlocked.Exchange(ref _pendingSaveError,
                new SaveFailureNotice { Message = "原版存档已保存，但本次模组玩法或联机进度未完整保存。请检查磁盘空间、存档目录权限和文件占用，排除问题后重新保存。现在读档不会恢复与原版存档不匹配的模组进度。" });
        }

        private static void WriteAtomic(string directory, GameplayProgress progress)
        {
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, FileName);
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, JsonConvert.SerializeObject(progress, Formatting.Indented), new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        internal static string ReadNativeSnapshotId(string sidecarDirectory)
        {
            string id = Path.GetFileName(Path.GetFullPath(sidecarDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            string marker = Path.Combine(UnityEngine.Application.persistentDataPath, "Saves", id, NativeSnapshotFileName);
            return ReadSnapshotIdFile(marker);
        }

        private static string ReadSnapshotIdFile(string marker)
        {
            try
            {
                using (var stream = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (stream.Length != 32) throw new InvalidDataException("Invalid native snapshot identity");
                    using (var reader = new StreamReader(stream, Encoding.UTF8, false))
                    {
                        string snapshotId = reader.ReadToEnd();
                        Guid parsed;
                        if (!Guid.TryParseExact(snapshotId, "N", out parsed))
                            throw new InvalidDataException("Invalid native snapshot identity");
                        return snapshotId;
                    }
                }
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        public static void NativeInitPostfix()
        {
            NetPatches.OnWorldInitializing();
            ResetSession();
            GameBridge.Reset();
            GameBridge.ClearResolveCache();
            _observedWorldBoundary = true;
            _wasGameStarted = false;
            _loadingDirectory = null;
            if (_config == null || !_config.Enabled) return;
            Type handler = SaveHandlerType();
            if (!ReadBool(handler, "MarkedToLoadSave")) return;
            CacheRoots();
            string id = ReadStatic(handler, "LastMapPlayed") as string;
            _loadingDirectory = NetCoop.ResolveSaveDirectory(_savesRoot, id, false, null, false);
        }

        public static void NativeLoadedPostfix(bool printLog)
        {
            string directory = _loadingDirectory;
            _loadingDirectory = null;
            if (!printLog) { ResetSession(); return; }
            if (directory == null || _config == null || !_config.Enabled) return;
            NetCoop.Load(directory);
            Load(directory, GameBridge.PlayerCitizens(), GameBridge.Now, GameBridge.Day, _config);
        }

        public static void Tick()
        {
            SaveFailureNotice notice = Volatile.Read(ref _pendingSaveError);
            float now = UnityEngine.Time.unscaledTime;
            if (notice != null && !notice.InFlight && notice.Attempts < 3 && now >= notice.RetryAt)
            {
                notice.Attempts++;
                notice.RetryAt = now + 5f;
                ShowUnsavedWarning(notice);
            }
            if (_config == null || !_config.Enabled || _gameStartedField == null) return;
            var read = SceneFlag.GameStarted(_gameStartedField);
            bool started = read != null ? read() : object.Equals(_gameStartedField.GetValue(null), true);
            if (_wasGameStarted && !started)
            {
                ResetSession();
                _loadingDirectory = null;
                _observedWorldBoundary = false;
            }
            if (started && !_wasGameStarted) PerformanceHooks.RevalidateAtWorldStart();
            _wasGameStarted = started;
            if (!started || _observedWorldBoundary) return;
            _observedWorldBoundary = true;
            Type handler = SaveHandlerType();
            // Late installation can miss Init/LoadingFinished. A new game keeps LastMapPlayed
            // from the previous world, so only a completed, successful native load may restore it.
            if (!ReadBool(handler, "MarkedToLoadSave") || ReadBool(handler, "LoadingData")
                || ReadBool(handler, "NewGameNoSave")
                || ReadStatic(handler, "LoadSaveExceptionStackTrace") != null) return;
            CacheRoots();
            string directory = NetCoop.ResolveSaveDirectory(_savesRoot,
                ReadStatic(handler, "LastMapPlayed") as string, false, null, false);
            if (directory != null)
            {
                NetCoop.Load(directory);
                Load(directory, GameBridge.PlayerCitizens(), GameBridge.Now, GameBridge.Day, _config);
            }
        }

        public static bool Load(string directory, IEnumerable<object> people, float now, int day, ModPackConfig config)
        {
            ResetState(config);
            _lastLoadError = "";
            if (string.IsNullOrWhiteSpace(directory)) return false;
            string path = Path.Combine(directory, FileName);
            if (!File.Exists(path)) return false;
            try
            {
                if (!Finite(now) || now < 0f || day < 0) throw new InvalidDataException("Invalid world clock");
                if (new FileInfo(path).Length > 32L * 1024L * 1024L)
                    throw new InvalidDataException("Gameplay progress file exceeds 32 MiB");
                var progress = JsonConvert.DeserializeObject<GameplayProgress>(File.ReadAllText(path, Encoding.UTF8),
                    new JsonSerializerSettings { TypeNameHandling = TypeNameHandling.None, MaxDepth = 16 });
                Validate(progress);
                string nativeSnapshotId = ReadNativeSnapshotId(directory);
                if (!string.Equals(progress.NativeSnapshotId, nativeSnapshotId, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Gameplay progress belongs to another native save snapshot");
                if (nativeSnapshotId == null && progress.Contracts != null && progress.Contracts.Active != null)
                {
                    // Legacy rewards have no proof of which native resource balance includes them.
                    progress.Contracts.Active = null;
                    ModPackLog.Warn("legacy gameplay save migrated: unbound active chore cancelled; historical progress retained");
                }
                var index = new Dictionary<string, object>(StringComparer.Ordinal);
                if (people != null)
                {
                    foreach (object character in people)
                    {
                        object health = GameBridge.HealthOf(character);
                        string id = CharacterId(character);
                        if (id == null || !LiveCharacter(character, health) || !GameBridge.IsPlayer(character)) continue;
                        if (index.ContainsKey(id)) throw new InvalidDataException("Duplicate native character ID");
                        index.Add(id, character);
                    }
                }
                if (config == null || !config.Enabled) return false;
                if (config.Infection != null && config.Infection.Enabled) InfectionControl.Restore(progress.Infection, index, now);
                if (config.Veterancy != null && config.Veterancy.Enabled) VeterancyControl.Restore(progress.Veterancy, index, now);
                if (config.Specialization != null && config.Specialization.Enabled) SpecControl.Restore(progress.Specialization, index);
                if (config.Combat != null && config.Combat.Enabled) CombatPatches.Restore(progress.Combat, index, now);
                else CombatPatches.ResetSession();
                if (config.Faction != null && config.Faction.Enabled)
                    FactionControl.RestoreAll(progress.FactionColonies, progress.Faction, day, config.Faction);
                if (config.Minefield != null && config.Minefield.Enabled) MinefieldControl.Restore(progress.Minefield, now);
                if (config.Decoy != null && config.Decoy.Enabled)
                {
                    if (!DecoyPatches.Restore(progress.Decoy, index, now, config.Decoy))
                        throw new InvalidDataException("Saved decoy target could not be restored");
                }
                else DecoyPatches.ResetSession();
                GameplayPresentation.RestoreDeployments(progress.Deployments, index, config);
                if (config.Security != null && config.Security.Enabled) SecurityPatches.Restore(progress.Security, day, config.Security);
                if (config.Contracts != null && config.Contracts.Enabled) ContractBoard.Restore(progress.Contracts, now, day, config.Contracts);
                return true;
            }
            catch (Exception e)
            {
                ResetState(config);
                _lastLoadError = e.Message;
                ModPackLog.Warn("gameplay progress load failed: " + e.Message);
                return false;
            }
        }

        internal static string CharacterId(object character)
        {
            if (!GameBridge.Alive(character)) return null;
            string id = GameBridge.Member(character, "Id") as string;
            if (string.IsNullOrEmpty(id))
                id = GameBridge.Member(GameBridge.Member(character, "CharacterInfo"), "CharacterId") as string;
            return string.IsNullOrWhiteSpace(id) ? null : id;
        }

        internal static object ResolveSavedSquad(string expectedId, string[] memberIds,
            Dictionary<string, object> people)
        {
            if (memberIds != null && people != null)
            {
                for (int i = 0; i < memberIds.Length; i++)
                {
                    object person;
                    if (!people.TryGetValue(memberIds[i], out person)) continue;
                    object group = GameBridge.Member(person, "IGroup");
                    if (!GameBridge.Alive(group)) continue;
                    string actualId = GameBridge.Member(group, "Id") as string;
                    if (string.IsNullOrEmpty(expectedId)
                        || string.Equals(actualId, expectedId, StringComparison.Ordinal))
                        return group;
                }
            }
            if (string.IsNullOrEmpty(expectedId)) return null;
            object controller = GameBridge.Resolve("Gameplay.Units.SquadsController");
            IEnumerable squads = GameBridge.Member(controller, "Squads") as IEnumerable;
            if (squads == null) return null;
            foreach (object group in squads)
            {
                if (GameBridge.Alive(group)
                    && string.Equals(GameBridge.Member(group, "Id") as string,
                        expectedId, StringComparison.Ordinal)) return group;
            }
            return null;
        }

        internal static bool LiveCharacter(object character, object health)
        {
            return GameBridge.Alive(health) && (character == null || GameBridge.Alive(character))
                && (!GameBridge.HasMember(health, "Hp") || GameBridge.HpOf(health) > 0f);
        }

        public static void ResetSession()
        {
            GameplayPresentation.ResetSession();
            NetMenus.ResetRoom();
            Interlocked.Increment(ref _workLoadGeneration);
            CurrentWorkLoad.Value = null;
            Interlocked.Exchange(ref _pendingSaveError, null);
            // Only a native world boundary retires outstanding save identities. Loading
            // sidecar state into the same world must not release its active save guard.
            lock (SaveGuardLock) InFlightSaves.Clear();
            ResetState(_config);
            NetCoop.ResetSaveState();
            PerformanceHooks.ResetSession();
            GameplayPatches.ResetSession();
            CombatPatches.ResetSession();
            NoisePatches.ResetSession();
            RationingPatches.ResetSession();
            ColonyEventPatches.ResetSession();
            WeatherPatches.ResetSession();
            LogisticsPatches.ResetSession();
            ExpeditionPatches.ResetSession();
            DisturbancePatches.ResetSession();
            DecoyPatches.ResetSession();
            BaseDamagePatches.ResetSession();
            MoralePatches.ResetSession();
            _lastLoadError = "";
        }

        private static void ResetState(ModPackConfig config)
        {
            InfectionPatches.ResetSession();
            VeterancyPatches.ResetSession();
            SpecPatches.ResetSession();
            FactionPatches.ResetSession();
            MinefieldPatches.ResetSession();
            SecurityPatches.ResetSession();
            ContractPatches.ResetSession();
            if (config != null && config.Enabled && config.Faction != null && config.Faction.Enabled)
                FactionControl.Seed(config.Faction);
        }

        private static object ReadStatic(Type type, string name)
        {
            if (type == null) return null;
            PropertyInfo property = type.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (property != null) return property.GetValue(null, null);
            FieldInfo field = type.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            return field == null ? null : field.GetValue(null);
        }

        private static Type SaveHandlerType()
        {
            return ReflectionUtil.FindType("SaveHandler") ?? ReflectionUtil.FindType("Ifz.SaveHandler");
        }

        private static bool ReadBool(Type type, string name) { return object.Equals(ReadStatic(type, name), true); }
        private static bool Finite(float value) { return !float.IsNaN(value) && !float.IsInfinity(value); }
        private static bool Nonnegative(float value) { return Finite(value) && value >= 0f; }
        private static bool IdValid(string id, HashSet<string> ids)
        {
            return !string.IsNullOrWhiteSpace(id) && id.Length <= 512 && ids.Add(id);
        }
        private static bool ValidOwner(string owner)
        {
            if (string.IsNullOrEmpty(owner) || owner[0] != 'p') return false;
            int seat;
            return int.TryParse(owner.Substring(1), out seat) && seat >= 0 && seat < NetPeerRegistry.MaxPeers
                && owner == "p" + seat;
        }

        private static void Validate(GameplayProgress data)
        {
            if (data == null || data.Schema != 1) throw new InvalidDataException("Unsupported gameplay progress schema");
            Guid nativeSnapshotId;
            if (data.NativeSnapshotId != null && !Guid.TryParseExact(data.NativeSnapshotId, "N", out nativeSnapshotId))
                throw new InvalidDataException("Invalid saved native snapshot identity");
            InfectionProgress infection = data.Infection;
            VeteranProgress veteran = data.Veterancy;
            SpecializationProgress spec = data.Specialization;
            FactionProgress faction = data.Faction;
            if (infection == null || veteran == null || spec == null || faction == null)
                throw new InvalidDataException("Incomplete gameplay progress");
            if (infection.Cases == null || infection.Cases.Count > 100000 || infection.Infected < 0
                || infection.Deaths < 0 || infection.Cured < 0 || infection.Doses < 0 || !Nonnegative(infection.HourAccum))
                throw new InvalidDataException("Invalid infection progress");
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (InfectionProgressEntry entry in infection.Cases)
                if (entry == null || !IdValid(entry.Id, ids) || !Finite(entry.Severity) || entry.Severity <= 0f
                    || entry.Severity >= 1f || !Nonnegative(entry.IncubationRemaining) || !Nonnegative(entry.DrugCheckRemaining))
                    throw new InvalidDataException("Invalid infection case");
            if (veteran.People == null || veteran.People.Count > 100000 || veteran.TotalKills < 0
                || veteran.Promotions < 0 || veteran.ShellShocks < 0) throw new InvalidDataException("Invalid veteran progress");
            ids.Clear();
            foreach (VeteranProgressEntry entry in veteran.People)
                if (entry == null || !IdValid(entry.Id, ids) || entry.Kills < 0 || entry.Rank < 0 || entry.Rank > 3
                    || !Nonnegative(entry.Stress) || !Nonnegative(entry.ShellShockRemaining))
                    throw new InvalidDataException("Invalid veteran character");
            if (spec.People == null || spec.People.Count > 100000 || spec.Specialisations < 0)
                throw new InvalidDataException("Invalid specialization progress");
            ids.Clear();
            foreach (SpecializationProgressEntry entry in spec.People)
                if (entry == null || !IdValid(entry.Id, ids) || entry.RangedKills < 0 || entry.MeleeKills < 0
                    || entry.Hits < 0 || entry.Role < 0 || entry.Role > 3)
                    throw new InvalidDataException("Invalid specialization character");
            CombatProgress combat = data.Combat;
            if (combat != null)
            {
                if (combat.People == null || combat.People.Count > 100000)
                    throw new InvalidDataException("Invalid combat progress");
                ids.Clear();
                foreach (CombatProgressEntry entry in combat.People)
                {
                    if (entry == null || !IdValid(entry.Id, ids) || entry.Stagger < 0 || entry.Stagger > 1000000
                        || entry.MagazineShots < 0 || entry.MagazineShots > 1000000
                        || !Nonnegative(entry.ReloadRemaining) || !Nonnegative(entry.LastStandRemaining)
                        || entry.WoundDps == null || entry.WoundRemaining == null
                        || entry.WoundDps.Count != entry.WoundRemaining.Count || entry.WoundDps.Count > 64)
                        throw new InvalidDataException("Invalid combat character");
                    for (int i = 0; i < entry.WoundDps.Count; i++)
                        if (!Nonnegative(entry.WoundDps[i]) || !Nonnegative(entry.WoundRemaining[i])
                            || entry.WoundDps[i] > 1000000f || entry.WoundRemaining[i] > 1000000f)
                            throw new InvalidDataException("Invalid combat wound");
                }
            }
            ValidateFaction(faction);
            if (data.FactionColonies != null)
            {
                if (data.FactionColonies.Count > NetPeerRegistry.MaxHistoricalPeers)
                    throw new InvalidDataException("Too many faction colonies");
                foreach (KeyValuePair<string, FactionProgress> colony in data.FactionColonies)
                {
                    int seat;
                    if (colony.Key == null || colony.Key.Length < 2 || colony.Key[0] != 'p'
                        || !int.TryParse(colony.Key.Substring(1), out seat) || seat < 0
                        || colony.Key != "p" + seat) throw new InvalidDataException("Invalid faction colony owner");
                    ValidateFaction(colony.Value);
                }
            }
            MinefieldProgress mines = data.Minefield;
            if (mines != null)
            {
                if (mines.Mines == null || mines.Mines.Count > MinefieldControl.MaxMines
                    || mines.Placed < 0 || mines.Detonations < 0 || mines.Kills < 0)
                    throw new InvalidDataException("Invalid minefield progress");
                foreach (MinefieldProgressEntry entry in mines.Mines)
                    if (entry == null || !Finite(entry.X) || !Finite(entry.Y) || !Finite(entry.Z)
                        || !Finite(entry.Radius) || entry.Radius <= 0f || !Nonnegative(entry.Damage)
                        || !Nonnegative(entry.ArmRemaining))
                        throw new InvalidDataException("Invalid saved mine");
            }
            DecoyProgress decoy = data.Decoy;
            if (decoy != null)
            {
                if (!Nonnegative(decoy.CooldownHours) || !Nonnegative(decoy.HourSeconds)
                    || decoy.CooldownHours > 0f && decoy.HourSeconds <= 0f)
                    throw new InvalidDataException("Invalid saved decoy clock");
                if (decoy.Active)
                {
                    if (!ValidOwner(decoy.Owner) || !Finite(decoy.X) || !Finite(decoy.Y)
                        || !Finite(decoy.Z) || !Finite(decoy.HoursLeft) || decoy.HoursLeft <= 0f
                        || !Finite(decoy.PaidHoursLeft) || decoy.PaidHoursLeft <= 0f
                        || decoy.PaidHoursLeft > decoy.HoursLeft + 0.00001f
                        || !Nonnegative(decoy.AmmoPerHour) || decoy.Redirects < 0
                        || decoy.HourSeconds <= 0f
                        || (string.IsNullOrEmpty(decoy.SquadId)
                            && (decoy.MemberIds == null || decoy.MemberIds.Length == 0)))
                        throw new InvalidDataException("Invalid saved decoy");
                    if (decoy.MemberIds != null)
                    {
                        if (decoy.MemberIds.Length > 1024) throw new InvalidDataException("Too many saved decoy members");
                        var decoyIds = new HashSet<string>(StringComparer.Ordinal);
                        foreach (string id in decoy.MemberIds)
                            if (!IdValid(id, decoyIds)) throw new InvalidDataException("Invalid saved decoy member");
                    }
                }
            }
            List<SquadDeploymentProgress> deployments = data.Deployments;
            if (deployments != null)
            {
                if (deployments.Count > GameplayPresentation.MaxPendingDeployments)
                    throw new InvalidDataException("Too many saved deployments");
                var savedSquads = new HashSet<string>(StringComparer.Ordinal);
                var savedMembers = new HashSet<string>(StringComparer.Ordinal);
                foreach (SquadDeploymentProgress deployment in deployments)
                {
                    if (deployment == null || !ValidOwner(deployment.Owner) || deployment.Action > 1
                        || !Finite(deployment.X) || !Finite(deployment.Y) || !Finite(deployment.Z)
                        || !Nonnegative(deployment.Elapsed) || !Finite(deployment.Timeout)
                        || deployment.Timeout <= 0f || deployment.Elapsed > deployment.Timeout
                        || (string.IsNullOrEmpty(deployment.SquadId)
                            && (deployment.MemberIds == null || deployment.MemberIds.Length == 0))
                        || !string.IsNullOrEmpty(deployment.SquadId)
                            && !IdValid(deployment.SquadId, savedSquads))
                        throw new InvalidDataException("Invalid saved deployment");
                    if (deployment.MemberIds != null)
                    {
                        if (deployment.MemberIds.Length > 1024)
                            throw new InvalidDataException("Too many saved deployment members");
                        foreach (string id in deployment.MemberIds)
                            if (!IdValid(id, savedMembers))
                                throw new InvalidDataException("Invalid saved deployment member");
                    }
                }
            }
            SecurityProgress security = data.Security;
            if (security != null && (!Nonnegative(security.Rating) || security.LairsCleared < 0
                || security.Breaches < 0 || security.RaidsCalledOff < 0 || security.LastDecayDay < -1))
                throw new InvalidDataException("Invalid security progress");
            ContractProgress contracts = data.Contracts;
            if (contracts != null)
            {
                if (contracts.LastDay < -1 || contracts.NextIssueDay < 0 || contracts.Issued < 0
                    || contracts.Completed < 0 || contracts.Failed < 0
                    || (long)contracts.Completed + contracts.Failed > contracts.Issued)
                    throw new InvalidDataException("Invalid contract progress");
                ContractProgressEntry entry = contracts.Active;
                if (entry != null && (entry.Kind < (int)ContractKind.StoreFood || entry.Kind > (int)ContractKind.HoldNights
                    || entry.IssuedDay < 0 || entry.DueDay <= entry.IssuedDay || contracts.LastDay < entry.IssuedDay
                    || contracts.NextIssueDay <= entry.IssuedDay
                    || (long)contracts.Completed + contracts.Failed >= contracts.Issued
                    || !Finite(entry.Target) || entry.Target <= 0f || !Nonnegative(entry.Baseline)
                    || !Nonnegative(entry.Progress) || !Nonnegative(entry.RewardAmount)
                    || entry.RewardResource != ContractBoard.RewardResourceFor((ContractKind)entry.Kind)))
                    throw new InvalidDataException("Invalid saved contract");
            }
        }

        private static void ValidateFaction(FactionProgress faction)
        {
            if (faction == null || faction.Factions == null || faction.Factions.Count > 3 || faction.LastDay < -1 || faction.LastDemandDay < -1
                || faction.DemandFaction < 0 || faction.DemandFaction > 3 || faction.DemandExpiresOnDay < -1
                || faction.Conceded < 0 || faction.Refused < 0 || faction.Suppressed < 0 || faction.StrikeDays < 0
                || (faction.DemandFaction != 0 && (faction.LastDemandDay < 0 || faction.DemandExpiresOnDay <= faction.LastDemandDay)))
                throw new InvalidDataException("Invalid faction progress");
            int mask = 0;
            foreach (FactionProgressEntry entry in faction.Factions)
            {
                if (entry == null || entry.Faction < 1 || entry.Faction > 3 || !Finite(entry.Loyalty)
                    || entry.Loyalty < 0f || entry.Loyalty > 1f || entry.ComplianceUntilDay < 0
                    || (mask & (1 << entry.Faction)) != 0) throw new InvalidDataException("Invalid faction state");
                mask |= 1 << entry.Faction;
            }
        }

        private static void RemoveHooks()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception e) { ModPackLog.Warn("gameplay persistence unpatch failed: " + e.Message); }
        }

        public static void RemoveAll()
        {
            RemoveHooks();
            NativeWorkRestoreBound = false;
            _config = null; _loadingDirectory = null;
            Interlocked.Exchange(ref _pendingSaveError, null);
            _wasGameStarted = _observedWorldBoundary = false; _gameStartedField = null;
            Interlocked.Increment(ref _generation);
            CurrentSave.Value = null;
            ResetSession();
        }
    }
}
