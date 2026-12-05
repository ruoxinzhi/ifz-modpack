using System;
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
        public InfectionProgress Infection;
        public VeteranProgress Veterancy;
        public SpecializationProgress Specialization;
        public FactionProgress Faction;
        public MinefieldProgress Minefield;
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
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static readonly AsyncLocal<PendingSave> CurrentSave = new AsyncLocal<PendingSave>();
        private static readonly object SaveGuardLock = new object();
        private static readonly HashSet<PendingSave> InFlightSaves = new HashSet<PendingSave>();
        private static ModPackConfig _config;
        private static string _savesRoot, _nativeRoot, _loadingDirectory;
        private static string _lastLoadError = "";
        private static bool _wasGameStarted, _observedWorldBoundary;
        private static FieldInfo _gameStartedField;
        private static int _generation;

        private sealed class PendingSave
        {
            public GameplayProgress Progress;
            public string CoopSnapshot;
            public bool ClearCoopSnapshot;
            public string SavesRoot, NativeRoot;
            public int Generation, Consumed, Finished;
            public Action CompleteSaveNotice;
        }

        private sealed class SaveScope
        {
            public PendingSave Previous, Pending;
        }

        public static string LastLoadError { get { return _lastLoadError; } }
        internal static bool NativeSaveInProgress
        {
            get { lock (SaveGuardLock) return InFlightSaves.Count != 0; }
        }

        public static int Apply(ModPackConfig config)
        {
            RemoveHooks();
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
                    "NativeSaveScopedPrefix", "NativeSaveTaskPostfix", "NativeSaveFinalizer");
                applied += Patch(handler.GetMethod("Init", BindingFlags.Public | BindingFlags.Static),
                    null, "NativeInitPostfix");
                applied += Patch(handler.GetMethod("MarkLoadingSaveAsFinished", BindingFlags.Public | BindingFlags.Static),
                    null, "NativeLoadedPostfix");
            }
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
            if (applied < 4) ModPackLog.Warn("gameplay persistence: native save hooks incomplete (" + applied + "/4)");
            return applied;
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
                try
                {
                    CacheRoots();
                    pending = new PendingSave
                    {
                        SavesRoot = _savesRoot, NativeRoot = _nativeRoot,
                        Generation = Volatile.Read(ref _generation),
                        CompleteSaveNotice = NetPatches.BeginHostSaveNotice()
                    };
                    lock (SaveGuardLock) InFlightSaves.Add(pending);
                }
                catch (Exception e) { ModPackLog.Warn("save roots could not be resolved: " + e.Message); }
                try
                {
                    float now = GameBridge.Now;
                    var progress = new GameplayProgress
                    {
                        Infection = InfectionControl.Capture(now), Veterancy = VeterancyControl.Capture(now),
                        Specialization = SpecControl.Capture(), Faction = FactionControl.Capture(),
                        Minefield = MinefieldControl.Capture(now),
                        Security = SecurityPatches.Capture(), Contracts = ContractBoard.Capture()
                    };
                    Validate(progress);
                    if (pending != null) pending.Progress = progress;
                }
                catch (Exception e) { ModPackLog.Warn("gameplay progress snapshot failed: " + e.Message); }
                try
                {
                    if (pending != null && NetPatches.WorldAuthority)
                    {
                        if (NetPatches.Hosting || NetCoop.HasSaveState)
                            pending.CoopSnapshot = NetCoop.CaptureSaveSnapshot();
                        else pending.ClearCoopSnapshot = true;
                    }
                }
                catch (Exception e) { ModPackLog.Warn("co-op snapshot failed: " + e.Message); }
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
            lock (SaveGuardLock) InFlightSaves.Remove(pending);
            if (pending.CompleteSaveNotice != null) pending.CompleteSaveNotice();
        }

        public static void NativeSavedPostfix(bool result, string targetSaveFolderPath)
        {
            PendingSave pending = CurrentSave.Value;
            CurrentSave.Value = null;
            if (pending == null || Interlocked.Exchange(ref pending.Consumed, 1) != 0) return;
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
            catch (Exception e) { ModPackLog.Warn("mod progress was not saved: " + e.Message); return; }
            if (pending.Progress != null)
            {
                try { WriteAtomic(directory, pending.Progress); }
                catch (Exception e) { ModPackLog.Warn("gameplay progress was not saved: " + e.Message); }
            }
            try
            {
                if (pending.CoopSnapshot != null) NetCoop.WriteSaveSnapshot(directory, pending.CoopSnapshot);
                else if (pending.ClearCoopSnapshot) NetCoop.DeleteSaveSnapshot(directory);
            }
            catch (Exception e) { ModPackLog.Warn("co-op progress was not saved: " + e.Message); }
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
            if (_config == null || !_config.Enabled || _gameStartedField == null) return;
            bool started = object.Equals(_gameStartedField.GetValue(null), true);
            if (_wasGameStarted && !started)
            {
                ResetSession();
                _loadingDirectory = null;
                _observedWorldBoundary = false;
            }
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
                if (config.Faction != null && config.Faction.Enabled) FactionControl.Restore(progress.Faction, day, config.Faction);
                if (config.Minefield != null && config.Minefield.Enabled) MinefieldControl.Restore(progress.Minefield, now);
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

        internal static bool LiveCharacter(object character, object health)
        {
            return GameBridge.Alive(health) && (character == null || GameBridge.Alive(character))
                && (!GameBridge.HasMember(health, "Hp") || GameBridge.HpOf(health) > 0f);
        }

        public static void ResetSession()
        {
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
            PropertyInfo property = type.GetProperty(name, BindingFlags.Public | BindingFlags.Static);
            if (property != null) return property.GetValue(null, null);
            FieldInfo field = type.GetField(name, BindingFlags.Public | BindingFlags.Static);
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

        private static void Validate(GameplayProgress data)
        {
            if (data == null || data.Schema != 1) throw new InvalidDataException("Unsupported gameplay progress schema");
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
            if (faction.Factions == null || faction.Factions.Count > 3 || faction.LastDay < -1 || faction.LastDemandDay < -1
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

        private static void RemoveHooks()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception e) { ModPackLog.Warn("gameplay persistence unpatch failed: " + e.Message); }
        }

        public static void RemoveAll()
        {
            RemoveHooks();
            _config = null; _loadingDirectory = null;
            _wasGameStarted = _observedWorldBoundary = false; _gameStartedField = null;
            Interlocked.Increment(ref _generation);
            CurrentSave.Value = null;
            ResetSession();
        }
    }
}
