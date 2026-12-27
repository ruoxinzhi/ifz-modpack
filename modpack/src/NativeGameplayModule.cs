using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>Object-bound additions to the game's squad and structure panels.</summary>
    public static class NativeGameplayModule
    {
        private const string HarmonyId = "ifz.modpack.gameplay-module";
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private sealed class Module
        {
            internal object Target;
            internal bool Squad, Retired;
            internal int BuildAttempts;
            internal NativeGameplayUi.Flow Flow;
            internal object Summary, First, Second;
            internal string LastSummary;
            internal float SummaryWidth, SummaryHeight;
        }
        private static ConditionalWeakTable<object, Module> _modules = new ConditionalWeakTable<object, Module>();
        private static readonly List<WeakReference> Panels = new List<WeakReference>();
        private static float _refreshAt;
        private static bool _installed;

        public static Func<object, string> SquadSummary;
        internal static Func<object, string> SquadPreview;
        internal static Func<object, int> DeploymentState;
        internal static Action<object, byte> CancelDeployment;
        public static Action OpenColony, Repair;
        public static Func<object, bool> CanControl;
        public static Func<bool> CanSubmit;
        internal static Func<object, bool> ShowStructureModule;
        internal static Action<object, object> RefreshStructurePanel;

        public static int Apply()
        {
            ClearModules();
            Harmony.UnpatchAll(HarmonyId);
            int count = 0;
            try
            {
                Type squad = ReflectionUtil.FindType("UI.InfoPanels.SquadPanelInfo");
                Type structure = ReflectionUtil.FindType("UI.InfoPanels.NewStructurePanelInfo");
                count += Patch(squad, "SetSquad", "SquadPreparedPostfix");
                count += Patch(structure, "PreparePanel", "StructurePreparedPostfix");
                count += Patch(squad, "ClosePanel", "PanelClosedPostfix");
                count += Patch(structure, "ClosePanel", "PanelClosedPostfix");
                NativeGameplayPlacement.Apply();
                _installed = count > 0;
                return count;
            }
            catch (Exception e)
            {
                Harmony.UnpatchAll(HarmonyId);
                _installed = false;
                ModPackLog.Warn("native gameplay module bind: " + ModPackLog.Detail(e));
                return 0;
            }
        }

        private static int Patch(Type type, string method, string hook)
        {
            MethodInfo original = type == null ? null : type.GetMethod(method, Instance | BindingFlags.DeclaredOnly);
            if (original == null) return 0;
            Harmony.Patch(original, null, new HarmonyMethod(typeof(NativeGameplayModule).GetMethod(hook)));
            return 1;
        }

        public static void SquadPreparedPostfix(object __instance, object __0)
        { Bind(__instance, __0, true); }

        public static void StructurePreparedPostfix(object __instance, object __0)
        { Bind(__instance, __0, false); }

        private static object BoundTarget(object panel, bool squad)
        { return GameBridge.Member(panel, squad ? "Squad" : "Structure"); }

        private static bool Open(object panel)
        {
            if (!NativeMount.Alive(panel) || Equals(GameBridge.Member(panel, "IsPanelClose"), true)) return false;
            object go = GameBridge.Member(panel, "gameObject");
            return NativeMount.Alive(go) && !Equals(GameBridge.Member(go, "activeInHierarchy"), false);
        }

        private static void Bind(object panel, object target, bool squad)
        {
            PanelClosedPostfix(panel);
            if (!_installed || !NativeMount.Alive(panel) || !NativeMount.Alive(target)) return;
            var module = new Module { Target = target, Squad = squad };
            _modules.Add(panel, module);
            Panels.Add(new WeakReference(panel));
            UpdatePanel(panel, module);
        }

        private static void UpdatePanel(object panel, Module module)
        {
            // A claim or a seat snapshot can arrive after PreparePanel. Keep the binding, not the controls.
            if (!module.Squad)
            {
                RefreshStructurePanel?.Invoke(panel, module.Target);
                if (!Allowed(module))
                {
                    module.BuildAttempts = 0;
                    if (module.Flow != null)
                    {
                        ReleaseControls(module);
                        NativeGameplayUi.Rebuild(panel, GameBridge.Member(panel, "gameObject"));
                    }
                    return;
                }
            }
            if (module.Flow == null) Build(panel, module);
            else Refresh(panel, module);
        }

        private static void Build(object panel, Module module)
        {
            if (module.Flow != null || module.Retired || module.BuildAttempts >= 3) return;
            module.BuildAttempts++;
            object header = GameBridge.Member(panel, "header");
            module.Flow = NativeGameplayUi.Mount(header, "IFZ.ModPack.Gameplay", module.Squad ? 84f : 64f, panel);
            if (module.Flow == null) return;
            module.LastSummary = null;
            try
            {
                if (module.Squad)
                {
                    module.SummaryHeight = 40f;
                    module.Summary = module.Flow.Label("", 14, module.SummaryHeight);
                    object row = module.Flow.Row(30f);
                    module.First = module.Flow.Button(row, "诱饵", () => BeginPlacement(panel, module, 0));
                    module.Second = module.Flow.Button(row, "布雷", () => BeginPlacement(panel, module, 1));
                    module.Flow.Button(row, "详情", delegate
                    {
                        if (!Current(panel, module)) return;
                        DecisionPanel.ShowMessage(Summary(module), "小队战术状态", "知道了", null);
                    });
                }
                else
                {
                    module.Summary = module.Flow.Label("我的基地", 14, 20f);
                    object row = module.Flow.Row(30f);
                    module.First = module.Flow.Button(row, "基地管理", delegate
                    {
                        if (Current(panel, module) && Allowed(module) && OpenColony != null) OpenColony();
                    });
                    module.Second = module.Flow.Button(row, "维修全基地", () => Submit(panel, module, "repair"));
                }
                Refresh(panel, module, true);
                NativeGameplayUi.Rebuild(panel, module.Flow.Root);
            }
            catch (Exception e)
            {
                module.Flow.Dispose(); module.Flow = null;
                ModPackLog.Warn("native gameplay module create: " + ModPackLog.Detail(e));
            }
        }

        private static bool Bound(object panel, Module module)
        {
            // Native UI layers hide bound panels without invoking ClosePanel.
            Module actual;
            return !module.Retired && _modules.TryGetValue(panel, out actual) && ReferenceEquals(actual, module)
                && NativeMount.Alive(panel) && NativeMount.Alive(module.Target)
                && ReferenceEquals(BoundTarget(panel, module.Squad), module.Target);
        }

        private static bool Current(object panel, Module module)
        { return Bound(panel, module) && Open(panel); }

        private static bool Allowed(Module module)
        {
            Func<object, bool> check = module.Squad ? CanControl : ShowStructureModule;
            return check != null && check(module.Target);
        }

        private static bool Ready()
        { return CanSubmit != null && CanSubmit() && !DecisionPanel.InputBlocked; }

        private static void Submit(object panel, Module module, string action)
        {
            if (!Current(panel, module)) return;
            if (!Allowed(module) || !Ready())
            {
                Refresh(panel, module);
                return;
            }
            try
            {
                if (!module.Squad && Repair != null) Repair();
                if (Current(panel, module)) Refresh(panel, module);
            }
            catch (Exception e)
            {
                ModPackLog.Warn("native gameplay module action: " + ModPackLog.Detail(e));
                DecisionPanel.ShowMessage("操作未能完成，请核对当前结果后重试。", "操作结果", "知道了", null);
            }
        }

        private static void BeginPlacement(object panel, Module module, byte action)
        {
            if (!Current(panel, module)) return;
            if (!Allowed(module) || !Ready())
            {
                Refresh(panel, module);
                return;
            }
            int deployment = DeploymentState == null ? GameplayPresentation.DeploymentNone
                : DeploymentState(module.Target);
            if (deployment == (action == 1 ? GameplayPresentation.DeploymentMine : GameplayPresentation.DeploymentDecoy))
            {
                Action<object, byte> cancel = CancelDeployment;
                if (cancel != null)
                    cancel(module.Target, action);
                if (Current(panel, module)) Refresh(panel, module);
                return;
            }
            if (deployment != GameplayPresentation.DeploymentNone)
            {
                Refresh(panel, module);
                return;
            }
            if (NativeGameplayPlacement.Active && ReferenceEquals(NativeGameplayPlacement.Target, module.Target)
                && NativeGameplayPlacement.Action == action)
            {
                NativeGameplayPlacement.Cancel("已取消地图选点。");
                return;
            }
            if (action == 0 && NativeGameplayPlacement.HasActiveDecoyFor != null
                && NativeGameplayPlacement.HasActiveDecoyFor(module.Target))
            {
                if (NativeGameplayPlacement.CancelDecoy != null)
                    NativeGameplayPlacement.CancelDecoy(module.Target);
                return;
            }
            if (!NativeGameplayPlacement.Begin(module.Target, action,
                () => Current(panel, module), () => Refresh(panel, module)))
                Refresh(panel, module);
        }

        private static string Summary(Module module)
        {
            string facts = SquadSummary == null ? null : SquadSummary(module.Target);
            if (string.IsNullOrEmpty(facts))
                facts = (GameBridge.Member(module.Target, "GroupName") as string ?? "当前小队")
                    + "\n布雷：" + MinefieldControl.CostAmmo.ToString("0.#", CultureInfo.InvariantCulture)
                    + "发弹药，布防" + MinefieldControl.ArmSeconds.ToString("0.#", CultureInfo.InvariantCulture) + "秒。";
            if (!Allowed(module)) facts += "\n无法下达命令：这支小队不属于你的基地。";
            else if (!Ready()) facts += "\n等待同步或当前操作结束。";
            return facts;
        }

        private static void Refresh(object panel, Module module, bool building = false)
        {
            if (!Current(panel, module) || module.Flow == null) return;
            bool allowed = Allowed(module), ready = Ready();
            if (module.Squad)
            {
                int deployment = DeploymentState == null ? GameplayPresentation.DeploymentNone
                    : DeploymentState(module.Target);
                // Keep both actions visible. The full text is available in Details.
                string summary;
                object rect = GameBridge.Member(GameBridge.Member(module.Flow.Root, "transform"), "rect");
                float width = NativeTypography.Number(GameBridge.Member(rect, "width")) - 20f;
                if (!allowed) summary = "无法操作：这不是你基地的小队。";
                else if (!ready)
                {
                    string name = GameBridge.Member(module.Target, "GroupName") as string;
                    string preview = SquadPreview == null ? null : SquadPreview(module.Target);
                    summary = string.IsNullOrEmpty(name) ? "当前小队" : name.Replace('\r', ' ').Replace('\n', ' ');
                    if (!string.IsNullOrEmpty(preview)) summary += "\n" + preview;
                    summary += "\n等待同步或当前操作结束。";
                }
                else summary = SquadPreview == null ? Summary(module) : SquadPreview(module.Target);
                if (ready)
                {
                    if ((deployment == GameplayPresentation.DeploymentDecoy
                         || deployment == GameplayPresentation.DeploymentMine)
                        && summary.IndexOf("正在前往", StringComparison.Ordinal) < 0)
                        summary += "\n正在前往" + (deployment == GameplayPresentation.DeploymentMine ? "布雷" : "诱饵")
                            + "点；抵达前不扣弹药。";
                }
                string prompt = NativeGameplayPlacement.PromptFor(module.Target);
                if (!string.IsNullOrEmpty(prompt)) summary += "\n" + prompt;
                string hookProblem = NativeGameplayPlacement.HookProblem;
                if (allowed && ready && !string.IsNullOrEmpty(hookProblem)) summary += "\n" + hookProblem;
                if (summary != module.LastSummary || Math.Abs(width - module.SummaryWidth) > .5f)
                {
                    module.LastSummary = summary;
                    module.SummaryWidth = width;
                    if (allowed && !ready && width > 0f)
                    {
                        int end = summary.IndexOf('\n');
                        summary = NativeGameplayUi.FitLine(module.Summary, summary.Substring(0, end), width, 20f) + summary.Substring(end);
                    }
                    NativeSkin.Set(module.Summary, "text", summary);
                    float height = NativeGameplayUi.SummaryHeight(module.Summary, summary, width);
                    if (height != module.SummaryHeight)
                    {
                        module.SummaryHeight = height;
                        module.Flow.ResizeSummary(module.Summary, height);
                        if (!building) NativeGameplayUi.Rebuild(panel, module.Flow.Root);
                    }
                }
                bool inputReady = NativeGameplayPlacement.InputAvailable && NativeGameplayPlacement.Submit != null;
                bool pendingDecoy = deployment == GameplayPresentation.DeploymentDecoy;
                bool pendingMine = deployment == GameplayPresentation.DeploymentMine;
                bool deploymentIdle = deployment == GameplayPresentation.DeploymentNone;
                NativeButtonState.SetEnabled(module.First,
                    allowed && ready && (pendingDecoy || deploymentIdle && inputReady));
                NativeButtonState.SetEnabled(module.Second,
                    allowed && ready && (pendingMine || deploymentIdle && inputReady));
                bool placingDecoy = NativeGameplayPlacement.Active
                    && ReferenceEquals(NativeGameplayPlacement.Target, module.Target)
                    && NativeGameplayPlacement.Action == 0;
                bool placingMine = NativeGameplayPlacement.Active
                    && ReferenceEquals(NativeGameplayPlacement.Target, module.Target)
                    && NativeGameplayPlacement.Action == 1;
                bool activeDecoy = NativeGameplayPlacement.HasActiveDecoyFor != null
                    && NativeGameplayPlacement.HasActiveDecoyFor(module.Target);
                module.Flow.Caption(module.First, placingDecoy ? "取消选点"
                    : pendingDecoy ? "取消前往" : activeDecoy ? "取消诱饵" : "诱饵");
                module.Flow.Caption(module.Second, placingMine ? "取消选点"
                    : pendingMine ? "取消前往" : "布雷");
                NativeButtonState.SetSelected(module.First, placingDecoy || pendingDecoy || activeDecoy);
                NativeButtonState.SetSelected(module.Second, placingMine || pendingMine);
            }
            else
            {
                string summary = !ready ? "正在同步，请稍后再试。" : "我的基地";
                if (summary != module.LastSummary)
                { NativeSkin.Set(module.Summary, "text", summary); module.LastSummary = summary; }
                NativeButtonState.SetEnabled(module.First, allowed && OpenColony != null && !DecisionPanel.InputBlocked);
                NativeButtonState.SetEnabled(module.Second, allowed && ready && Repair != null);
            }
        }

        private static void ReleaseControls(Module module)
        {
            if (module.Flow != null) module.Flow.Dispose();
            module.Flow = null; module.Summary = module.First = module.Second = null;
        }

        public static void PanelClosedPostfix(object __instance)
        {
            Module module;
            if (__instance == null || !_modules.TryGetValue(__instance, out module)) return;
            if (module.Squad && ReferenceEquals(NativeGameplayPlacement.Target, module.Target))
                NativeGameplayPlacement.Cancel();
            module.Retired = true;
            _modules.Remove(__instance);
            ReleaseControls(module);
            module.Target = null;
            // Tick walks this list backwards. Other destroyed panels still need their own cleanup.
            Panels.RemoveAll(reference => ReferenceEquals(reference.Target, __instance));
        }

        public static void Tick()
        {
            NativeGameplayPlacement.Tick();
            if (!_installed || Time.unscaledTime < _refreshAt) return;
            _refreshAt = Time.unscaledTime + .5f;
            for (int i = Panels.Count - 1; i >= 0; i--)
            {
                object panel = Panels[i].Target;
                Module module;
                if (!NativeMount.Alive(panel))
                { Panels.RemoveAt(i); if (panel != null) PanelClosedPostfix(panel); continue; }
                if (!_modules.TryGetValue(panel, out module)) { Panels.RemoveAt(i); continue; }
                if (!Bound(panel, module)) { PanelClosedPostfix(panel); continue; }
                if (!Open(panel)) continue;
                try { UpdatePanel(panel, module); }
                catch (Exception e) { ModPackLog.VerboseInfo("native gameplay module refresh: " + ModPackLog.Detail(e)); }
            }
        }

        private static void ClearModules()
        {
            while (Panels.Count > 0)
            {
                object panel = Panels[Panels.Count - 1].Target;
                Panels.RemoveAt(Panels.Count - 1);
                if (panel != null) PanelClosedPostfix(panel);
            }
            _modules = new ConditionalWeakTable<object, Module>(); _refreshAt = 0f;
        }

        public static void RemoveAll()
        {
            _installed = false;
            ClearModules();
            Harmony.UnpatchAll(HarmonyId);
            NativeGameplayPlacement.RemoveAll();
            SquadSummary = SquadPreview = null; OpenColony = Repair = null;
            DeploymentState = null; CancelDeployment = null;
            CanControl = null; CanSubmit = null; ShowStructureModule = null; RefreshStructurePanel = null;
        }
    }

    /// <summary>Small owned rows which participate in the native panel's existing layout.</summary>
    internal static class NativeGameplayUi
    {
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        internal sealed class Flow : IDisposable
        {
            internal object Root, Source, ButtonSource, ButtonText;
            internal bool Retired;
            private readonly List<Action> _unbind = new List<Action>();
            private readonly Dictionary<object, object> _captions = new Dictionary<object, object>();
            internal object Label(string text, int size, float height, object parent = null)
            {
                object go = New("Label", parent ?? Root);
                object label = Add(go, "TMPro.TextMeshProUGUI");
                if (label == null) throw new InvalidOperationException("native TMP label is unavailable");
                object source = parent != null && NativeMount.Alive(ButtonText) ? ButtonText : Source;
                object font = GameBridge.Member(source, "font");
                if (NativeMount.Alive(font) && NativeSkin.Set(label, "font", font))
                {
                    object material = GameBridge.Member(source, "fontSharedMaterial");
                    if (NativeMount.Alive(material)) NativeSkin.Set(label, "fontSharedMaterial", material);
                }
                else NativeSkin.SkinLabel(label);
                // DialogueCloudAnimator fades the native subtitle to zero alpha between transmissions.
                object color = GameBridge.Member(source, "color"), alpha = GameBridge.Member(color, "a");
                if (color != null && (alpha == null || NativeTypography.Number(alpha) >= .99f)) NativeSkin.Set(label, "color", color);
                else NativeSkin.SkinTextColor(label);
                NativeSkin.Set(label, "text", text); NativeSkin.Set(label, "fontSize", (float)size);
                NativeSkin.Set(label, "richText", false); NativeSkin.Set(label, "raycastTarget", false);
                NativeSkin.Set(label, "enableWordWrapping", true);
                NativeSkin.SetEnum(label, "overflowMode", "Ellipsis");
                NativeSkin.SetEnum(label, "alignment", "TopLeft");
                Element(go, height);
                return label;
            }

            internal object Row(float height)
            {
                object go = New("Actions", Root);
                object layout = Add(go, "UnityEngine.UI.HorizontalLayoutGroup");
                ConfigureLayout(layout, 6f);
                Element(go, height);
                return go;
            }

            internal void ResizeSummary(object label, float height)
            {
                // The action row, spacing and vertical insets stay fixed in the native layout.
                float total = height + 30f + 4f + 10f;
                SetHeight(NativeSkin.ComponentOf(GameBridge.Member(label, "gameObject"), "UnityEngine.UI.LayoutElement"), height);
                SetHeight(NativeSkin.ComponentOf(Root, "UnityEngine.UI.LayoutElement"), total);
                object rect = Transform(Root), delta = GameBridge.Member(rect, "sizeDelta");
                if (NativeSkin.Set(delta, "y", total)) NativeSkin.Set(rect, "sizeDelta", delta);
            }

            internal object Button(object row, string caption, Action run)
            {
                object go = New("Button", row);
                object image = Add(go, "UnityEngine.UI.Image");
                if (!NativeSkin.SkinButtonImage(image))
                    NativeSkin.Set(image, "color", new Color(.184f, .235f, .243f, 1f));
                object button = Add(go, "UnityEngine.UI.Button");
                NativeSkin.Set(button, "targetGraphic", image);
                Element(go, 30f);
                object label = Label(caption, 14, 28f, go);
                object labelRect = Transform(GameBridge.Member(label, "gameObject"));
                NativeSkin.Set(labelRect, "anchorMin", Vec2(0f, 0f));
                NativeSkin.Set(labelRect, "anchorMax", Vec2(1f, 1f));
                NativeSkin.Set(labelRect, "sizeDelta", Vec2(-12f, -4f));
                NativeSkin.Set(labelRect, "anchoredPosition", Vec2(0f, 0f));
                NativeSkin.Set(label, "enableWordWrapping", false);
                NativeSkin.SetEnum(label, "alignment", "Center");
                object click = GameBridge.Member(button, "onClick");
                MethodInfo add = click == null ? null : click.GetType().GetMethod("AddListener");
                if (add == null) throw new InvalidOperationException("native Button click is unavailable");
                Action action = delegate
                {
                    if (Retired || !NativeMount.Alive(Root) || Equals(GameBridge.Member(Root, "activeInHierarchy"), false)
                        || Equals(GameBridge.Member(button, "interactable"), false) || DecisionPanel.InputBlocked) return;
                    try { if (run != null) run(); }
                    catch (Exception e)
                    {
                        ModPackLog.Warn("native gameplay control: " + ModPackLog.Detail(e));
                        DecisionPanel.ShowMessage("操作未能完成，请从当前入口重试。", "操作结果", "知道了", null);
                    }
                };
                Delegate listener = Delegate.CreateDelegate(add.GetParameters()[0].ParameterType, action.Target, action.Method);
                add.Invoke(click, new object[] { listener });
                MethodInfo remove = click.GetType().GetMethod("RemoveListener");
                if (remove != null) _unbind.Add(() => remove.Invoke(click, new object[] { listener }));
                NativeButtonState.BindLocal(button, image, label, ButtonSource);
                _captions[button] = label;
                return button;
            }

            internal void Caption(object button, string text)
            {
                object label;
                if (!_captions.TryGetValue(button, out label) || Equals(GameBridge.Member(label, "text"), text)) return;
                NativeSkin.Set(label, "text", text);
            }

            public void Dispose()
            {
                if (Retired) return;
                Retired = true;
                foreach (Action remove in _unbind)
                    try { remove(); } catch (Exception e) { ModPackLog.VerboseInfo("native row listener release: " + ModPackLog.Detail(e)); }
                _unbind.Clear();
                _captions.Clear();
                try { ReleaseFocus(Root); }
                finally { Retire(Root); }
                Root = Source = ButtonSource = ButtonText = null;
            }
        }

        internal static Flow Mount(object header, string name, float height, object panel = null)
        {
            object anchor = Transform(GameBridge.Member(header, "gameObject")) ?? GameBridge.Member(header, "transform");
            object parent = GameBridge.Member(anchor, "parent");
            for (int depth = 0; depth < 5 && NativeMount.Alive(parent); depth++)
            {
                object layout = NativeSkin.ComponentOf(parent, "UnityEngine.UI.VerticalLayoutGroup");
                if (layout != null && !Equals(GameBridge.Member(layout, "enabled"), false))
                {
                    // Each panel owns its own native controls, including inactive templates. Borrow only visuals.
                    object creation = GameBridge.Member(panel, "createSquadPanel");
                    object setup = GameBridge.Member(panel, "setupHqPanel");
                    object address = GameBridge.Member(GameBridge.Member(panel, "footer"), "addressLabel");
                    var flow = new Flow
                    {
                        Source = GameBridge.Member(panel, "seatsCountLabel") ?? GameBridge.Member(address, "textLabel") ?? HeaderLabel(header),
                        ButtonSource = GameBridge.Member(creation, "newSquadButton") ?? GameBridge.Member(setup, "setupHqButton")
                            ?? GameBridge.Member(header, "helpBtn"),
                        ButtonText = GameBridge.Member(creation, "_buttonText")
                    };
                    try
                    {
                        flow.Root = New(name, parent);
                        Surface(flow.Root, GameBridge.Member(header, "gameObject"));
                        Element(flow.Root, height);
                        object rect = Transform(flow.Root);
                        float width = NativeTypography.Number(GameBridge.Member(GameBridge.Member(parent, "rect"), "width"));
                        NativeSkin.Set(rect, "sizeDelta", Vec2(width, height));
                        MethodInfo getIndex = anchor.GetType().GetMethod("GetSiblingIndex", Type.EmptyTypes);
                        MethodInfo setIndex = rect.GetType().GetMethod("SetSiblingIndex", new[] { typeof(int) });
                        if (getIndex != null && setIndex != null)
                            setIndex.Invoke(rect, new object[] { (int)getIndex.Invoke(anchor, null) + 1 });
                        return flow;
                    }
                    catch (Exception e)
                    {
                        flow.Dispose();
                        ModPackLog.VerboseInfo("native row mount: " + ModPackLog.Detail(e));
                        return null;
                    }
                }
                anchor = parent;
                parent = GameBridge.Member(parent, "parent");
            }
            return null;
        }

        internal static Flow Floating(object parent, object label, string name, float width, float height)
        {
            var flow = new Flow { Source = label };
            try
            {
                flow.Root = New(name, parent);
                NativeSkin.Set(Add(flow.Root, "UnityEngine.UI.LayoutElement"), "ignoreLayout", true);
                Surface(flow.Root);
                NativeSkin.Set(Transform(flow.Root), "sizeDelta", Vec2(width, height));
                return flow;
            }
            catch (Exception e)
            {
                flow.Dispose();
                ModPackLog.Warn("native HUD row create: " + ModPackLog.Detail(e));
                return null;
            }
        }

        private static void Surface(object root, object header = null)
        {
            object hit = Add(root, "UnityEngine.UI.Image");
            if (header == null || !NativeSkin.SkinLocalPanel(hit, header) && !NativeSkin.SkinPanelImage(hit))
                NativeSkin.Set(hit, "color", new Color(0f, 0f, 0f, 0f));
            NativeSkin.Set(hit, "raycastTarget", true);
            object blocker = Add(root, "CameraMovementBlockerUI");
            if (blocker != null)
                foreach (string name in new[] { "disableZoomOnPointerHover", "disableMovementMouseOnPointerHover" })
                {
                    FieldInfo field = blocker.GetType().GetField(name, Instance);
                    if (field != null && field.FieldType == typeof(bool)) field.SetValue(blocker, true);
                }
            object layout = Add(root, "UnityEngine.UI.VerticalLayoutGroup");
            ConfigureLayout(layout, 4f);
            if (header != null)
            {
                Type padding = ReflectionUtil.FindType("UnityEngine.RectOffset");
                if (padding != null) NativeSkin.Set(layout, "padding", Activator.CreateInstance(padding, new object[] { 10, 10, 5, 5 }));
            }
        }

        internal static Flow Identity(object header, string text, Func<bool> current)
        {
            Flow flow = Mount(header, "IFZ.ModPack.Identity", 64f);
            if (flow == null) return null;
            try
            {
                int newline = text.IndexOf('\n');
                flow.Label(newline < 0 ? text : text.Substring(newline + 1), 12, 20f);
                object row = flow.Row(30f);
                flow.Button(row, "玩家身份", delegate
                {
                    if (current != null && !current()) return;
                    DecisionPanel.ShowMessage(text, "玩家身份", "知道了", null);
                });
                return flow;
            }
            catch (Exception e)
            {
                flow.Dispose();
                ModPackLog.Warn("native identity row: " + ModPackLog.Detail(e));
                return null;
            }
        }

        private static object HeaderLabel(object header)
        {
            object switcher = GameBridge.Member(header, "inputFieldSwitchComponent");
            return GameBridge.Member(GameBridge.Member(switcher, "InputField"), "textComponent");
        }

        private static object Transform(object go)
        { return GameBridge.Member(go, "transform"); }

        internal static object New(string name, object parent)
        {
            Type go = ReflectionUtil.FindType("UnityEngine.GameObject"), rect = ReflectionUtil.FindType("UnityEngine.RectTransform");
            if (go == null || rect == null) throw new InvalidOperationException("native RectTransform is unavailable");
            object created = Activator.CreateInstance(go, new object[] { name, new[] { rect } });
            object parentTransform = Transform(parent) ?? parent;
            object transform = Transform(created);
            MethodInfo setParent = transform.GetType().GetMethod("SetParent", new[] { parentTransform.GetType(), typeof(bool) });
            if (setParent == null)
                foreach (MethodInfo candidate in transform.GetType().GetMethods(Instance))
                    if (candidate.Name == "SetParent" && candidate.GetParameters().Length == 2
                        && candidate.GetParameters()[0].ParameterType.IsInstanceOfType(parentTransform))
                    { setParent = candidate; break; }
            if (setParent == null) throw new InvalidOperationException("native transform parenting is unavailable");
            setParent.Invoke(transform, new object[] { parentTransform, false });
            NativeSkin.Set(transform, "localScale", new Vector3(1f, 1f, 1f));
            return created;
        }

        internal static object Add(object go, string type)
        {
            Type component = ReflectionUtil.FindType(type);
            MethodInfo add = go == null ? null : go.GetType().GetMethod("AddComponent", new[] { typeof(Type) });
            return component == null || add == null ? null : add.Invoke(go, new object[] { component });
        }

        private static void ConfigureLayout(object layout, float spacing)
        {
            NativeSkin.Set(layout, "spacing", spacing);
            NativeSkin.Set(layout, "childControlWidth", true); NativeSkin.Set(layout, "childControlHeight", true);
            NativeSkin.Set(layout, "childForceExpandWidth", true); NativeSkin.Set(layout, "childForceExpandHeight", false);
        }

        private static void Element(object go, float height)
        {
            object element = Add(go, "UnityEngine.UI.LayoutElement");
            SetHeight(element, height);
            NativeSkin.Set(element, "flexibleHeight", 0f); NativeSkin.Set(element, "minWidth", 0f);
            NativeSkin.Set(element, "flexibleWidth", 1f);
        }

        private static void SetHeight(object element, float height)
        {
            NativeSkin.Set(element, "minHeight", height);
            NativeSkin.Set(element, "preferredHeight", height);
        }

        private static object Vec2(float x, float y)
        {
            Type type = ReflectionUtil.FindType("UnityEngine.Vector2");
            return type == null ? null : Activator.CreateInstance(type, new object[] { x, y });
        }

        internal static void Rebuild(object panel, object root)
        {
            MethodInfo rebuild = panel == null ? null : panel.GetType().GetMethod("RebuildLayout", Instance, null, Type.EmptyTypes, null);
            if (rebuild != null) rebuild.Invoke(panel, null);
            Type type = ReflectionUtil.FindType("UnityEngine.UI.LayoutRebuilder"), rect = ReflectionUtil.FindType("UnityEngine.RectTransform");
            MethodInfo force = type == null || rect == null ? null : type.GetMethod("MarkLayoutForRebuild", new[] { rect });
            object transform = Transform(root);
            if (force != null && rect.IsInstanceOfType(transform)) force.Invoke(null, new[] { transform });
        }

        internal static void ReleaseFocus(object root)
        {
            Type type = ReflectionUtil.FindType("UnityEngine.EventSystems.EventSystem");
            object system = type == null ? null : type.GetProperty("current", BindingFlags.Static | BindingFlags.Public)?.GetValue(null, null);
            object selected = GameBridge.Member(system, "currentSelectedGameObject");
            object own = Transform(root);
            for (object node = Transform(selected); node != null; node = GameBridge.Member(node, "parent"))
                if (ReferenceEquals(node, own))
                {
                    Type go = ReflectionUtil.FindType("UnityEngine.GameObject");
                    MethodInfo set = system.GetType().GetMethod("SetSelectedGameObject", new[] { go });
                    if (set != null) set.Invoke(system, new object[] { null });
                    return;
                }
        }

        private static void Retire(object go)
        {
            if (!NativeMount.Alive(go)) return;
            MethodInfo active = go.GetType().GetMethod("SetActive", new[] { typeof(bool) });
            if (active != null) active.Invoke(go, new object[] { false });
            object transform = Transform(go);
            MethodInfo setParent = transform == null ? null : transform.GetType().GetMethod("SetParent",
                new[] { ReflectionUtil.FindType("UnityEngine.Transform") ?? transform.GetType().BaseType, typeof(bool) });
            if (setParent != null) setParent.Invoke(transform, new object[] { null, false });
            Type obj = ReflectionUtil.FindType("UnityEngine.Object");
            MethodInfo destroy = obj == null ? null : obj.GetMethod("Destroy", new[] { obj });
            if (destroy != null && obj.IsInstanceOfType(go)) destroy.Invoke(null, new[] { go });
        }

        internal static float SummaryHeight(object label, string text, float width)
        {
            int lines = 1;
            foreach (char c in text) if (c == '\n') lines++;
            float height = Math.Max(40f, lines * 20f);
            MethodInfo measure = NativeTypography.Measurement(label);
            if (measure != null && width > 0f)
                try
                {
                    object extent = measure.Invoke(label, new object[] { text, width, float.PositiveInfinity });
                    height = Math.Max(height, (float)Math.Ceiling(NativeTypography.Number(GameBridge.Member(extent, "y"))) + 2f);
                }
                catch (TargetInvocationException) { }
            return height;
        }

        internal static string FitLine(object label, string text, float width, float height)
        {
            if (width <= 0f || height <= 0f || string.IsNullOrEmpty(text)) return text ?? "";
            MethodInfo measure = NativeTypography.Measurement(label);
            float font = NativeTypography.FontSize(label, 14);
            Func<string, bool> fits = value =>
            {
                if (measure != null)
                {
                    try
                    {
                        object extent = measure.Invoke(label, new object[] { value, float.PositiveInfinity, float.PositiveInfinity });
                        return NativeTypography.Number(GameBridge.Member(extent, "x")) <= width
                            && NativeTypography.Number(GameBridge.Member(extent, "y")) <= height;
                    }
                    catch (TargetInvocationException) { }
                }
                return UiText.WidthEm(value) * font <= width && font * 1.4f <= height;
            };
            if (fits(text)) return text;
            int[] offsets = StringInfo.ParseCombiningCharacters(text);
            Func<int, string> candidate = count =>
            {
                int head = (count + 1) / 2, tail = count / 2;
                return text.Substring(0, head == offsets.Length ? text.Length : offsets[head]) + UiText.Ellipsis
                    + (tail == 0 ? "" : text.Substring(offsets[offsets.Length - tail]));
            };
            int low = 0, high = Math.Max(0, offsets.Length - 1);
            while (low < high)
            {
                int count = (low + high + 1) / 2;
                if (fits(candidate(count))) low = count;
                else high = count - 1;
            }
            return fits(candidate(low)) ? candidate(low) : "";
        }
    }
}
