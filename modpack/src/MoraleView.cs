using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>
    /// 原版时钟中的士气摘要，以及原版士气面板中的原因与建议。
    /// </summary>
    public static class MoraleView
    {
        /// <summary>低档线：0 是最差档，1 是次差档。再高就不打扰玩家。</summary>
        public const int LowLevel = 1;

        /// <summary>只在低士气时于时钟摘要提示。</summary>
        public static bool IsLow(int level) { return level >= 0 && level <= LowLevel; }

        /// <summary>L1 文案。level 未知（-1）或正常时返回空串。</summary>
        public static string HudLine(int level, float efficiency)
        {
            if (!IsLow(level)) return "";
            string eff = "";
            if (efficiency >= 0f && efficiency < 0.999f)
            {
                int down = (int)((1f - efficiency) * 100f + 0.5f);
                if (down > 0) eff = " · 效率 -" + down + "%";
            }
            return "人心不稳 · " + MoodWord(level) + eff;
        }

        internal static string MoodWord(int level)
        {
            if (level <= 0) return "濒临崩溃";
            if (level == 1) return "疲惫";
            return "尚可";
        }

        /// <summary>L2 原因段：最多三条，来自原版 MoodModifier 的描述。</summary>
        public static string Why(IList<string> reasons)
        {
            if (reasons == null || reasons.Count == 0) return "";
            var picked = new List<string>();
            for (int i = 0; i < reasons.Count && picked.Count < 3; i++)
            {
                string r = reasons[i];
                if (!string.IsNullOrEmpty(r) && !picked.Contains(r)) picked.Add(r);
            }
            if (picked.Count == 0) return "";
            return "为什么：" + string.Join("、", picked.ToArray());
        }

        /// <summary>L2 建议段：按修正项 id 给一句能立刻做的事。</summary>
        public static string AdviceFor(string modifierId)
        {
            string t = (modifierId ?? "").ToLowerInvariant();
            if (t == "citizendied" || t == "childdied")
                return "先减少新的伤亡，保护居民。";
            if (t.Contains("food") || t.Contains("hunger") || t.Contains("eat") || t.Contains("ration"))
                return "补口粮，或把配给调回正常。";
            if (t.Contains("forum") || t.Contains("gathering"))
                return "建一处容量更大的集会场所。";
            if (t.Contains("hous") || t.Contains("living") || t.Contains("quarter"))
                return "加住房，别让人挤在一间。";
            if (t.Contains("sleep") || t.Contains("fatigue") || t.Contains("tired") || t.Contains("rest"))
                return "停一晚夜班，让人睡够。";
            if (t.Contains("cold") || t.Contains("temp") || t.Contains("heat") || t.Contains("fuel"))
                return "把供暖补上，燃料别断。";
            if (t.Contains("sick") || t.Contains("disease") || t.Contains("infect") || t.Contains("med"))
                return "先处理病人和药品。";
            if (t.Contains("water") || t.Contains("thirst"))
                return "检查供水。";
            if (t.Contains("death") || t.Contains("corpse") || t.Contains("funeral"))
                return "处理尸体，避免悲伤持续影响士气。";
            if (t.Contains("noise") || t.Contains("sound"))
                return "把噪声源挪远一点。";
            return "对照士气影响检查物资或居住需求。";
        }

        /// <summary>拼 L2 追加块。无原因也无建议时返回空串，面板保持原样。</summary>
        public static string PanelNote(IList<string> reasons, string worstId)
        {
            return PanelNote(reasons, worstId, 15, 300f);
        }

        internal static string PanelNote(IList<string> reasons, string worstId, int fontSize, float width)
        {
            string why = Why(reasons);
            if (why.Length == 0 && string.IsNullOrEmpty(worstId)) return "";
            string advice = "怎么办：" + AdviceFor(worstId);
            return (why.Length > 0 ? "\n" + UiText.Cap(why, 2, fontSize, width) : "")
                + "\n" + UiText.Cap(advice, 2, fontSize, width);
        }
    }

    public static class MoralePatches
    {
        private const string HarmonyId = "ifz.modpack.morale";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);

        private static Type _controllerType;
        private static PropertyInfo _pLevel;
        private static MethodInfo _mEfficiency;
        private static object _instance;
        private static float _nextResolve, _nextHud;

        private static FieldInfo _fDescription, _fCanvasController, _fPanelParent;
        private static PropertyInfo _pModifiers;
        private static PropertyInfo _pModifierId, _pModifierDesc, _pModifierValue;
        private static MethodInfo _mModifierVisible;
        private static bool _warnedPanel;
        private static readonly List<OwnedNote> Notes = new List<OwnedNote>();

        private sealed class OwnedNote
        {
            public WeakReference Label;
            public string Suffix;
        }

        private struct Pressure
        {
            public string Id, Description;
            public float Value;
        }

        public static bool Applied { get; private set; }
        public static bool PanelBound { get; private set; }
        /// <summary>最近一次时钟摘要读取的档位，-1 表示未知。</summary>
        public static int LastLevel { get; private set; }

        public static int Apply(ModPackConfig cfg)
        {
            RemoveAll();
            if (cfg == null || !cfg.Enabled || cfg.Morale == null || !cfg.Morale.Enabled) return 0;
            _controllerType = ReflectionUtil.FindType("Gameplay.Mood.MoodController");
            if (_controllerType == null)
            {
                ModPackLog.VerboseInfo("morale: MoodController missing");
                return 0;
            }
            _pLevel = _controllerType.GetProperty("CurrentMoodLevel",
                BindingFlags.Public | BindingFlags.Instance);
            _mEfficiency = _controllerType.GetMethod("GetCurrentWorkersEfficiencyModifier",
                BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            if (_pLevel == null)
            {
                ModPackLog.Warn("morale skipped: CurrentMoodLevel missing");
                return 0;
            }
            BindPanel();
            LastLevel = -1;
            _nextResolve = 0f;
            _nextHud = 0f;
            Applied = true;
            ModPackLog.Info("morale layer armed | panel=" + PanelBound);
            return 1;
        }

        /// <summary>原版布局绑定失败时仍保留时钟摘要。</summary>
        private static void BindPanel()
        {
            PanelBound = false;
            try
            {
                Type canvas = ReflectionUtil.FindType("Gameplay.Mood.MoodCanvas");
                if (canvas == null) return;
                const BindingFlags native = BindingFlags.NonPublic | BindingFlags.Instance;
                _fDescription = canvas.GetField("_moodDescriptionText", native);
                _fCanvasController = canvas.GetField("_moodController", native);
                _fPanelParent = canvas.GetField("_moodPanelParent", native);
                _pModifiers = _controllerType.GetProperty("MoodModifiers",
                    BindingFlags.Public | BindingFlags.Instance);

                Type modifierList = _pModifiers == null ? null : _pModifiers.PropertyType;
                Type modifier = modifierList != null && modifierList.IsGenericType
                    ? modifierList.GetGenericArguments()[0] : null;
                if (modifier != null)
                {
                    _pModifierId = modifier.GetProperty("MoodModifierId",
                        BindingFlags.Public | BindingFlags.Instance);
                    _pModifierDesc = modifier.GetProperty("ModifierDescription",
                        BindingFlags.Public | BindingFlags.Instance);
                    _pModifierValue = modifier.GetProperty("ModifierValue",
                        BindingFlags.Public | BindingFlags.Instance);
                    _mModifierVisible = modifier.GetMethod("IsModifierVisible", BindingFlags.Public | BindingFlags.Instance);
                }

                MethodInfo layout = canvas.GetMethod("RebuildLayout", BindingFlags.Public | BindingFlags.Instance,
                    null, Type.EmptyTypes, null);
                if (layout == null || _fDescription == null || _fCanvasController == null || _fPanelParent == null
                    || _pModifierId == null || _pModifierDesc == null || _pModifierValue == null)
                {
                    ModPackLog.VerboseInfo("morale: native layout surface missing");
                    return;
                }
                Harmony.Patch(layout, new HarmonyMethod(typeof(MoralePatches)
                    .GetMethod(nameof(MoodLayoutPrefix), BindingFlags.NonPublic | BindingFlags.Static)), null);
                PanelBound = true;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("morale panel patch failed: " + e.Message);
                PanelBound = false;
            }
        }

        public static void Tick()
        {
            if (!Applied) return;
            float now = Time.unscaledTime;
            if (now >= _nextHud)
            {
                _nextHud = now + 1f;
                RefreshMood(now);
            }
        }

        private static void RefreshMood(float now)
        {
            if (!GameBridge.Alive(_instance)) _instance = null;
            if (_instance == null && now >= _nextResolve)
            {
                _nextResolve = now + 5f;
                try { _instance = GameBridge.Resolve("Gameplay.Mood.MoodController"); }
                catch (Exception) { _instance = null; }
            }
            int level = -1;
            float eff = -1f;
            if (_instance != null)
            {
                try { level = Convert.ToInt32(_pLevel.GetValue(_instance, null)); }
                catch (Exception) { level = -1; }
                if (_mEfficiency != null)
                {
                    try { eff = Convert.ToSingle(_mEfficiency.Invoke(_instance, null)); }
                    catch (Exception) { eff = -1f; }
                }
            }
            LastLevel = level;
            ModPackHud.SetMoraleLine(MoraleView.HudLine(level, eff));
        }

        private static void MoodLayoutPrefix(object __instance)
        {
            if (!PanelBound || !GameBridge.Alive(__instance)) return;
            try
            {
                object panel = _fPanelParent.GetValue(__instance);
                object panelObject = GameBridge.Member(panel, "gameObject");
                if (!(GameBridge.Member(panelObject, "activeInHierarchy") is bool active) || !active) return;
                object label = _fDescription.GetValue(__instance);
                if (!GameBridge.Alive(label)) return;
                string current = GameBridge.Member(label, "text") as string ?? "";
                int noteIndex = FindNote(label);
                string original = noteIndex < 0 ? current : WithoutNote(current, Notes[noteIndex].Suffix);
                object controller = _fCanvasController.GetValue(__instance);
                string note = BuildNote(controller, label);
                string next = original + note;
                if (current != next) WriteLabel(label, next);
                if (note.Length == 0)
                {
                    if (noteIndex >= 0) Notes.RemoveAt(noteIndex);
                }
                else if (noteIndex >= 0) Notes[noteIndex].Suffix = note;
                else Notes.Add(new OwnedNote { Label = new WeakReference(label), Suffix = note });
            }
            catch (Exception e)
            {
                if (!_warnedPanel)
                {
                    _warnedPanel = true;
                    ModPackLog.Warn("morale panel text: " + e.Message);
                }
            }
        }

        private static string BuildNote(object controller, object label)
        {
            if (!GameBridge.Alive(controller) || !MoraleView.IsLow(Convert.ToInt32(_pLevel.GetValue(controller, null))))
                return "";
            IEnumerable modifiers = _pModifiers.GetValue(controller, null) as IEnumerable;
            if (modifiers == null) return "";
            // The native modifier list displays the net sum for each modifier id.
            var totals = new Dictionary<string, Pressure>(StringComparer.Ordinal);
            foreach (object modifier in modifiers)
            {
                if (modifier == null) continue;
                float value = Convert.ToSingle(_pModifierValue.GetValue(modifier, null));
                if (float.IsNaN(value) || float.IsInfinity(value) || value == 0f) continue;
                string id = _pModifierId.GetValue(modifier, null) as string ?? "";
                if (id.Length == 0) continue;
                totals.TryGetValue(id, out Pressure pressure);
                pressure.Id = id;
                pressure.Value += value;
                if (value < -0.01f && (_mModifierVisible == null || (bool)_mModifierVisible.Invoke(modifier, null)))
                {
                    string description = UiText.StripTags(_pModifierDesc.GetValue(modifier, null) as string).Trim();
                    if (description.Length != 0 && !description.Equals(id, StringComparison.OrdinalIgnoreCase)
                        && !description.StartsWith("Code.", StringComparison.Ordinal)
                        && !description.StartsWith("StaticTranslate.", StringComparison.Ordinal))
                        pressure.Description = description.Replace('\r', ' ').Replace('\n', ' ').Replace('<', '＜').Replace('>', '＞');
                }
                totals[id] = pressure;
            }
            var pressures = new List<Pressure>(totals.Count);
            foreach (Pressure pressure in totals.Values)
                if (pressure.Description != null && Math.Round(pressure.Value) < 0d) pressures.Add(pressure);
            if (pressures.Count == 0) return "";
            pressures.Sort((left, right) =>
            {
                int byValue = left.Value.CompareTo(right.Value);
                return byValue != 0 ? byValue : string.CompareOrdinal(left.Description, right.Description);
            });
            var reasons = new List<string>(3);
            for (int i = 0; i < pressures.Count && reasons.Count < 3; i++)
            {
                string description = UiText.Clip(pressures[i].Description, 18f);
                if (!reasons.Contains(description)) reasons.Add(description);
            }
            object rect = GameBridge.Member(GameBridge.Member(label, "rectTransform"), "rect");
            float width = GameBridge.Member(rect, "width") is float actualWidth && actualWidth > 1f
                ? Math.Min(actualWidth, 320f) : 300f;
            int font = GameBridge.Member(label, "fontSize") is float actualSize && actualSize >= 8f && actualSize <= 64f
                ? (int)Math.Ceiling(actualSize) : 15;
            return MoraleView.PanelNote(reasons, pressures[0].Id, font, width);
        }

        private static int FindNote(object label)
        {
            for (int i = Notes.Count - 1; i >= 0; i--)
            {
                object candidate = Notes[i].Label.Target;
                if (ReferenceEquals(candidate, label)) return i;
                if (!GameBridge.Alive(candidate)) Notes.RemoveAt(i);
            }
            return -1;
        }

        private static string WithoutNote(string current, string suffix)
        {
            return current.EndsWith(suffix, StringComparison.Ordinal)
                ? current.Substring(0, current.Length - suffix.Length) : current;
        }

        private static void WriteLabel(object label, string text)
        {
            PropertyInfo p = GameBridge.Prop(label.GetType(), "text");
            if (p != null && p.CanWrite) p.SetValue(label, text, null);
        }

        public static void RemoveAll()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception) { }
            Applied = false;
            PanelBound = false;
            _controllerType = null;
            _pLevel = null;
            _mEfficiency = null;
            _fDescription = null;
            _fCanvasController = null;
            _fPanelParent = null;
            _pModifiers = null;
            _pModifierId = null;
            _pModifierDesc = null;
            _pModifierValue = null;
            _mModifierVisible = null;
            ResetSession();
            MoraleBubble.Remove();
        }

        public static void ResetSession()
        {
            foreach (OwnedNote note in Notes)
            {
                object label = note.Label.Target;
                if (!GameBridge.Alive(label)) continue;
                try
                {
                    string current = GameBridge.Member(label, "text") as string ?? "";
                    string original = WithoutNote(current, note.Suffix);
                    if (current != original) WriteLabel(label, original);
                }
                catch (Exception e) { ModPackLog.VerboseInfo("morale panel cleanup: " + e.Message); }
            }
            Notes.Clear();
            _instance = null;
            _nextResolve = _nextHud = 0f;
            _warnedPanel = false;
            LastLevel = -1;
            ModPackHud.SetMoraleLine("");
            MoraleBubble.Hide();
        }
    }
}
