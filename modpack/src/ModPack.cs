using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Newtonsoft.Json;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>Entry point registered in RuntimeInitializeOnLoads.json (and via the attribute as a fallback).</summary>
    public static class ModPackBootstrap
    {
        private static bool s_started;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        public static void Init()
        {
            if (s_started) return;
            s_started = true;
            try
            {
                ModPackLog.InitializeOnMainThread();
                ModPackLog.Info("bootstrap: IFZ.ModPack " + ModPackInfo.Version);
                GameObject go = new GameObject("IFZ.ModPack.Runner");
                UnityEngine.Object.DontDestroyOnLoad(go);
                go.AddComponent<ModPackRunner>();
            }
            catch (Exception e)
            {
                ModPackLog.Error("bootstrap failed", e);
            }
        }

        /// <summary>Can be called from the game's debug console to re-read modpack.json at runtime.</summary>
        public static void Reload()
        {
            ModPackRunner runner = UnityEngine.Object.FindObjectOfType<ModPackRunner>();
            if (runner != null) runner.Reload();
        }
    }

    public static class ModPackInfo
    {
        public const string Version = "1.3.8";
        public const string ConfigFolder = "IFZ.ModPack";
        public const string ConfigFile = "modpack.json";
    }

    [Serializable]
    public class ConfigOverride
    {
        public string Group = "misc";
        public bool Enabled = true;
        public string Type = "";
        public string Field = "";
        public string Mode = "multiply"; // multiply | add | set
        public float Factor = 1f;        // used by multiply
        public float Delta = 0f;         // used by add
        public object Value = null;      // used by set
        public string Note = "";
    }

    [Serializable]
    public class PatchRule
    {
        public string Group = "misc";
        public bool Enabled = true;
        public string Id = "";
        public string Type = "";
        public string Method = "";
        public string Kind = "float"; // float | int | object | throttle
        public float Multiplier = 1f;
        public float Add = 0f;
        public string ResultField = "";
        public int MinIntervalMs = 0;
    }

    /// <summary>
    /// One frame-budget hook: the target method is simply not called on (interval-1) of every
    /// interval frames. Only safe for work that does not own simulation state (UI, achievements,
    /// notification refresh, purely visual systems).
    /// </summary>
    [Serializable]
    public class FrameSkipRule
    {
        public string Type = "";
        public string Method = "";
        public int Interval = 3;   // 1 = never skip
        /// <summary>0 = never back off, 1 = add budget deficit, 2 = multiply (cosmetic only).</summary>
        public int Priority = 1;
        public string Note = "";
    }

    /// <summary>
    /// New mechanics, not number tweaks. ThreatDirector reads these at runtime and injects
    /// extra swarm pressure into the game's own hour tick (see GameplayPatches).
    /// </summary>
    [Serializable]
    public class GameplaySection
    {
        public bool Enabled = true;
        public bool NightRaids = true;
        public int NightStartHour = 22;          // inclusive
        public int NightEndHour = 4;             // exclusive, wraps past midnight
        public float RaidChancePerHour = 0.18f;  // per nightly hour tick
        public int MinHoursBetweenRaids = 2;
        public bool QuietEscalation = true;
        public int QuietHoursBeforeForcedRaid = 36;
    }

    /// <summary>
    /// Combat depth layer. Every field here drives real code in CombatPatches: hit zones change
    /// actual damage numbers, bleeding is a damage-over-time that keeps ticking after the fight,
    /// suppression makes concentrated fire pin a horde down, reload pacing inserts real pauses
    /// between magazines, last stand stops one fatal hit per cooldown, and escalation makes
    /// hordes grow with the colony's age.
    /// </summary>
    [Serializable]
    public class CombatSection
    {
        public bool Enabled = true;

        // --- aimed shots: head / limb damage zones ---
        public bool HitLocations = true;
        public float HeadChance = 0.10f;
        public float HeadMultiplier = 2.20f;
        public float LimbChance = 0.22f;
        public float LimbMultiplier = 0.75f;

        // --- bleeding wounds: damage over time after a hit ---
        public bool Bleeding = true;
        public float BleedChancePerHit = 0.35f;
        public float BleedDpsFraction = 0.05f;   // of the hit's damage, per second
        public float BleedSeconds = 45f;
        public int BleedMaxStacks = 3;

        // --- suppression: sustained ranged fire staggers the target ---
        public bool Suppression = true;
        public float StaggerChancePerRangedHit = 0.25f;
        public int StaggerAttacks = 1;           // attack ticks skipped per stagger

        // --- reload pacing: real pauses between magazines ---
        public bool ReloadPacing = true;
        public int MagazineShots = 12;
        public float ReloadSeconds = 2.5f;

        // --- last stand: one fatal blow leaves the soldier at 1 hp ---
        public bool LastStand = true;
        public float LastStandCooldownHours = 8f;

        // --- garrison cover: incoming damage while inside a building ---
        public float CoverDamageReduction = 0f;      // 0 = off (e.g. 0.15)

        // --- ambush: the first shot fired from a garrison aims for the head ---
        public float AmbushHeadChanceMultiplier = 0f;  // 0 = off (e.g. 1.5)
        public float AmbushCooldownSeconds = 300f;     // game seconds between ambush shots

        // --- horde escalation: swarms grow with the colony's age ---
        public bool HordeEscalation = true;
        public float AggroGrowthPerDay = 0.035f;
        public float MaxAggroMultiplier = 2.50f;
    }

    [Serializable]
    public class PerformanceSection
    {
        public bool Enabled = true;
        public int TargetFrameRate = 60;
        public int VSyncCount = 0;
        public float LodBias = 1.0f;
        public int MaximumLODLevel = 0;
        public float ShadowDistance = 60f;
        public int AntiAliasing = 0;
        public bool UseGameFpsHandler = true;
        public bool DisableHeavyPostProcessing = false;
        /// <summary>Re-scan for newly spawned heavy render components every N seconds (0 = once only).</summary>
        public int HeavyComponentRescanSeconds = 0;
        /// <summary>Official unit update divider (UpdateFrameProvider.MaxFrames, vanilla = 15). 0 = leave alone.</summary>
        public int CharacterUpdateDivider = 15;
        /// <summary>Debounce repeated Movement.Repath for the same unit, in game seconds. 0 = off.</summary>
        public float MinRepathIntervalGts = 0f;
        /// <summary>Adaptive frame budget: back off non-simulation layers when the frame is over budget.</summary>
        public bool AdaptiveFrameBudget = true;
        public float BudgetTargetMs = 16.7f;
        public int BudgetMaxScale = 4;
        public int BudgetAdjustFrames = 30;
        public List<string> DisableComponents = new List<string>
        {
            "VolumetricFogAndMist.VolumetricFog",
            "BeautifyEffect.Beautify",
            "DynamicFogAndMist.DynamicFogOfWar"
        };
        public List<FrameSkipRule> FrameSkips = new List<FrameSkipRule>();
    }

    [Serializable]
    public class MinefieldSection
    {
        public bool Enabled = true;
    }

    [Serializable]
    public class BaseDamageSection
    {
        public bool Enabled = true;
    }

    [Serializable]
    public class MoraleSection
    {
        public bool Enabled = true;
    }

    /// <summary>
    /// 24 solar terms on the game's own 365-day calendar. Affects real farmland production
    /// speed and real harvest quantity (see SolarTermPatches).
    /// </summary>
    [Serializable]
    public class SolarTermSection
    {
        public bool Enabled = true;
        public float FrostTemperatureC = 2f;
        public float MaxFrostPenalty = 0.6f;
        public bool GreenhouseImmune = true;
        public List<string> CropResourceIds = new List<string> { "res_grain", "res_vegetables" };
        /// <summary>
        /// 0.26.10 raises native "too cold / too hot to farm" notifications from the same
        /// efficiency the season scales. False (default): those alerts keep the game's own
        /// meaning and the season shows on the HUD only. True: the season counts towards them.
        /// </summary>
        public bool AffectNativeFarmAlerts = false;
    }

    /// <summary>Runtime uGUI overlay. Created by reflection; no packed prefab required.</summary>
    [Serializable]
    public class HudSection
    {
        public bool Enabled = true;
        public bool ShowSolarTerm = true;
        public bool ShowModStatus = true;
        public float ScreenX = 12f;
        public float ScreenY = 12f;
        public float Width = 430f;
        public float Height = 56f;
        public string FontName = "Microsoft YaHei";
        public int FontSize = 15;
        /// <summary>Slide/scale/fade on the decision prompt. False = fade-only snappy fallback.</summary>
        public bool DecisionAnimations = true;
        /// <summary>Optional PNG copied by the installer into IFZ.ModPack/assets. Empty = no icon.</summary>
        public string IconPng = "";
    }

    /// <summary>
    /// 自动更新。只在主菜单问一次 GitHub「最新 release 是哪个」，比当前版本新就用游戏
    /// 自己的弹窗问玩家。下载与替换全在后台，玩家退出游戏的那一刻才真正换 DLL——进程
    /// 活着的时候文件是锁着的。细节见 AutoUpdate。
    /// </summary>
    [Serializable]
    public class UpdateSection
    {
        public bool Enabled = true;
        /// <summary>GitHub 仓库（owner/name）。下载域名另有白名单，改这里只能换仓库，不能换源。</summary>
        public string Repo = "ruoxinzhi/ifz-modpack";
        /// <summary>启动后等几秒再查：主菜单入场动画和隐私提示都在这之前，别叠在一起。</summary>
        public float DelaySeconds = 6f;
    }

    [Serializable]
    public class ModPackConfig
    {
        public bool Enabled = true;
        public string Profile = "complete";
        public bool VerboseLog = false;
        public int ReapplyIntervalSeconds = 0; // 0 = apply once; >0 = re-apply periodically
        public List<ConfigOverride> ConfigOverrides = new List<ConfigOverride>();
        public List<PatchRule> HarmonyPatches = new List<PatchRule>();
        public GameplaySection Gameplay = new GameplaySection();
        public CombatSection Combat = new CombatSection();
        public NoiseSection Noise = new NoiseSection();
        public InfectionSection Infection = new InfectionSection();
        public VeterancySection Veterancy = new VeterancySection();
        public RationingSection Rationing = new RationingSection();
        public EventSection Events = new EventSection();
        public SecuritySection Security = new SecuritySection();
        public SpecializationSection Specialization = new SpecializationSection();
        public WeatherSection Weather = new WeatherSection();
        public LogisticsSection Logistics = new LogisticsSection();
        public PerformanceSection Performance = new PerformanceSection();
        public MinefieldSection Minefield = new MinefieldSection();
        public BaseDamageSection BaseDamage = new BaseDamageSection();
        public MoraleSection Morale = new MoraleSection();
        public SolarTermSection SolarTerms = new SolarTermSection();
        public ExpeditionSection Expedition = new ExpeditionSection();
        public FactionSection Faction = new FactionSection();
        public BuildSection Build = new BuildSection();
        public DecoySection Decoy = new DecoySection();
        public NpcAiSection NpcAi = new NpcAiSection();
        public LoadSpeedSection LoadSpeed = new LoadSpeedSection();
        public DownloadRetrySection DownloadRetry = new DownloadRetrySection();
        public OverwatchSection Overwatch = new OverwatchSection();
        public TradeSection Trade = new TradeSection();
        public MultiplayerSection Multiplayer = new MultiplayerSection();
        public DisturbanceSection Disturbance = new DisturbanceSection();
        public ContractSection Contracts = new ContractSection();
        public TelemetrySection Telemetry = new TelemetrySection();
        public HudSection Hud = new HudSection();
        public UpdateSection Update = new UpdateSection();

        public static string ConfigDirectory
        {
            get
            {
                string dataPath = Application.dataPath;
                string root = Directory.GetParent(dataPath).FullName;
                return Path.Combine(root, ModPackInfo.ConfigFolder);
            }
        }

        public static string ConfigPath
        {
            get { return Path.Combine(ConfigDirectory, ModPackInfo.ConfigFile); }
        }

        public static ModPackConfig Load()
        {
            try
            {
                // Self-contained delivery: drop config + HUD art next to the game if absent.
                EmbeddedResources.ExtractAll(new EmbeddedResources.AssemblySource(), EmbeddedResources.GameRoot());
                if (!Directory.Exists(ConfigDirectory)) Directory.CreateDirectory(ConfigDirectory);
                if (!File.Exists(ConfigPath))
                {
                    File.WriteAllText(ConfigPath, JsonConvert.SerializeObject(new ModPackConfig(), Formatting.Indented));
                    ModPackLog.Warn("no config found, wrote defaults to " + ConfigPath);
                }
                ModPackConfig cfg = JsonConvert.DeserializeObject<ModPackConfig>(File.ReadAllText(ConfigPath));
                return cfg ?? new ModPackConfig();
            }
            catch (Exception e)
            {
                ModPackLog.Error("config load failed, using built-in defaults", e);
                return new ModPackConfig();
            }
        }
    }

    public class ModPackRunner : MonoBehaviour
    {
        private ModPackConfig _config;

        /// <summary>Only offline games and the host may advance world state.</summary>
        public static bool ShouldAdvanceWorld(bool sessionActive, bool hosting)
        {
            return !sessionActive || hosting;
        }

        /// <summary>Per-layer tick failure counts (F-010). Session diagnostic, reset on every ApplyAll.</summary>
        private static readonly Dictionary<string, int> TickFailures = new Dictionary<string, int>();

        private void Start()
        {
            StartCoroutine(Boot());
        }

        /// <summary>
        /// 正常退出时把最后一批事件发出去。崩溃走不到这里，但崩溃之前那些
        /// level=error 的事件已经在 Telemetry.Error 里各自触发过上传了。
        /// </summary>
        private void OnApplicationQuit()
        {
            ModPackLog.Shutdown();
            NetDiscovery.Reset();
            // Info 而不是 Warn：Warn 会被转发成遥测事件，退出时再入队没有意义。
            try { Telemetry.Shutdown(); }
            catch (Exception e) { ModPackLog.Info("telemetry shutdown skipped: " + e.Message); }
        }

        private void OnDestroy()
        {
            NativeTextureLifetime.Tick();
            NativeTextureLifetime.RemoveAll();
            ModPackLog.Shutdown();
            NetDiscovery.Reset();
            UiGameplayBridge.RemoveAll();
            GameplayPersistence.RemoveAll();
            try { Telemetry.Shutdown(); }
            catch (Exception e) { ModPackLog.Info("telemetry shutdown skipped: " + e.Message); }
        }

        private static FieldInfo _gameStartedField;

        /// <summary>
        /// The game's own "a run is actually underway" switch: ZenjectExtensions.Installers.
        /// GameInitializer.IsGameStarted (public static field). Unresolvable (tests, odd
        /// installs) falls back to "started" so the HUD stays available.
        /// </summary>
        public static bool GameStarted()
        {
            if (_gameStartedField == null)
            {
                Type gi = ReflectionUtil.FindType("ZenjectExtensions.Installers.GameInitializer");
                _gameStartedField = gi == null ? null
                    : gi.GetField("IsGameStarted", BindingFlags.Public | BindingFlags.Static);
            }
            if (_gameStartedField == null) return true;
            try { return (bool)_gameStartedField.GetValue(null); }
            catch (Exception) { return true; }
        }

        private static ModPackConfig _hudAttemptConfig;
        private static bool _hudBuildFailed;
        /// <summary>上一帧是否在游戏中。只有从游戏退出时才清状态文字，启动期不清。</summary>
        private static bool _wasInGame;
        private static void TrackGameplayLifecycle()
        {
            GameplayPersistence.Tick();
        }

        /// <summary>
        /// Deferred HUD creation: build the canvas only once the game reports it has started,
        /// so the main menu and the loading screen stay clean. SetSolarTerm/SetStatus cache
        /// their text while the canvas is absent; Apply renders it on creation.
        /// </summary>
        public static void MaybeCreateHud(ModPackConfig cfg)
        {
            if (cfg == null || !cfg.Enabled || cfg.Hud == null || !cfg.Hud.Enabled)
            {
                ModPackHud.RemoveAll();
                _hudAttemptConfig = null;
                _hudBuildFailed = false;
                return;
            }
            if (!ReferenceEquals(_hudAttemptConfig, cfg))
            {
                _hudAttemptConfig = cfg;
                _hudBuildFailed = false;
                ModPackHud.RemoveView();
            }
            if (!GameStarted())
            {
                // 只有「从游戏里退出来」才清缓存；启动期还没进过游戏时不清，
                // 否则加载屏写进去的节气/状态会在真正开局时丢失。
                if (_wasInGame) ModPackHud.RemoveAll();
                _wasInGame = false;
                _hudBuildFailed = false;
                return;
            }
            _wasInGame = true;
            if (ModPackHud.Created || _hudBuildFailed) return;
            // 同一配置失败后等待重新载入或下一局，避免逐帧创建并遗留半成品。
            _hudBuildFailed = true;
            try
            {
                ModPackHud.Apply(cfg.Hud);
                _hudBuildFailed = !ModPackHud.Created;
            }
            catch (Exception e) { ModPackLog.Error("deferred HUD build failed; reload config to retry", e); }
        }

        /// <summary>
        /// Per-frame driver for the combat layer (bleeding ticks in game time). Cheap when no
        /// wound is open: CombatPatches.Tick returns immediately on an empty registry.
        /// </summary>
        private void Update()
        {
            ModPackLog.Pump();
            NativeTextureLifetime.Tick();
            NetDiscovery.Tick();
            TrackGameplayLifecycle();
            // Sample the frame cost first: every throttled layer below reads the same scale.
            SafeTick("perf", delegate
            {
                FrameBudget.Sample();
                PerformanceEngine.Tick(_config == null || !_config.Enabled ? null : _config.Performance);
            });
            if (NetPatches.WorldAuthority)
            {
                SafeTick("combat", CombatPatches.Tick);
                SafeTick("noise", NoisePatches.Tick);
                SafeTick("infection", InfectionPatches.Tick);
                SafeTick("veterancy", VeterancyPatches.Tick);
                SafeTick("rationing", RationingPatches.Tick);
                SafeTick("security", SecurityPatches.Tick);
                SafeTick("weather", WeatherPatches.Tick);
                SafeTick("logistics", LogisticsPatches.Tick);
                SafeTick("faction", FactionPatches.Tick);
                SafeTick("disturbance", DisturbancePatches.Tick);
                SafeTick("contracts", ContractPatches.Tick);
                SafeTick("decoy", DecoyPatches.Tick);
                SafeTick("minefield", MinefieldPatches.Tick);
                SafeTick("basedamage", BaseDamagePatches.Tick);
                SafeTick("morale", MoralePatches.Tick);
            }
            SafeTick("net", NetPatches.Tick);
            SafeTick("decision", DecisionPanel.Tick);
            SafeTick("gameplay-ui", UiGameplayBridge.Tick);
            SafeTick("telemetry", Telemetry.Tick);
            SafeTick("notice", TelemetryNotice.Tick);
            SafeTick("update", AutoUpdate.Tick);
            SafeTick("hud", delegate
            {
                MaybeCreateHud(_config);
                ModPackHud.Tick(Time.unscaledDeltaTime);
            });
            SafeTick("solarterm", delegate
            {
                SolarTermPatches.Tick();
                if (Time.frameCount % 30 == 0 && _config != null
                    && _config.Hud != null && _config.Hud.ShowModStatus
                    && !ModPackHud.StatusHeld)
                    ModPackHud.SetStatus(ModPackHud.StatusLine(
                        WeatherPatches.Applied, LogisticsPatches.Applied,
                        SecurityControl.Security, FrameBudget.Scale));
            });
        }

        /// <summary>
        /// F-010: the per-frame ticks used to sit in empty catch blocks, so a
        /// layer that threw simply vanished - no log line, no counter, and the only symptom was
        /// "the gameplay seems to be gone". Every tick now goes through here: the first failure per
        /// layer is logged at WARN (repeat failures collapse into a counter instead of flooding the
        /// log), and the tally is surfaced on the ready line.
        /// </summary>
        private static void SafeTick(string layer, Action tick)
        {
            try { tick(); }
            catch (Exception e)
            {
                int n;
                TickFailures.TryGetValue(layer, out n);
                TickFailures[layer] = ++n;
                if (n == 1 || n % 600 == 0)
                    ModPackLog.Warn("tick failed: " + layer + " x" + n + " "
                                    + e.GetType().Name + ": " + e.Message);
            }
        }

        /// <summary>Space-separated failing layers with counts; empty when everything is healthy.</summary>
        private static string TickFailureSummary()
        {
            if (TickFailures.Count == 0) return "";
            string text = "";
            foreach (KeyValuePair<string, int> pair in TickFailures)
                text += (text.Length == 0 ? "" : ",") + pair.Key + ":" + pair.Value;
            return text;
        }

        /// <summary>
        /// Full hot reload: exactly the same engines as Boot, plus the global switch, verbose flag
        /// and a real teardown when the mod is turned off. Previously only config overrides were
        /// replayed, so patch/perf/log/enabled edits looked applied but were not. F-003.
        /// </summary>
        public void Reload()
        {
            _config = ModPackConfig.Load();
            if (_config == null) _config = new ModPackConfig();
            ModPackLog.Verbose = _config.VerboseLog;

            if (!_config.Enabled)
            {
                ConfigOverrideEngine.Restore();
                BehaviourPatches.RemoveAll();
                GameplayPatches.RemoveAll();
                CombatPatches.RemoveAll();
                NoisePatches.RemoveAll();
                InfectionPatches.RemoveAll();
                VeterancyPatches.RemoveAll();
                GameplayPersistence.RemoveAll();
                RationingPatches.RemoveAll();
                ColonyEventPatches.RemoveAll();
                SecurityPatches.RemoveAll();
                SpecPatches.RemoveAll();
                WeatherPatches.RemoveAll();
                LogisticsPatches.RemoveAll();
                SolarTermPatches.RemoveAll();
                ExpeditionPatches.RemoveAll();
                FactionPatches.RemoveAll();
                BuildPatches.RemoveAll();
                DecoyPatches.RemoveAll();
                MinefieldPatches.RemoveAll();
                BaseDamagePatches.RemoveAll();
                MoralePatches.RemoveAll();
                NpcAiPatches.RemoveAll();
                LoadSpeedPatches.RemoveAll();
                DownloadRetryPatches.RemoveAll();
                OverwatchPatches.RemoveAll();
                TradePatches.RemoveAll();
                MenuInject.RemoveAll();
                NetPatches.RemoveAll();
                UiGameplayBridge.RemoveAll();
                DisturbancePatches.RemoveAll();
                ContractPatches.RemoveAll();
                AutoUpdate.Disable();
                Telemetry.Boot(new List<string>(), null, false);
                DecisionPanel.Reset();
                ModPackHud.RemoveAll();
                PerformanceHooks.RemoveAll();
                NativeTextureLifetime.RemoveAll();
                PerformanceEngine.Restore();
                GameBridge.Reset();
                ModPackLog.Info("configuration reloaded: mod disabled, all changes reverted");
                return;
            }

            ApplyAll();
            ModPackLog.Info("configuration reloaded and re-applied");
        }

        private IEnumerator Boot()
        {
            // Let the game finish its own bootstrap (Zenject, Configs, scene objects).
            for (int i = 0; i < 30; i++) yield return null;

            _config = ModPackConfig.Load();
            if (_config == null || !_config.Enabled)
            {
                ModPackLog.Info("disabled by config");
                yield break;
            }
            ModPackLog.Verbose = _config.VerboseLog;

            // Wait until the game's Config system is ready (max ~10 seconds).
            for (int attempt = 0; attempt < 60; attempt++)
            {
                if (ConfigOverrideEngine.IsReady()) break;
                if (attempt % 10 == 0) ModPackLog.Info("waiting for game Configs...");
                yield return new WaitForSeconds(0.2f);
            }

            int overrides = ApplyAll();
            if (overrides == 0 || ConfigOverrideEngine.MissingTargets > 0)
            {
                // Configs (or map generator assets loaded from MapGeneratorConfigs) may appear
                // later, e.g. after the main menu. Retry only config/quality overrides so an
                // already-opened lobby UI, pending host request or active run is never torn down.
                yield return new WaitForSeconds(20f);
                if (_config != null && _config.Enabled)
                {
                    int retried = ConfigOverrideEngine.Apply(_config);
                    if (overrides == 0) PerformanceEngine.Apply(_config.Performance, false);
                    ModPackLog.Info("delayed retry applied " + retried + " overrides; unresolved rules "
                                    + ConfigOverrideEngine.MissingTargets);
                }
            }

            if (_config.ReapplyIntervalSeconds > 0)
            {
                WaitForSeconds wait = new WaitForSeconds(_config.ReapplyIntervalSeconds);
                // Idempotent replay from the already-loaded _config. This loop keeps
                // values applied when the game rewrites its own Configs or quality
                // settings; it is NOT a file watcher. Re-reading modpack.json here would
                // add disk I/O to a frame loop and still would not re-arm Harmony layers,
                // patches or activity state - Reload() is the single disk path and it
                // reapplies every layer. Keep both layers below in sync if either Apply
                // starts depending on fresh config.
                while (_config != null && _config.Enabled)
                {
                    yield return wait;
                    if (_config == null || !_config.Enabled) break;
                    ConfigOverrideEngine.Apply(_config);
                    PerformanceEngine.Apply(_config.Performance, false);
                }
            }
        }

        private int ApplyAll()
        {
            if (_config == null || !_config.Enabled) return 0;
            ModPackLog.Verbose = _config.VerboseLog;
            GameBridge.Reset();
            TickFailures.Clear();
            // 先启动更新器：ready 行和遥测都要报告它到底开没开，晚一步就只能读到默认值。
            RunStartupLayer("updater", () => AutoUpdate.Boot(_config.Update), AutoUpdate.Disable);
            int overrides = RunStartupLayer("config overrides", () => ConfigOverrideEngine.Apply(_config),
                () => ConfigOverrideEngine.Restore());
            int patches = RunStartupLayer("behavior patches", () => BehaviourPatches.Apply(_config), BehaviourPatches.RemoveAll);
            int gameplay = RunStartupLayer("gameplay mechanics", () => GameplayPatches.Apply(_config), GameplayPatches.RemoveAll);
            int combat = RunStartupLayer("combat", () => CombatPatches.Apply(_config), CombatPatches.RemoveAll);
            int noise = RunStartupLayer("noise", () => NoisePatches.Apply(_config), NoisePatches.RemoveAll);
            int infection = RunStartupLayer("infection", () => InfectionPatches.Apply(_config), InfectionPatches.RemoveAll);
            int veterancy = RunStartupLayer("veterancy", () => VeterancyPatches.Apply(_config), VeterancyPatches.RemoveAll);
            int rationing = RunStartupLayer("rationing", () => RationingPatches.Apply(_config), RationingPatches.RemoveAll);
            int events = RunStartupLayer("colony events", () => ColonyEventPatches.Apply(_config), ColonyEventPatches.RemoveAll);
            int security = RunStartupLayer("security", () => SecurityPatches.Apply(_config), SecurityPatches.RemoveAll);
            int spec = RunStartupLayer("specialisation", () => SpecPatches.Apply(_config), SpecPatches.RemoveAll);
            int weather = RunStartupLayer("weather", () => WeatherPatches.Apply(_config), WeatherPatches.RemoveAll);
            int logistics = RunStartupLayer("logistics", () => LogisticsPatches.Apply(_config), LogisticsPatches.RemoveAll);
            int expedition = RunStartupLayer("expedition", () => ExpeditionPatches.Apply(_config), ExpeditionPatches.RemoveAll);
            int faction = RunStartupLayer("faction", () => FactionPatches.Apply(_config), FactionPatches.RemoveAll);
            int progress = RunStartupLayer("gameplay persistence", () => GameplayPersistence.Apply(_config), GameplayPersistence.RemoveAll);
            int build = RunStartupLayer("construction", () => BuildPatches.Apply(_config), BuildPatches.RemoveAll);
            int decoy = RunStartupLayer("decoy", () => DecoyPatches.Apply(_config), DecoyPatches.RemoveAll);
            int damage = RunStartupLayer("base damage", () => BaseDamagePatches.Apply(_config), BaseDamagePatches.RemoveAll);
            int mines = RunStartupLayer("minefield", () => MinefieldPatches.Apply(_config), MinefieldPatches.RemoveAll);
            int morale = RunStartupLayer("morale", () => MoralePatches.Apply(_config), MoralePatches.RemoveAll);
            int npcai = RunStartupLayer("NPC AI", () => NpcAiPatches.Apply(_config), NpcAiPatches.RemoveAll);
            int loadspeed = RunStartupLayer("load speed", () => LoadSpeedPatches.Apply(_config), LoadSpeedPatches.RemoveAll);
            int download = RunStartupLayer("download retry", () => DownloadRetryPatches.Apply(_config), DownloadRetryPatches.RemoveAll);
            int overwatch = RunStartupLayer("overwatch", () => OverwatchPatches.Apply(_config), OverwatchPatches.RemoveAll);
            int trade = RunStartupLayer("trade", () => TradePatches.Apply(_config), TradePatches.RemoveAll);
            int net = RunStartupLayer("multiplayer", () => NetPatches.Apply(_config), NetPatches.RemoveAll);
            RunStartupLayer("gameplay UI bridge", () => UiGameplayBridge.Apply(_config), UiGameplayBridge.RemoveAll);
            int nativePanel = RunStartupLayer("native status panel", () => NativePanelInject.Apply(), NativePanelInject.RemoveAll);
            // The main-menu entry must stay reachable: choosing 单机 used to write
            // Enabled=false, after which the button vanished and the only way back was
            // editing modpack.json by hand. Whether a session actually starts is decided
            // by Multiplayer.Role once a city loads, not by hiding the entry.
            bool coopOn = true;
            int menuBtn = RunStartupLayer("title menu", () => MenuInject.Apply(coopOn), MenuInject.RemoveAll);
            if (menuBtn > 0)
                RunStartupLayer("existing title menu", MenuInject.InjectExisting, MenuInject.RemoveAll);
            // Game-update guard: report a version change and any spine a patch renamed,
            // so an update shows up as a clear warning instead of silent failure.
            string updateWarning = VersionGuard.Check(ModPackConfig.ConfigDirectory);
            if (!string.IsNullOrEmpty(updateWarning))
                // Long enough that the player actually sees it after the city loads.
                ModPackHud.SetStatus(updateWarning, 25f);
            int disturbance = RunStartupLayer("disturbances", () => DisturbancePatches.Apply(_config), DisturbancePatches.RemoveAll);
            int contracts = RunStartupLayer("contracts", () => ContractPatches.Apply(_config), ContractPatches.RemoveAll);
            int perf = RunStartupLayer("performance settings", () => PerformanceEngine.Apply(_config.Performance, true),
                () => PerformanceEngine.Restore());
            int frameHooks = RunStartupLayer("frame hooks", () => PerformanceHooks.Apply(_config.Performance), PerformanceHooks.RemoveAll);
            int textureLifetime = RunStartupLayer("texture lifetime", () => NativeTextureLifetime.Apply(), NativeTextureLifetime.RemoveAll);
            // HUD is NOT built here: the bootstrap fires after the first scene, which is the
            // main menu - the HUD used to pop up over the menu and the loading screen
            // (reported 2026-11-14). MaybeCreateHud builds it on the first game frame.
            if (_config.Faction != null && _config.Faction.Enabled
                && (_config.Hud == null || !_config.Hud.Enabled))
                ModPackLog.Warn("faction layer is on but the HUD is off - demands cannot be shown");
            int solar = RunStartupLayer("solar terms", () => SolarTermPatches.Apply(_config), SolarTermPatches.RemoveAll);
            ModPackLog.Info("ready | overrides=" + overrides + " patches=" + patches
                            + " gameplay=" + gameplay + " combat=" + combat
                            + " noise=" + noise + " infection=" + infection
                            + " veterancy=" + veterancy + " rationing=" + rationing
                            + " events=" + events + " security=" + security + " spec=" + spec
                            + " weather=" + weather + " logistics=" + logistics
                            + " expedition=" + expedition + " faction=" + faction
                            + " progress=" + progress
                            + " build=" + build + " decoy=" + decoy + " npcai=" + npcai
                            + " damage=" + damage + " mines=" + mines + " morale=" + morale
                            + " load=" + loadspeed + " download=" + download
                            + " overwatch=" + overwatch + " trade=" + trade
                            + " night=" + disturbance + " chores=" + contracts
                            + " net=" + net
                            + " perf=" + perf + " frameHooks=" + frameHooks
                            + " textureLifetime=" + textureLifetime
                            + " pathHooks=" + PerformanceHooks.PathHookCount
                            + " solar=" + solar + " hud=" + (ModPackHud.Created ? "on" : "pending")
                            + " update=" + AutoUpdate.Status
                            + " budget=" + (_config.Performance != null && _config.Performance.AdaptiveFrameBudget
                                            ? "adaptive" : "fixed")
                            + " profile=" + _config.Profile);
            string failures = TickFailureSummary();
            if (failures.Length > 0) ModPackLog.Warn("tick failures so far: " + failures);

            // 启动遥测。之后每层挂了多少钩子都进结构化日志：文字 ready 行有三十个
            // 数字，人眼只能看出「好像有值」，机器才能回答「哪一层是 0」。
            TelemetrySection tel = _config.Telemetry ?? new TelemetrySection();
            Telemetry.Boot(MenuInject.LobbyUrls(), tel.Endpoint, tel.Enabled);
            Telemetry.Event("layer", "applied", delegate(Newtonsoft.Json.Linq.JObject f)
            {
                f["profile"] = _config.Profile;
                f["overrides"] = overrides;
                f["patches"] = patches;
                f["gameplay"] = gameplay;
                f["combat"] = combat;
                f["noise"] = noise;
                f["infection"] = infection;
                f["veterancy"] = veterancy;
                f["rationing"] = rationing;
                f["events"] = events;
                f["security"] = security;
                f["spec"] = spec;
                f["weather"] = weather;
                f["logistics"] = logistics;
                f["expedition"] = expedition;
                f["faction"] = faction;
                f["progress"] = progress;
                f["build"] = build;
                f["decoy"] = decoy;
                f["npcai"] = npcai;
                f["damage"] = damage;
                f["mines"] = mines;
                f["morale"] = morale;
                f["load"] = loadspeed;
                f["download"] = download;
                f["overwatch"] = overwatch;
                f["trade"] = trade;
                f["night"] = disturbance;
                f["chores"] = contracts;
                f["net"] = net;
                f["perf"] = perf;
                f["frameHooks"] = frameHooks;
                f["pathHooks"] = PerformanceHooks.PathHookCount;
                f["solar"] = solar;
                f["menu"] = menuBtn;
                f["update"] = AutoUpdate.Status;
                f["hud"] = ModPackHud.Created ? "on" : "pending";
                if (failures.Length > 0) f["tick_failures"] = failures;
                if (!string.IsNullOrEmpty(updateWarning)) f["game_update"] = true;
            });
            return overrides;
        }

        private static int RunStartupLayer(string name, Func<int> apply, Action remove)
        {
            try { return apply(); }
            catch (Exception e)
            {
                ModPackLog.Error("startup layer failed: " + name, e);
                try { remove(); }
                catch (Exception cleanup) { ModPackLog.Error("startup layer cleanup failed: " + name, cleanup); }
                return 0;
            }
        }

        private static void RunStartupLayer(string name, Action apply, Action remove)
        {
            try { apply(); }
            catch (Exception e)
            {
                ModPackLog.Error("startup layer failed: " + name, e);
                try { remove(); }
                catch (Exception cleanup) { ModPackLog.Error("startup layer cleanup failed: " + name, cleanup); }
            }
        }
    }

    internal static class ManagedClock
    {
        private static readonly long StartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        public static float Seconds
        {
            get
            {
                return (float)((System.Diagnostics.Stopwatch.GetTimestamp() - StartedAt)
                    / (double)System.Diagnostics.Stopwatch.Frequency);
            }
        }
    }

    public static class ModPackLog
    {
        public static bool Verbose;
        private static readonly object Gate = new object();
        private const int MaxPending = 256;
        private const int PumpBudget = 32;
        private static readonly Queue<Entry> Pending = new Queue<Entry>();
        private const int MaxDiskPending = 1024;
        private static readonly Queue<DiskEntry> DiskPending = new Queue<DiskEntry>();
        private static System.Threading.Thread _diskThread;
        private static int _mainThread;
        private static bool _stopped;
        private static string _directory;
        private static string _logPath;

        private sealed class Entry
        {
            public string Level;
            public string Message;
            public string Line;
            public Exception Error;
            public bool NeedsFile;
        }

        private sealed class DiskEntry
        {
            internal string Path, Text;
        }

        internal static string PersistentDirectory
        {
            get { lock (Gate) { return _directory; } }
        }

        /// <summary>Capture Unity-owned values before any socket or upload worker starts.</summary>
        public static void InitializeOnMainThread()
        {
            int thread = System.Threading.Thread.CurrentThread.ManagedThreadId;
            lock (Gate)
                if (_mainThread != 0 && _mainThread != thread) return;
            string directory;
            try { directory = Application.persistentDataPath; }
            catch (Exception) { return; }
            lock (Gate)
            {
                _mainThread = thread;
                _stopped = false;
                _directory = directory;
                _logPath = string.IsNullOrEmpty(directory) ? null
                    : Path.Combine(directory, "IFZ.ModPack.log");
                if (_logPath == null) return;
                System.Text.StringBuilder early = new System.Text.StringBuilder();
                foreach (Entry entry in Pending)
                {
                    if (!entry.NeedsFile) continue;
                    early.Append(entry.Line).Append(Environment.NewLine);
                    entry.NeedsFile = false;
                }
                if (early.Length > 0) QueueFile(early.ToString());
            }
        }

        /// <summary>Only the game's main-thread driver may call Unity or telemetry sinks.</summary>
        public static void Pump()
        {
            if (System.Threading.Thread.CurrentThread.ManagedThreadId != _mainThread) return;
            for (int i = 0; i < PumpBudget; i++)
            {
                Entry entry;
                lock (Gate)
                {
                    if (_stopped || Pending.Count == 0) return;
                    entry = Pending.Dequeue();
                }
                Publish(entry);
            }
        }

        /// <summary>Late worker diagnostics still reach disk after Unity begins unloading.</summary>
        public static void Shutdown()
        {
            System.Threading.Thread writer;
            lock (Gate)
            {
                _stopped = true;
                Pending.Clear();
                writer = _diskThread;
            }
            if (writer != null && writer != System.Threading.Thread.CurrentThread) writer.Join(250);
        }

        public static void Info(string message) { Write("INFO ", message, null); }

        /// <summary>
        /// 警告与错误自动进遥测。这样「哪条错误路径被走到了」不需要在每个 catch
        /// 里手写埋点——漏埋的那个 catch 恰恰是最容易出问题的那个。
        /// 去重按消息形状（数字抹平），低频重复不会把上传打满。
        /// </summary>
        public static void Warn(string message)
        {
            Write("WARN ", message, null);
        }

        public static void Error(string message, Exception e)
        {
            Write("ERROR", message, e);
        }

        /// <summary>
        /// One line that names the real cause. Reflection wraps everything in
        /// TargetInvocationException, whose Message is "Exception has been thrown by the
        /// target of an invocation" - useless when a button silently fails to appear.
        /// </summary>
        public static string Detail(Exception e)
        {
            Exception cur = e;
            string text = "";
            int depth = 0;
            while (cur != null && depth++ < 4)
            {
                text += (text.Length == 0 ? "" : " <- ")
                        + cur.GetType().Name + ": " + cur.Message;
                cur = cur.InnerException;
            }
            return text.Length == 0 ? "unknown" : text;
        }

        public static void VerboseInfo(string message)
        {
            if (Verbose) Write("DEBUG", message, null);
        }

        private static void Write(string level, string message, Exception error)
        {
            Entry entry = new Entry
            {
                Level = level, Message = message, Error = error,
                Line = DateTime.Now.ToString("HH:mm:ss") + " [" + level + "] "
                    + message + (error == null ? "" : ": " + error)
            };
            bool publish;
            lock (Gate)
            {
                entry.NeedsFile = _logPath == null;
                if (!entry.NeedsFile) QueueFile(entry.Line + Environment.NewLine);
                if (_stopped) return;
                publish = _mainThread != 0
                    && System.Threading.Thread.CurrentThread.ManagedThreadId == _mainThread;
                if (!publish)
                {
                    if (Pending.Count >= MaxPending) Pending.Dequeue();
                    Pending.Enqueue(entry);
                }
            }
            if (publish) Publish(entry);
        }

        // Gate protects queue ownership only; disk latency never holds gameplay callers.
        private static void QueueFile(string text)
        {
            if (DiskPending.Count >= MaxDiskPending) DiskPending.Dequeue();
            DiskPending.Enqueue(new DiskEntry { Path = _logPath, Text = text });
            if (_diskThread != null) return;
            _diskThread = new System.Threading.Thread(WriteFiles);
            _diskThread.IsBackground = true;
            _diskThread.Name = "IFZ.LogDisk";
            _diskThread.Start();
        }

        private static void WriteFiles()
        {
            while (true)
            {
                string path;
                var text = new System.Text.StringBuilder();
                lock (Gate)
                {
                    if (DiskPending.Count == 0) { _diskThread = null; return; }
                    path = DiskPending.Peek().Path;
                    while (DiskPending.Count > 0 && string.Equals(DiskPending.Peek().Path, path, StringComparison.Ordinal))
                        text.Append(DiskPending.Dequeue().Text);
                }
                try { File.AppendAllText(path, text.ToString()); }
                catch (Exception) { /* disk full / permissions - never break the game */ }
            }
        }

        private static void Publish(Entry entry)
        {
            lock (Gate)
                if (_stopped) return;
            try { Debug.Log("[IFZ.ModPack] " + entry.Message
                + (entry.Error == null ? "" : ": " + entry.Error)); }
            catch (Exception) { /* Unity not ready yet */ }
            try
            {
                if (entry.Level == "WARN ")
                    Telemetry.WarnOnce("warn:" + Telemetry.Tag(entry.Message), entry.Message);
                else if (entry.Level == "ERROR")
                    Telemetry.Error("log", "error", entry.Error,
                        delegate(Newtonsoft.Json.Linq.JObject fields)
                        { fields["msg"] = Telemetry.Scrub(Telemetry.Short(entry.Message, 240)); });
            }
            catch (Exception) { /* telemetry errors must not recurse through logging */ }
        }
    }
}
