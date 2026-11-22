using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>
    /// Puts the multiplayer status where the player already looks: under the game's own
    /// clock panel, instead of a self-drawn HUD floating in a corner.
    ///
    /// The clock panel builds its children with Object.Instantiate(..., parent) - weather
    /// button, clock - so that parent is a container meant to hold dynamic widgets. We add
    /// one more line to it and point it at the same text the HUD would show.
    ///
    /// This is additive and guarded: if the panel, its parent or the text type cannot be
    /// resolved, nothing is injected and the self-drawn HUD keeps doing the job. Layout is
    /// the one thing that cannot be proven offline - a real launch has to confirm the row
    /// lands where it should.
    /// </summary>
    public static class NativePanelInject
    {
        private const string HarmonyId = "ifz.modpack.nativepanel";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static bool _applied;
        private static bool _tried;
        private static int _tries;

        private static Type _timePanelType;
        private static Type _textType;
        private static Type _goType;
        private static MethodInfo _addComponent;
        private static FieldInfo _parentField;

        private static object _row;        // our TMP text
        private static object _rowRoot;    // its GameObject
        private static string _pending = "";

        /// <summary>True when the row exists inside the native clock panel.</summary>
        public static bool Injected { get { return _row != null; } }

        public static int Apply()
        {
            if (_applied) return 1;
            _timePanelType = ReflectionUtil.FindType("UI.TimePanelCanvas");
            _textType = ReflectionUtil.FindType("TMPro.TextMeshProUGUI");
            _goType = ReflectionUtil.FindType("UnityEngine.GameObject");
            if (_timePanelType == null || _textType == null || _goType == null)
            {
                ModPackLog.VerboseInfo("native panel inject skipped: types missing");
                return 0;
            }
            _parentField = _timePanelType.GetField("parent",
                BindingFlags.NonPublic | BindingFlags.Instance);
            if (_parentField == null)
            {
                ModPackLog.VerboseInfo("native panel inject skipped: no parent field");
                return 0;
            }
            _addComponent = _goType.GetMethod("AddComponent", new Type[] { typeof(Type) });
            if (_addComponent == null) return 0;
            try
            {
                // Two Init overloads exist (a six-argument wiring one and the parameterless
                // override that runs after it). GetMethod without a signature threw
                // "Ambiguous match found", so the row never got injected.
                MethodInfo init = _timePanelType.GetMethod("Init",
                    BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance,
                    null, Type.EmptyTypes, null);
                if (init != null)
                {
                    Harmony.Patch(init, null,
                        new HarmonyMethod(typeof(NativePanelInject)
                            .GetMethod("InitPostfix", BindingFlags.Public | BindingFlags.Static)));
                    _applied = true;
                    ModPackLog.Info("native panel inject armed | hooked TimePanelCanvas.Init");
                }
            }
            catch (Exception e) { ModPackLog.Warn("native panel inject failed: " + e.Message); }
            return _applied ? 1 : 0;
        }

        public static void RemoveAll()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception) { }
            if (_rowRoot != null)
            {
                try
                {
                    // Reflection: the offline host's UnityEngine.Object stub has no Destroy.
                    MethodInfo destroy = ReflectionUtil.FindType("UnityEngine.Object")
                        .GetMethod("Destroy", BindingFlags.Public | BindingFlags.Static,
                            null, new[] { typeof(UnityEngine.Object) }, null);
                    if (destroy != null) destroy.Invoke(null, new object[] { _rowRoot });
                }
                catch (Exception) { }
            }
            _row = null;
            _rowRoot = null;
            _applied = false;
            _tried = false;
            _tries = 0;
        }

        /// <summary>Postfix on TimePanelCanvas.Init: the panel now has its parent transform.</summary>
        public static void InitPostfix(object __instance)
        {
            try { Attach(__instance); }
            catch (Exception e) { ModPackLog.Warn("native panel attach failed: " + e.Message); }
        }

        private static void Attach(object panel)
        {
            // A transient miss (parent not built yet) used to burn the only attempt,
            // disabling the native status row for the whole session. Retry a few times.
            if (panel == null || _row != null || _tries >= 3) return;
            _tries++;
            object parent = _parentField.GetValue(panel);
            if (parent == null) return;
            object go = Activator.CreateInstance(_goType, new object[] { "IFZ.ModPack.NetStatus" });
            if (go == null) return;

            // Parent it under the clock panel's own container so it inherits the layout.
            try
            {
                object t = go.GetType().GetProperty("transform",
                    BindingFlags.Public | BindingFlags.Instance).GetValue(go, null);
                MethodInfo setParent = t.GetType().GetMethod("SetParent",
                    new[] { typeof(Transform), typeof(bool) });
                Transform pt = parent as Transform;
                if (setParent != null && pt != null)
                    setParent.Invoke(t, new object[] { pt, false });
            }
            catch (Exception e) { ModPackLog.Warn("native panel parent failed: " + e.Message); }

            object txt = _addComponent.Invoke(go, new object[] { _textType });
            if (txt == null) return;
            // TMP's fontSize is a float; passing an int made the assignment fail with
            // "fontSize <- Int32, got Single" and left the row at the default size.
            SetChecked(txt, "fontSize", 14f, "clock row size");
            // Borrow the font the panel is already drawing with: it is the only asset we
            // can be sure has the glyphs this language needs.
            object font = FontFromPanel(panel) ?? Font();
            if (font == null)
                ModPackLog.Warn("ui: no TMP font asset for the clock row - CJK will be boxes");
            else
                SetChecked(txt, "font", font, "clock row font");
            Set(txt, "raycastTarget", false);
            SetText(txt, _pending);
            _row = txt;
            _rowRoot = go;
            ModPackLog.Info("native panel row injected under the clock");
        }

        /// <summary>Update the injected row. No-op when it was never created.</summary>
        public static void SetLine(string line)
        {
            _pending = line ?? "";
            if (_row == null) return;
            SetText(_row, _pending);
            // Hide the row entirely when there is nothing to say, so single-player stays clean.
            try
            {
                PropertyInfo enabled = _row.GetType().GetProperty("enabled",
                    BindingFlags.Public | BindingFlags.Instance);
                if (enabled != null) enabled.SetValue(_row, _pending.Length > 0, null);
            }
            catch (Exception) { }
        }

        private static void SetText(object target, string value)
        {
            if (target == null) return;
            try
            {
                PropertyInfo p = target.GetType().GetProperty("text",
                    BindingFlags.Public | BindingFlags.Instance);
                if (p != null) p.SetValue(target, value ?? "", null);
            }
            catch (Exception) { }
        }

        /// <summary>
        /// A TMP font asset built from an installed OS font. The row is a TextMeshProUGUI,
        /// so handing it a UnityEngine.Font does nothing and every Chinese glyph is a box.
        /// </summary>
        /// <summary>
        /// The TMP font asset a live native text is using. Building one from an OS font at
        /// runtime failed here ("no TMP font asset"), and a fresh asset would still miss the
        /// game's glyph coverage; the panel's own text has both.
        /// </summary>
        private static object FontFromPanel(object panelComponent)
        {
            if (panelComponent == null || _textType == null) return null;
            try
            {
                Type comp = ReflectionUtil.FindType("UnityEngine.Component");
                if (comp == null) return null;
                MethodInfo all = comp.GetMethod("GetComponentsInChildren",
                    new[] { typeof(Type), typeof(bool) });
                if (all == null) return null;
                Array found = all.Invoke(panelComponent, new object[] { _textType, true }) as Array;
                if (found == null) return null;
                for (int i = 0; i < found.Length; i++)
                {
                    object f = Get(found.GetValue(i), "font");
                    if (f != null) return f;
                }
            }
            catch (Exception e) { ModPackLog.VerboseInfo("clock row font: " + e.Message); }
            return null;
        }

        private static object Font()
        {
            try
            {
                Type assetType = ReflectionUtil.FindType("TMPro.TMP_FontAsset");
                Type fontType = ReflectionUtil.FindType("UnityEngine.Font");
                if (assetType == null || fontType == null) return null;
                MethodInfo createAsset = assetType.GetMethod("CreateFontAsset",
                    BindingFlags.Public | BindingFlags.Static, null, new[] { fontType }, null);
                MethodInfo createOs = fontType.GetMethod("CreateDynamicFontFromOSFont",
                    BindingFlags.Public | BindingFlags.Static, null,
                    new Type[] { typeof(string), typeof(int) }, null);
                if (createAsset == null || createOs == null) return null;
                object osFont = createOs.Invoke(null, new object[] { "Microsoft YaHei", 16 });
                return osFont == null ? null : createAsset.Invoke(null, new object[] { osFont });
            }
            catch (Exception) { return null; }
        }

        private static void Set(object target, string prop, object value)
        {
            if (target == null) return;
            try
            {
                PropertyInfo p = target.GetType().GetProperty(prop,
                    BindingFlags.Public | BindingFlags.Instance);
                if (p != null) p.SetValue(target, value, null);
            }
            catch (Exception) { }
        }

        private static object Get(object target, string prop)
        {
            if (target == null) return null;
            try
            {
                PropertyInfo p = target.GetType().GetProperty(prop,
                    BindingFlags.Public | BindingFlags.Instance);
                return p == null ? null : p.GetValue(target, null);
            }
            catch (Exception) { return null; }
        }

        /// <summary>Write and read back; a silently ignored assignment is a dead row.</summary>
        private static bool SetChecked(object target, string prop, object value, string what)
        {
            if (target == null) return false;
            Set(target, prop, value);
            object back = Get(target, prop);
            bool ok = value == null
                ? back == null
                : (back != null && (ReferenceEquals(back, value) || back.Equals(value)));
            if (!ok)
            {
                ModPackLog.Warn("ui: " + what + " did not take | " + prop + " <- "
                                + (value == null ? "null" : value.GetType().Name)
                                + ", got " + (back == null ? "null" : back.GetType().Name));
            }
            return ok;
        }
    }
}
