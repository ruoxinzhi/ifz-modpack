using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>The native defeat page remains reachable after gameplay and Esc are disabled.</summary>
    public static class NetSummaryView
    {
        private const string HarmonyId = "ifz.modpack.summary-view";
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private sealed class Caption { public object Label; public string Text; }
        private sealed class Geometry
        {
            public object Transform;
            public Vector2 AnchorMin, AnchorMax, Pivot, Position, Size;
        }
        private sealed class Entry
        {
            public object Panel, Button, Click;
            public bool Active, Interactable;
            public readonly List<Caption> Captions = new List<Caption>();
            public readonly List<Geometry> Rectangles = new List<Geometry>();
        }
        private static readonly List<Entry> Entries = new List<Entry>();
        private static WeakReference _waitingPanel;

        public static int Install()
        {
            RemoveAll();
            Type panel = ReflectionUtil.FindType("UI.InfoPanels.GameSummaryPanel");
            MethodInfo next = panel == null ? null : panel.GetMethod("ShowNextPanel", Instance);
            if (next == null) return 0;
            var reset = new HarmonyMethod(typeof(NetSummaryView).GetMethod("ResetPrefix"));
            Harmony.Patch(next, reset, new HarmonyMethod(typeof(NetSummaryView).GetMethod("SummaryPostfix")));
            foreach (string name in new[] { "ShowPanel", "ShowZoneClearedPanel", "ExitToMainMenu",
                "HandleGameQuit", "HandleContinueClicked", "OnDestroy" })
            {
                MethodInfo show = panel.GetMethod(name, Instance);
                if (show != null) Harmony.Patch(show, reset, null);
            }
            return 1;
        }

        public static void ResetPrefix(object __instance)
        {
            if (_waitingPanel != null && ReferenceEquals(_waitingPanel.Target, __instance)) _waitingPanel = null;
            for (int i = Entries.Count - 1; i >= 0; i--)
                if (!GameBridge.Alive(Entries[i].Panel) || ReferenceEquals(Entries[i].Panel, __instance))
                { Restore(Entries[i]); Entries.RemoveAt(i); }
        }

        internal static void ReportReady()
        {
            if (_waitingPanel == null || NetEnding.Running) return;
            object panel = _waitingPanel.Target;
            _waitingPanel = null;
            if (!GameBridge.Alive(panel) || Equals(GameBridge.Member(GameBridge.Member(panel, "gameObject"), "activeInHierarchy"), false)) return;
            try { SummaryPostfix(panel); }
            catch (Exception e) { ModPackLog.Warn("late native settlement report: " + ModPackLog.Detail(e)); }
        }

        public static void SummaryPostfix(object __instance)
        {
            if (NetMenus.SessionActive == null || !NetMenus.SessionActive() || NetMenus.ShowEnding == null)
            { ResetPrefix(__instance); return; }
            // A guest can reach the native statistics page before the host's final report.
            if (NetEnding.Running)
            {
                ResetPrefix(__instance);
                _waitingPanel = new WeakReference(__instance);
                return;
            }
            foreach (Entry existing in Entries)
                if (ReferenceEquals(existing.Panel, __instance)) { Show(existing.Button); return; }
            // The native next-page action is hidden on the statistics page. Feedback,
            // migration and the exit buttons retain their own events and visibility.
            object button = GameBridge.Member(__instance, "okBtn");
            if (!GameBridge.Alive(button)) return;
            PropertyInfo click = button.GetType().GetProperty("onClick", Instance);
            PropertyInfo interactable = button.GetType().GetProperty("interactable", Instance);
            object go = GameBridge.Member(button, "gameObject");
            object active = GameBridge.Member(go, "activeSelf");
            if (click == null || !click.CanRead || !click.CanWrite || interactable == null
                || !interactable.CanRead || !interactable.CanWrite || !(active is bool)) return;
            var entry = new Entry { Panel = __instance, Button = button, Click = click.GetValue(button, null),
                Active = (bool)active, Interactable = (bool)interactable.GetValue(button, null) };
            try
            {
                object replacement = Activator.CreateInstance(click.PropertyType);
                MethodInfo add = replacement.GetType().GetMethod("AddListener");
                Action report = delegate
                {
                    if (!Entries.Contains(entry)) return;
                    Action open = NetMenus.ShowEnding;
                    if (NetEnding.Running || open == null || NetMenus.SessionActive == null || !NetMenus.SessionActive())
                    { ResetPrefix(entry.Panel); return; }
                    open();
                };
                if (add == null) return;
                Delegate listener = Delegate.CreateDelegate(add.GetParameters()[0].ParameterType, report.Target, report.Method);
                add.Invoke(replacement, new object[] { listener });
                Type text = ReflectionUtil.FindType("TMPro.TMP_Text");
                MethodInfo find = go == null ? null : go.GetType().GetMethod("GetComponentsInChildren",
                    new[] { typeof(Type), typeof(bool) });
                IEnumerable labels = find == null || text == null ? null
                    : find.Invoke(go, new object[] { text, true }) as IEnumerable;
                if (labels == null) return;
                foreach (object label in labels)
                {
                    PropertyInfo value = label.GetType().GetProperty("text");
                    if (value == null || !value.CanRead || !value.CanWrite) continue;
                    entry.Captions.Add(new Caption { Label = label, Text = value.GetValue(label, null) as string });
                }
                if (entry.Captions.Count == 0) return;
                Arrange(entry);
                foreach (Caption caption in entry.Captions)
                    caption.Label.GetType().GetProperty("text").SetValue(caption.Label, "联机战报", null);
                click.SetValue(button, replacement, null);
                interactable.SetValue(button, true, null);
                Entries.Add(entry);
                Show(button);
            }
            catch (Exception e)
            {
                Entries.Remove(entry);
                Restore(entry);
                ModPackLog.Warn("native settlement report: " + ModPackLog.Detail(e));
            }
        }

        private static void Show(object button)
        {
            SetActive(button, true);
        }

        private static void SetActive(object button, bool active)
        {
            object go = GameBridge.Member(button, "gameObject");
            MethodInfo set = go == null ? null : go.GetType().GetMethod("SetActive", new[] { typeof(bool) });
            if (set != null) set.Invoke(go, new object[] { active });
        }

        private static void Arrange(Entry entry)
        {
            object parent = null;
            foreach (string name in new[] { "sendFeedbackBtn", "okBtn", "exitToMenuButton", "quitBtn", "continueBtn" })
            {
                object button = GameBridge.Member(entry.Panel, name);
                object go = GameBridge.Member(button, "gameObject");
                if (!ReferenceEquals(button, entry.Button) && !object.Equals(GameBridge.Member(go, "activeSelf"), true)) continue;
                object transform = GameBridge.Member(go, "transform");
                object owner = GameBridge.Member(transform, "parent");
                if (!GameBridge.Alive(transform) || !GameBridge.Alive(owner)
                    || parent != null && !ReferenceEquals(parent, owner))
                    throw new InvalidOperationException("native summary actions have no shared footer");
                parent = owner;
                entry.Rectangles.Add(new Geometry { Transform = transform,
                    AnchorMin = ReadVector(transform, "anchorMin"), AnchorMax = ReadVector(transform, "anchorMax"),
                    Pivot = ReadVector(transform, "pivot"), Position = ReadVector(transform, "anchoredPosition"),
                    Size = ReadVector(transform, "sizeDelta") });
            }
            object bounds = GameBridge.Member(parent, "rect");
            float width = Convert.ToSingle(GameBridge.Member(bounds, "width"));
            if (entry.Rectangles.Count < 2 || width <= 0f || float.IsNaN(width) || float.IsInfinity(width))
                throw new InvalidOperationException("native summary footer has no usable width");
            // The native footer is 800 wide: four 200-wide slots on defeat, or
            // two 250-wide slots for migration. Keep every slot inside its parent.
            float slot = Math.Min(250f, width / entry.Rectangles.Count);
            float y = ReadVector(GameBridge.Member(GameBridge.Member(entry.Button, "gameObject"), "transform"), "anchoredPosition").y;
            for (int i = 0; i < entry.Rectangles.Count; i++)
            {
                Geometry rectangle = entry.Rectangles[i];
                float buttonWidth = Math.Min(rectangle.Size.x, slot - 15f);
                if (buttonWidth <= 0f) throw new InvalidOperationException("native summary footer is too narrow");
                WriteVector(rectangle.Transform, "anchorMin", new Vector2(0.5f, 1f));
                WriteVector(rectangle.Transform, "anchorMax", new Vector2(0.5f, 1f));
                WriteVector(rectangle.Transform, "pivot", new Vector2(0.5f, 0.5f));
                WriteVector(rectangle.Transform, "sizeDelta", new Vector2(buttonWidth, rectangle.Size.y));
                WriteVector(rectangle.Transform, "anchoredPosition", new Vector2((i - (entry.Rectangles.Count - 1) * 0.5f) * slot, y));
            }
        }

        private static Vector2 ReadVector(object transform, string name)
        {
            PropertyInfo property = transform.GetType().GetProperty(name, Instance);
            if (property == null || !property.CanRead || !property.CanWrite || property.PropertyType != typeof(Vector2))
                throw new InvalidOperationException("native summary rectangle cannot restore " + name);
            return (Vector2)property.GetValue(transform, null);
        }

        private static void WriteVector(object transform, string name, Vector2 value)
        {
            transform.GetType().GetProperty(name, Instance).SetValue(transform, value, null);
        }

        private static void Restore(Entry entry)
        {
            foreach (Geometry rectangle in entry.Rectangles)
            {
                if (!GameBridge.Alive(rectangle.Transform)
                    || !GameBridge.Alive(GameBridge.Member(rectangle.Transform, "gameObject"))) continue;
                try
                {
                    WriteVector(rectangle.Transform, "anchorMin", rectangle.AnchorMin);
                    WriteVector(rectangle.Transform, "anchorMax", rectangle.AnchorMax);
                    WriteVector(rectangle.Transform, "pivot", rectangle.Pivot);
                    WriteVector(rectangle.Transform, "sizeDelta", rectangle.Size);
                    WriteVector(rectangle.Transform, "anchoredPosition", rectangle.Position);
                }
                catch (Exception e) { ModPackLog.Warn("native settlement layout restore: " + ModPackLog.Detail(e)); }
            }
            if (!GameBridge.Alive(entry.Button)) return;
            try
            {
                entry.Button.GetType().GetProperty("onClick", Instance).SetValue(entry.Button, entry.Click, null);
                entry.Button.GetType().GetProperty("interactable", Instance).SetValue(entry.Button, entry.Interactable, null);
                foreach (Caption caption in entry.Captions)
                    if (GameBridge.Alive(caption.Label))
                        caption.Label.GetType().GetProperty("text").SetValue(caption.Label, caption.Text, null);
                SetActive(entry.Button, entry.Active);
            }
            catch (Exception e) { ModPackLog.Warn("native settlement restore: " + ModPackLog.Detail(e)); }
        }

        public static void ResetBindings()
        {
            _waitingPanel = null;
            foreach (Entry entry in Entries) Restore(entry);
            Entries.Clear();
        }

        public static void RemoveAll()
        {
            Harmony.UnpatchAll(HarmonyId);
            ResetBindings();
        }
    }
}
