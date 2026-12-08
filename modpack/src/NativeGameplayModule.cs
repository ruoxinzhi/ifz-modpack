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
        }
        private static ConditionalWeakTable<object, Module> _modules = new ConditionalWeakTable<object, Module>();
        private static readonly List<WeakReference> Panels = new List<WeakReference>();
        private static float _refreshAt;
        private static bool _installed;

        public static Func<object, string> SquadSummary;
        public static Action<object, string> SubmitSquad;
        public static Action OpenColony, Repair;
        public static Func<object, bool> CanControl;
        public static Func<bool> CanSubmit;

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
            Build(panel, module);
        }

        private static void Build(object panel, Module module)
        {
            if (module.Flow != null || module.Retired || module.BuildAttempts >= 3) return;
            module.BuildAttempts++;
            object header = GameBridge.Member(panel, "header");
            module.Flow = NativeGameplayUi.Mount(header, "IFZ.ModPack.Gameplay", module.Squad ? 98f : 58f);
            if (module.Flow == null) return;
            try
            {
                if (module.Squad)
                {
                    module.Summary = module.Flow.Label("", 14, 60f);
                    object row = module.Flow.Row(32f);
                    module.First = module.Flow.Button(row, "诱饵", () => Submit(panel, module, "decoy"));
                    module.Second = module.Flow.Button(row, "布雷", () => Submit(panel, module, "mine"));
                    module.Flow.Button(row, "详情", delegate
                    {
                        if (!Current(panel, module)) return;
                        DecisionPanel.ShowMessage(Summary(module), "小队战术状态", "知道了", null);
                    });
                }
                else
                {
                    module.Summary = module.Flow.Label("殖民地状态与维护", 14, 20f);
                    object row = module.Flow.Row(32f);
                    module.First = module.Flow.Button(row, "殖民地", delegate
                    {
                        if (Current(panel, module) && OpenColony != null) OpenColony();
                    });
                    module.Second = module.Flow.Button(row, "维修", () => Submit(panel, module, "repair"));
                }
                Refresh(panel, module);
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
        { return CanControl != null && CanControl(module.Target); }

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
                if (module.Squad)
                { if (SubmitSquad != null) SubmitSquad(module.Target, action); }
                else if (Repair != null) Repair();
                if (Current(panel, module)) Refresh(panel, module);
            }
            catch (Exception e)
            {
                ModPackLog.Warn("native gameplay module action: " + ModPackLog.Detail(e));
                DecisionPanel.ShowMessage("操作未能完成，请核对当前结果后重试。", "操作结果", "知道了", null);
            }
        }

        private static string Summary(Module module)
        {
            string facts = SquadSummary == null ? null : SquadSummary(module.Target);
            if (string.IsNullOrEmpty(facts))
                facts = (GameBridge.Member(module.Target, "GroupName") as string ?? "当前小队")
                    + "\n布雷：" + MinefieldControl.CostAmmo.ToString("0.#", CultureInfo.InvariantCulture)
                    + "发弹药，布防" + MinefieldControl.ArmSeconds.ToString("0.#", CultureInfo.InvariantCulture) + "秒。";
            if (!Allowed(module)) facts += "\n只读：当前对象不归你控制。";
            else if (!Ready()) facts += "\n等待同步或当前操作结束。";
            return facts;
        }

        private static void Refresh(object panel, Module module)
        {
            if (!Current(panel, module) || module.Flow == null) return;
            bool allowed = Allowed(module), ready = Ready();
            if (module.Squad)
            {
                string summary = Summary(module);
                if (summary != module.LastSummary)
                { NativeSkin.Set(module.Summary, "text", summary); module.LastSummary = summary; }
                NativeButtonState.SetEnabled(module.First, allowed && ready && SubmitSquad != null);
                NativeButtonState.SetEnabled(module.Second, allowed && ready && SubmitSquad != null);
            }
            else
            {
                string summary = !allowed ? "只读：当前对象不归你控制。" : !ready ? "等待同步或当前操作结束。" : "殖民地状态与维护";
                NativeSkin.Set(module.Summary, "text", summary);
                NativeButtonState.SetEnabled(module.First, OpenColony != null && !DecisionPanel.InputBlocked);
                NativeButtonState.SetEnabled(module.Second, allowed && ready && Repair != null);
            }
        }

        public static void PanelClosedPostfix(object __instance)
        {
            Module module;
            if (__instance == null || !_modules.TryGetValue(__instance, out module)) return;
            module.Retired = true;
            _modules.Remove(__instance);
            if (module.Flow != null) module.Flow.Dispose();
            module.Flow = null; module.Target = module.Summary = module.First = module.Second = null;
            Panels.RemoveAll(reference => !NativeMount.Alive(reference.Target) || ReferenceEquals(reference.Target, __instance));
        }

        public static void Tick()
        {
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
                try { Build(panel, module); Refresh(panel, module); }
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
            SquadSummary = null; SubmitSquad = null; OpenColony = Repair = null;
            CanControl = null; CanSubmit = null;
        }
    }

    /// <summary>Small owned rows which participate in the native panel's existing layout.</summary>
    internal static class NativeGameplayUi
    {
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly Dictionary<Type, MethodInfo> Measurements = new Dictionary<Type, MethodInfo>();

        internal sealed class Flow : IDisposable
        {
            internal object Root, Source;
            internal bool Retired;
            private readonly List<Action> _unbind = new List<Action>();
            private readonly Dictionary<object, object> _captions = new Dictionary<object, object>();
            internal object Label(string text, int size, float height, object parent = null)
            {
                object go = New("Label", parent ?? Root);
                object label = Add(go, "TMPro.TextMeshProUGUI");
                if (label == null) throw new InvalidOperationException("native TMP label is unavailable");
                NativeSkin.SkinLabel(label); NativeSkin.SkinTextColor(label);
                foreach (string member in new[] { "font", "fontSharedMaterial", "color" })
                {
                    object value = GameBridge.Member(Source, member);
                    if (value != null) NativeSkin.Set(label, member, value);
                }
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

            internal object Button(object row, string caption, Action run)
            {
                object go = New("Button", row);
                object image = Add(go, "UnityEngine.UI.Image");
                NativeSkin.SkinButtonImage(image);
                NativeSkin.Set(image, "raycastTarget", true);
                object button = Add(go, "UnityEngine.UI.Button");
                NativeSkin.Set(button, "targetGraphic", image);
                Element(go, 32f);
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
                NativeButtonState.Attach(button, image, label);
                _captions[button] = label;
                return button;
            }

            internal void Caption(object button, string text)
            {
                object label;
                if (!_captions.TryGetValue(button, out label)) return;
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
                Root = Source = null;
            }
        }

        internal static Flow Mount(object header, string name, float height)
        {
            object anchor = Transform(GameBridge.Member(header, "gameObject")) ?? GameBridge.Member(header, "transform");
            object parent = GameBridge.Member(anchor, "parent");
            for (int depth = 0; depth < 5 && NativeMount.Alive(parent); depth++)
            {
                object layout = Component(parent, "UnityEngine.UI.VerticalLayoutGroup");
                if (layout != null && !Equals(GameBridge.Member(layout, "enabled"), false))
                {
                    var flow = new Flow { Source = HeaderLabel(header) };
                    try
                    {
                        flow.Root = New(name, parent);
                        Surface(flow.Root);
                        Element(flow.Root, height);
                        object rect = Transform(flow.Root);
                        NativeSkin.Set(rect, "sizeDelta", Vec2(0f, height));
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

        private static void Surface(object root)
        {
            object hit = Add(root, "UnityEngine.UI.Image");
            NativeSkin.Set(hit, "color", new Color(0f, 0f, 0f, 0f));
            NativeSkin.Set(hit, "raycastTarget", true);
            object blocker = Add(root, "CameraMovementBlockerUI");
            if (blocker != null)
                foreach (string name in new[] { "disableZoomOnPointerHover", "disableMovementMouseOnPointerHover" })
                {
                    FieldInfo field = blocker.GetType().GetField(name, Instance);
                    if (field != null && field.FieldType == typeof(bool)) field.SetValue(blocker, true);
                }
            ConfigureLayout(Add(root, "UnityEngine.UI.VerticalLayoutGroup"), 4f);
        }

        internal static Flow Identity(object header, string text, Func<bool> current)
        {
            Flow flow = Mount(header, "IFZ.ModPack.Identity", 58f);
            if (flow == null) return null;
            try
            {
                int newline = text.IndexOf('\n');
                flow.Label(newline < 0 ? text : text.Substring(newline + 1), 12, 20f);
                object row = flow.Row(32f);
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

        private static object New(string name, object parent)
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

        private static object Add(object go, string type)
        {
            Type component = ReflectionUtil.FindType(type);
            MethodInfo add = go == null ? null : go.GetType().GetMethod("AddComponent", new[] { typeof(Type) });
            return component == null || add == null ? null : add.Invoke(go, new object[] { component });
        }

        private static object Component(object transform, string name)
        {
            Type type = ReflectionUtil.FindType(name);
            MethodInfo get = transform == null ? null : transform.GetType().GetMethod("GetComponent", new[] { typeof(Type) });
            return type == null || get == null ? null : get.Invoke(transform, new object[] { type });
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
            NativeSkin.Set(element, "minHeight", height); NativeSkin.Set(element, "preferredHeight", height);
            NativeSkin.Set(element, "flexibleHeight", 0f); NativeSkin.Set(element, "minWidth", 0f);
            NativeSkin.Set(element, "flexibleWidth", 1f);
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

        internal static string FitLine(object label, string text, float width, float height)
        {
            if (width <= 0f || height <= 0f || string.IsNullOrEmpty(text)) return text ?? "";
            Type type = label.GetType(); MethodInfo measure;
            if (!Measurements.TryGetValue(type, out measure))
            { measure = type.GetMethod("GetPreferredValues", new[] { typeof(string), typeof(float), typeof(float) }); Measurements[type] = measure; }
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
