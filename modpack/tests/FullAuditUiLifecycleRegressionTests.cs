using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using IFZ.ModPack;
using static UiArtAuditRegressionTests;

internal static class FullAuditUiLifecycleRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    private const BindingFlags Instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    internal static void Run(Action<string, bool, string> check)
    {
        PickerRestoration(check);
        PickerOwnership(check);
        PickerWeakLifetime(check);
        GlobalDisableTitle(check);
    }

    private static ModPackConfig PickerConfig(int concurrency)
    {
        return new ModPackConfig { Enabled = true, LoadSpeed = new LoadSpeedSection {
            Enabled = true, FastCityPicker = true, CityPickerConcurrency = concurrency,
            SkipIntro = false, ParallelDiskLoad = false } };
    }

    private static FieldInfo Verdict(Type type)
    { return type.GetField("_compilationVersionIsValid", Instance); }

    private static void PickerRestoration(Action<string, bool, string> check)
    {
        LoadSpeedPatches.RemoveAll();
        int original = TilesGraphicManager.MaxDownloadTiles;
        try
        {
            TilesGraphicManager.MaxDownloadTiles = 7;
            LoadSpeedPatches.Apply(PickerConfig(12));
            var tiles = new TilesGraphicManager();
            var stats = new MapTiler.TilesStatsManager();
            LoadSpeedPatches.TilesCtorPostfix(tiles);
            LoadSpeedPatches.StatsAwakePostfix(stats);
            bool applied = TilesGraphicManager.MaxDownloadTiles == 12
                && tiles.CompilationVersionIsValid && stats.CompilationVersionIsValid;
            LoadSpeedPatches.RemoveAll();
            check("Full audit UI lifecycle: removing load speed restores the prior cap and both live verdicts",
                applied && TilesGraphicManager.MaxDownloadTiles == 7
                    && !tiles.CompilationVersionIsValid && !stats.CompilationVersionIsValid,
                "prior cap=7 current=" + TilesGraphicManager.MaxDownloadTiles
                    + " tile=" + tiles.CompilationVersionIsValid + " stats=" + stats.CompilationVersionIsValid);

            TilesGraphicManager.MaxDownloadTiles = 7;
            LoadSpeedPatches.Apply(PickerConfig(12));
            LoadSpeedPatches.Apply(PickerConfig(0));
            check("Full audit UI lifecycle: zero concurrency retires the previous override",
                TilesGraphicManager.MaxDownloadTiles == 7,
                "zero must preserve the native or external baseline, current=" + TilesGraphicManager.MaxDownloadTiles);
            LoadSpeedPatches.RemoveAll();

            TilesGraphicManager.MaxDownloadTiles = 7;
            LoadSpeedPatches.Apply(PickerConfig(12));
            var disabledTiles = new TilesGraphicManager();
            LoadSpeedPatches.TilesCtorPostfix(disabledTiles);
            LoadSpeedPatches.Apply(new ModPackConfig { Enabled = true,
                LoadSpeed = new LoadSpeedSection { Enabled = false } });
            check("Full audit UI lifecycle: disabling the load-speed section restores existing instances",
                !LoadSpeedPatches.Applied && TilesGraphicManager.MaxDownloadTiles == 7
                    && !disabledTiles.CompilationVersionIsValid,
                "cap=" + TilesGraphicManager.MaxDownloadTiles + " verdict=" + disabledTiles.CompilationVersionIsValid);
        }
        finally { LoadSpeedPatches.RemoveAll(); TilesGraphicManager.MaxDownloadTiles = original; }
    }

    private static void PickerOwnership(Action<string, bool, string> check)
    {
        LoadSpeedPatches.RemoveAll();
        int original = TilesGraphicManager.MaxDownloadTiles;
        try
        {
            TilesGraphicManager.MaxDownloadTiles = 7;
            LoadSpeedPatches.Apply(PickerConfig(12));
            var changed = new TilesGraphicManager();
            var nativeTrue = new TilesGraphicManager();
            Verdict(typeof(TilesGraphicManager)).SetValue(nativeTrue, true);
            LoadSpeedPatches.TilesCtorPostfix(changed);
            LoadSpeedPatches.TilesCtorPostfix(nativeTrue);
            TilesGraphicManager.MaxDownloadTiles = 23;
            Verdict(typeof(TilesGraphicManager)).SetValue(changed, false);
            LoadSpeedPatches.RemoveAll();
            check("Full audit UI lifecycle: unload preserves externally changed cap and instance verdicts",
                TilesGraphicManager.MaxDownloadTiles == 23 && !changed.CompilationVersionIsValid
                    && nativeTrue.CompilationVersionIsValid,
                "cap=" + TilesGraphicManager.MaxDownloadTiles + " changed=" + changed.CompilationVersionIsValid
                    + " nativeTrue=" + nativeTrue.CompilationVersionIsValid);
            LoadSpeedPatches.Apply(PickerConfig(12));
            LoadSpeedPatches.TilesCtorPostfix(changed);
            LoadSpeedPatches.RemoveAll();
            check("Full audit UI lifecycle: reapplying starts from the current external baseline",
                TilesGraphicManager.MaxDownloadTiles == 23 && !changed.CompilationVersionIsValid,
                "the previous generation cannot restore its stale cap=7 over cap=23");
        }
        finally { LoadSpeedPatches.RemoveAll(); TilesGraphicManager.MaxDownloadTiles = original; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference TemporaryPicker()
    {
        var tiles = new TilesGraphicManager();
        LoadSpeedPatches.TilesCtorPostfix(tiles);
        return new WeakReference(tiles);
    }

    private static void PickerWeakLifetime(Action<string, bool, string> check)
    {
        LoadSpeedPatches.RemoveAll();
        int original = TilesGraphicManager.MaxDownloadTiles;
        try
        {
            LoadSpeedPatches.Apply(PickerConfig(12));
            WeakReference released = TemporaryPicker();
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            check("Full audit UI lifecycle: restoration bookkeeping does not retain a released downloader",
                !released.IsAlive, "live=" + released.IsAlive);
            LoadSpeedPatches.RemoveAll();
        }
        finally { LoadSpeedPatches.RemoveAll(); TilesGraphicManager.MaxDownloadTiles = original; }
    }

    private sealed class EngineApi
    {
        public static object[] FindObjectsOfType(Type type) { return new object[0]; }
    }
    private sealed class TitleKeyboard
    {
        public void KeyboardUpdate() { }
        public bool IsCancelAction() { return false; }
    }
    private sealed class NativeButton : Part
    {
        private Label buttonText;
        private Action<object> _onClickListener;
        public Button Button { get; private set; }
        public NativeButton() { }
        public void Initialize(UiGo host, string caption, Action<object> listener)
        {
            gameObject = host;
            buttonText = (Label)host.AddComponent(typeof(Label)); buttonText.text = caption;
            Button = (Button)host.AddComponent(typeof(Button)); _onClickListener = listener;
        }
        public void AddClickListener(Action<object> listener) { _onClickListener = listener; }
        public bool Clicked { get; private set; }
        public void Press() { if (gameObject.activeInHierarchy) { Clicked = true; _onClickListener?.Invoke(null); } }
        public void ForceUnhighlight() { Clicked = false; }
        public Action<object> Listener { get { return _onClickListener; } }
        public string Caption { get { return buttonText.text; } set { buttonText.text = value; } }
    }
    private sealed class TitleMenu
    {
        private NativeButton settingsBtn, bugReportBtn, exitBtn, newGameBtn;
        private UiRect menuPanel, panelsParent;
        public TitleMenu(NativeButton button, UiRect surface, NativeButton slot = null, NativeButton newGame = null)
        { settingsBtn = exitBtn = button; bugReportBtn = slot ?? button; newGameBtn = newGame; menuPanel = panelsParent = surface; }
        public void ShowPanel() { bugReportBtn.gameObject.SetActive(false); }
        public void OnChildPanelClose() { }
        public void ChangeWindowState() { }
    }

    private static class LanguageManager
    {
        public static event Action OnLanguageChanged;
        public static void Change() { OnLanguageChanged?.Invoke(); }
    }

    private class StartupTooltipBase
    {
        public virtual void Update() { }
    }

    private sealed class StartupWorkerTooltip : StartupTooltipBase
    {
        public void Show(Gameplay.Units.Characters.Character worker) { }
        public void Hide(bool canShowLog = true) { }
    }

    private static UiGo TitleEntry(UiGo surface)
    {
        MenuInject.TickPlace(); MenuInject.TickPlace();
        return surface.transform.Find("IFZ.ModPack.MultiplayerButton")?.gameObject;
    }

    private static void GlobalDisableTitle(Action<string, bool, string> check)
    {
        Type[] owners = { typeof(MenuInject), typeof(NativeMount), typeof(NativeSkin) };
        var saved = owners.SelectMany(type => type.GetFields(Hidden))
            .Where(field => !field.IsLiteral && !field.IsInitOnly).ToDictionary(field => field, field => field.GetValue(null));
        var lists = owners.SelectMany(type => type.GetFields(Hidden)).Where(field => field.IsInitOnly)
            .Select(field => field.GetValue(null)).OfType<IList>().ToDictionary(list => list, list => list.Cast<object>().ToArray());
        var types = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", Hidden).GetValue(null);
        var savedTypes = new Dictionary<string, Type>(types);
        FieldInfo assemblyCount = typeof(ReflectionUtil).GetField("_assemblyCount", Hidden);
        object savedCount = assemblyCount.GetValue(null);
        var savedObjects = UiGo.All.ToArray();
        string savedPath = UnityEngine.Application.dataPath;
        string temporary = Path.Combine(Path.GetTempPath(), "ifz-ui-lifecycle-" + Guid.NewGuid().ToString("N"));
        bool wasStarted = ZenjectExtensions.Installers.GameInitializer.IsGameStarted;
        try
        {
            MenuInject.RemoveAll(); NativeMount.Reset(); UiGo.All.Clear();
            var aliases = new Dictionary<string, Type> {
                { "UnityEngine.Object", typeof(EngineApi) }, { "UnityEngine.GameObject", typeof(UiGo) },
                { "UnityEngine.Transform", typeof(UiTransform) }, { "UnityEngine.RectTransform", typeof(UiRect) },
                { "UnityEngine.Canvas", typeof(Canvas) }, { "UnityEngine.UI.Image", typeof(Image) },
                { "UnityEngine.UI.Button", typeof(Button) }, { "TMPro.TextMeshProUGUI", typeof(Label) },
                { "TMPro.TMP_InputField", typeof(Input) }, { "UnityEngine.CanvasGroup", typeof(Group) },
                { "UnityEngine.UI.RectMask2D", typeof(Mask) }, { "UnityEngine.UI.GraphicRaycaster", typeof(Raycaster) },
                { "UI.EscMenu.MenuCanvas", typeof(TitleMenu) }, { "UI.EscMenu.MenuButton", typeof(NativeButton) },
                { "Language.LEManager", typeof(LanguageManager) },
                { "GameInput.MainMenuKeyboardController", typeof(TitleKeyboard) } };
            foreach (var pair in aliases) types[pair.Key] = pair.Value;
            assemblyCount.SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = false;
            var surface = new UiGo("native title", new[] { typeof(UiRect) });
            ((UiRect)surface.transform).sizeDelta = new UnityEngine.Vector2(1280, 900);
            var entry = new UiGo("native feedback", new[] { typeof(UiRect) });
            entry.transform.parent = surface.transform;
            var rect = (UiRect)entry.transform; rect.sizeDelta = new UnityEngine.Vector2(300, 60);
            rect.anchoredPosition = new UnityEngine.Vector2(20, -100);
            int nativeClicks = 0; Action<object> original = unused => nativeClicks++;
            var button = (NativeButton)entry.AddComponent(typeof(NativeButton));
            button.Initialize(entry, "native feedback", original);
            var menu = new TitleMenu(button, (UiRect)surface.transform);
            Directory.CreateDirectory(Path.Combine(temporary, "Game_Data"));
            Directory.CreateDirectory(Path.Combine(temporary, ModPackInfo.ConfigFolder));
            UnityEngine.Application.dataPath = Path.Combine(temporary, "Game_Data");
            File.WriteAllText(ModPackConfig.ConfigPath, "{\"Enabled\":false}");
            var startupConfig = new ModPackConfig();
            startupConfig.Update.Enabled = false;
            startupConfig.Telemetry.Enabled = false;
            startupConfig.Multiplayer.Enabled = false;
            var runner = new ModPackRunner();
            typeof(ModPackRunner).GetField("_config", Instance).SetValue(runner, startupConfig);
            // Prime framework assemblies loaded by unrelated startup modules before
            // installing the aliases; ReflectionUtil invalidates its cache on assembly load.
            MethodInfo applyAll = typeof(ModPackRunner).GetMethod("ApplyAll", Instance);
            applyAll.Invoke(runner, null);
            runner.Reload();
            foreach (var pair in aliases) types[pair.Key] = pair.Value;
            assemblyCount.SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
            typeof(ModPackRunner).GetField("_config", Instance).SetValue(runner, startupConfig);
            // ReflectionUtil clears its cache for each lazy assembly load, including
            // ones between two Harmony hooks. Keep our simulated Unity types available.
            AssemblyLoadEventHandler restoreAliases = delegate
            {
                lock (types)
                {
                    foreach (var pair in aliases) types[pair.Key] = pair.Value;
                    types["UI.Tooltips.WorkerTooltip"] = typeof(StartupWorkerTooltip);
                }
            };
            Func<MethodBase, Exception> oldFailure = HarmonyLib.Harmony.PatchFailure;
            Exception startupFailure = null;
            int startupHookFailures = 0, startupLogStart = UnityEngine.Debug.Messages.Count;
            try
            {
                AppDomain.CurrentDomain.AssemblyLoad += restoreAliases;
                restoreAliases(null, null);
                HarmonyLib.Harmony.PatchFailure = method =>
                {
                    if (method.DeclaringType != typeof(StartupTooltipBase)
                        && !(method.DeclaringType == typeof(Gameplay.Units.Spawning.SwarmSpawner)
                            && method.Name == "OnHourChanged")) return null;
                    startupHookFailures++;
                    return new InvalidOperationException("native " + method.DeclaringType.Name + " startup failure");
                };
                try { applyAll.Invoke(runner, null); }
                catch (TargetInvocationException e) { startupFailure = e.InnerException ?? e; }
                if (startupFailure == null) MenuInject.ShowPanelPostfix(menu);
                var startupEntry = TitleEntry(surface);
                check("UI startup: a failed mechanics hook is retired while combat and the title entry continue",
                    startupFailure == null && startupHookFailures == 3 && !GameplayPatches.Applied
                        && CombatPatches.Applied && MenuInject.Applied && startupEntry?.activeSelf == true
                        && startupEntry.GetComponentsInChildren(typeof(Label), false).OfType<Label>().Single().text == "联机模式"
                        && button.Caption == "native feedback" && ReferenceEquals(button.Listener, original) && entry.activeSelf,
                    "startup exception=" + (startupFailure == null ? "none" : startupFailure.ToString())
                        + " rejected=" + startupHookFailures + " gameplay=" + GameplayPatches.Applied
                        + " combat=" + CombatPatches.Applied + " applied=" + MenuInject.Applied
                        + " entry=" + startupEntry?.name
                        + " diagnostics=" + string.Join("; ", UnityEngine.Debug.Messages.Skip(startupLogStart)
                            .Where(line => line.Contains("menu ") || line.Contains("presentation patch"))));
            }
            finally
            {
                AppDomain.CurrentDomain.AssemblyLoad -= restoreAliases;
                HarmonyLib.Harmony.PatchFailure = oldFailure;
                types["UI.Tooltips.WorkerTooltip"] = null;
                runner.Reload();
                foreach (var pair in aliases) types[pair.Key] = pair.Value;
                assemblyCount.SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
            }
            FieldInfo tab = typeof(MenuInject).GetField("_selectedTitleTab", Hidden);
            tab.SetValue(null, Enum.Parse(tab.FieldType, "Host"));
            typeof(MenuInject).GetField("_root", Hidden).SetValue(null, null);
            int hooks = MenuInject.Apply(true);
            MenuInject.ShowPanelPostfix(menu); MenuInject.Show();
            var owned = TitleEntry(surface);
            bool active = hooks > 0 && owned?.activeSelf == true && MenuInject.PanelOpen
                && HarmonyLib.Harmony.CountFor("ifz.modpack.menu") >= 2;
            var root = typeof(MenuInject).GetField("_root", Hidden).GetValue(null) as UiGo;
            check("Full audit UI lifecycle: title lobby shares native sorting and input routing",
                root != null && ReferenceEquals(root.transform.parent, surface.transform)
                    && root.GetComponent(typeof(Canvas)) == null && root.GetComponent(typeof(Raycaster)) == null,
                "a nested high-order overlay would cover the native decision popup");

            var search = (Input)typeof(MenuInject).GetField("_searchField", Hidden).GetValue(null);
            search.text = "试验房间";
            int priorHooks = HarmonyLib.Harmony.CountFor("ifz.modpack.menu");
            MenuInject.Apply(true); MenuInject.InjectExisting();
            check("Full audit UI lifecycle: enabling network from the live lobby keeps its query and native input hooks",
                MenuInject.PanelOpen && ReferenceEquals(owned, TitleEntry(surface))
                    && (typeof(MenuInject).GetField("_searchField", Hidden).GetValue(null) as Input)?.text == "试验房间"
                    && priorHooks == HarmonyLib.Harmony.CountFor("ifz.modpack.menu"),
                "a settings reload during a join must leave the original search available on cancellation");

            new ModPackRunner().Reload();
            check("Full audit UI lifecycle: global disable restores the native title listener and label",
                active && ReferenceEquals(button.Listener, original) && button.Caption == "native feedback"
                    && entry.activeSelf && !owned.activeSelf && owned.transform.parent == null && !MenuInject.Applied,
                "precondition=" + active + " caption=" + button.Caption + " entryActive=" + owned?.activeSelf);
            check("Full audit UI lifecycle: global disable removes title keyboard hooks and hides its hit surface",
                HarmonyLib.Harmony.CountFor("ifz.modpack.menu") == 0 && !MenuInject.PanelOpen
                    && !ReferenceEquals(root, null) && !root.activeSelf,
                "hooks=" + HarmonyLib.Harmony.CountFor("ifz.modpack.menu") + " panelOpen=" + MenuInject.PanelOpen
                    + " rootActiveSelf=" + (ReferenceEquals(root, null) ? "missing" : root.activeSelf.ToString()));
            check("Full audit UI lifecycle: unloading title UI preserves native button geometry",
                rect.sizeDelta.x == 300 && rect.sizeDelta.y == 60
                    && rect.anchoredPosition.x == 20 && rect.anchoredPosition.y == -100,
                "native prefab position and dimensions must remain owned by the game");

            MenuInject.Apply(true); MenuInject.ShowPanelPostfix(menu); MenuInject.Show();
            bool restarted = TitleEntry(surface)?.activeSelf == true && MenuInject.PanelOpen;
            MenuInject.RemoveAll();
            button.Listener?.Invoke(null);
            check("Full audit UI lifecycle: title UI can reapply and return the original action once",
                restarted && ReferenceEquals(button.Listener, original) && nativeClicks == 1 && !MenuInject.PanelOpen,
                "restarted=" + restarted + " nativeClicks=" + nativeClicks);
            MenuInject.Apply(true); MenuInject.ShowPanelPostfix(menu);
            Action<object> replacement = unused => nativeClicks += 10;
            button.AddClickListener(replacement);
            MenuInject.RemoveAll();
            check("Full audit UI lifecycle: title cleanup preserves a listener replaced by another owner",
                ReferenceEquals(button.Listener, replacement),
                "the saved native listener may only replace our own still-current delegate");

            var list = new UiGo("MenuButtonsList", new[] { typeof(UiRect) });
            list.transform.parent = surface.transform;
            int mapOpens = 0, reports = 0;
            var newGame = new UiGo("NewGameBtn", new[] { typeof(UiRect) });
            newGame.transform.parent = list.transform;
            var solo = (NativeButton)newGame.AddComponent(typeof(NativeButton));
            solo.Initialize(newGame, "新游戏", unused => mapOpens++);
            var slot = new UiGo("BugReportBtn", new[] { typeof(UiRect) });
            slot.transform.parent = list.transform;
            var native = (NativeButton)slot.AddComponent(typeof(NativeButton));
            Action<object> report = unused => reports++;
            native.Initialize(slot, "反馈", report);
            entry.transform.parent = list.transform;
            var title = new TitleMenu(button, (UiRect)surface.transform, native, solo);
            MenuInject.Apply(true);
            title.ShowPanel(); MenuInject.ShowPanelPostfix(title);
            var borrowedClick = native.Listener;
            solo.Press();
            bool soloOnly = mapOpens == 1 && !MenuInject.PanelOpen;
            title.ShowPanel(); MenuInject.ShowPanelPostfix(title);
            MenuInject.ShowPanelPostfix(title);
            MenuInject.TickPlace(); MenuInject.TickPlace();
            check("Title entry: returning from city selection reuses the original hidden menu row exactly once",
                soloOnly && slot.activeInHierarchy && native.Caption == "联机模式" && list.transform.childCount == 3
                    && list.transform.GetChild(1) == slot.transform && ReferenceEquals(native.Listener, borrowedClick)
                    && ReferenceEquals(button.Listener, replacement) && solo.Caption == "新游戏",
                "caption=" + native.Caption + " active=" + slot.activeSelf + " rows=" + list.transform.childCount);
            native.Caption = "Report a bug";
            LanguageManager.Change();
            native.Press();
            bool opened = MenuInject.PanelOpen;
            MenuInject.Hide();
            check("Title entry: the native row opens only multiplayer after localization and releases its highlight",
                opened && !MenuInject.PanelOpen && !native.Clicked && native.Caption == "联机模式" && reports == 0 && mapOpens == 1,
                "opened=" + opened + " caption=" + native.Caption + " reports=" + reports);
            MenuInject.RemoveAll();
            bool restored = !slot.activeSelf && ReferenceEquals(native.Listener, report) && native.Caption == "Report a bug";
            slot.SetActive(true);
            borrowedClick?.Invoke(null);
            check("Title entry: unload returns the localized hidden row and retires the old click",
                restored && !MenuInject.PanelOpen && reports == 0, "restored=" + restored + " reports=" + reports);
        }
        finally
        {
            MenuInject.RemoveAll(); NetDiscovery.Reset();
            UnityEngine.Application.dataPath = savedPath;
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = wasStarted;
            foreach (var pair in saved) pair.Key.SetValue(null, pair.Value);
            foreach (var pair in lists)
            {
                if (pair.Key.IsFixedSize) for (int i = 0; i < pair.Value.Length; i++) pair.Key[i] = pair.Value[i];
                else { pair.Key.Clear(); foreach (object value in pair.Value) pair.Key.Add(value); }
            }
            types.Clear(); foreach (var pair in savedTypes) types[pair.Key] = pair.Value;
            assemblyCount.SetValue(null, savedCount);
            UiGo.All.Clear(); UiGo.All.AddRange(savedObjects);
            if (Directory.Exists(temporary)) Directory.Delete(temporary, true);
        }
    }
}
