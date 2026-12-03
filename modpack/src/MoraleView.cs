using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>
    /// 士气可见化。
    ///
    /// L1：心情掉到低档时，HUD 多一行「人心不稳 · 疲惫 · 效率 -18%」，正常档完全不出现。
    /// L2：接管原版士气悬浮面板（MoodCanvas）。原版只给一个档位名，玩家不知道
    ///     「为什么低、该怎么办」；这里在它自己填完文本后追加两行，位置/字体/交互全原生。
    ///
    /// 只读 Mood，不写 Mood：加餐、放假这类效果仍然走原版 AddModifier，不直接改数值。
    /// </summary>
    public static class MoraleView
    {
        /// <summary>低档线：0 是最差档，1 是次差档。再高就不打扰玩家。</summary>
        public const int LowLevel = 1;

        /// <summary>是否该在 HUD 提示。</summary>
        public static bool IsLow(int level) { return level >= 0 && level <= LowLevel; }

        /// <summary>L1 文案。level 未知（-1）或正常时返回空串。</summary>
        public static string HudLine(int level, float efficiency)
        {
            if (!IsLow(level)) return "";
            string eff = "";
            if (efficiency > 0f && efficiency < 0.999f)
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
            if (t.Contains("food") || t.Contains("hunger") || t.Contains("eat") || t.Contains("ration"))
                return "补口粮，或把配给调回正常。";
            if (t.Contains("hous") || t.Contains("living") || t.Contains("quarter") || t.Contains("capacity"))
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
            return "先改善居住和伙食，这两项见效最快。";
        }

        /// <summary>拼 L2 追加块。无原因也无建议时返回空串，面板保持原样。</summary>
        public static string PanelNote(IList<string> reasons, string worstId)
        {
            string why = Why(reasons);
            string advice = "怎么办：" + AdviceFor(worstId);
            if (why.Length == 0 && string.IsNullOrEmpty(worstId)) return "";
            return (why.Length > 0 ? "\n" + why : "") + "\n" + advice;
        }
    }

    public static class MoralePatches
    {
        private const string HarmonyId = "ifz.modpack.morale";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);

        private static Type _controllerType;
        private static PropertyInfo _pLevel;
        private static MethodInfo _mEfficiency, _mLevelName;
        private static object _instance;
        private static float _nextResolve, _nextHud;

        private static Type _canvasType;
        private static FieldInfo _fDescription, _fMoodText;
        private static PropertyInfo _pModifiers;
        private static PropertyInfo _pModifierId, _pModifierDesc, _pModifierValue;
        private static Type _modifierType;
        private static bool _warnedPanel;

        public static bool Applied { get; private set; }
        public static bool PanelBound { get; private set; }
        /// <summary>最近一次 HUD 判断用的档位，-1 = 读不到。</summary>
        public static int LastLevel { get; private set; }
        private static int _cachedLevel = -1;
        private static float _cachedEff = -1f;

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
            _mLevelName = _controllerType.GetMethod("GetCurrentMoodLevelName",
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

        /// <summary>只绑定数据面；Harmony 失败不影响 HUD 行。</summary>
        private static void BindPanel()
        {
            PanelBound = false;
            try
            {
                _canvasType = ReflectionUtil.FindType("Gameplay.Mood.MoodCanvas");
                if (_canvasType == null) return;
                _fDescription = _canvasType.GetField("_moodDescriptionText",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                _fMoodText = _canvasType.GetField("_moodText",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                _pModifiers = _controllerType.GetProperty("MoodModifiers",
                    BindingFlags.Public | BindingFlags.Instance);

                Type modifierList = _pModifiers == null ? null : _pModifiers.PropertyType;
                _modifierType = modifierList != null && modifierList.IsGenericType
                    ? modifierList.GetGenericArguments()[0] : null;
                if (_modifierType != null)
                {
                    _pModifierId = _modifierType.GetProperty("MoodModifierId",
                        BindingFlags.Public | BindingFlags.Instance);
                    _pModifierDesc = _modifierType.GetProperty("ModifierDescription",
                        BindingFlags.Public | BindingFlags.Instance);
                    _pModifierValue = _modifierType.GetProperty("ModifierValue",
                        BindingFlags.Public | BindingFlags.Instance);
                }

                MethodInfo enter = _canvasType.GetMethod("OnPointerEnter",
                    BindingFlags.Public | BindingFlags.Instance);
                if (enter == null)
                {
                    ModPackLog.VerboseInfo("morale: MoodCanvas.OnPointerEnter missing");
                    return;
                }
                Harmony.Patch(enter, null, new HarmonyMethod(typeof(MoralePatches)
                    .GetMethod("EnterPostfix", BindingFlags.Public | BindingFlags.Static)));
                PanelBound = _fDescription != null && _pModifiers != null && _pModifierValue != null;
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
            _cachedLevel = level;
            _cachedEff = eff;
            ModPackHud.SetMoraleLine(MoraleView.HudLine(level, eff));
        }

        /// <summary>原版面板填完文本后追加「为什么 / 怎么办」。失败就什么都不改。</summary>
        public static void EnterPostfix(object __instance)
        {
            if (!PanelBound || __instance == null || _fDescription == null) return;
            try
            {
                object text = _fDescription.GetValue(__instance);
                if (text == null) return;
                string current = GetString(text, "text");
                if (current != null && current.Contains("为什么：")) return;   // 已经加过

                var reasons = new List<string>();
                string worstId = "";
                float worst = 0f;
                if (_instance != null && _pModifiers != null)
                {
                    IEnumerable mods = _pModifiers.GetValue(_instance, null) as IEnumerable;
                    if (mods != null)
                    {
                        foreach (object m in mods)
                        {
                            if (m == null) continue;
                            float v = _pModifierValue == null ? 0f
                                : Convert.ToSingle(_pModifierValue.GetValue(m, null));
                            if (v >= -0.01f) continue;                 // 只列负向
                            string desc = _pModifierDesc == null ? null
                                : _pModifierDesc.GetValue(m, null) as string;
                            string id = _pModifierId == null ? "" : _pModifierId.GetValue(m, null) as string;
                            reasons.Add(string.IsNullOrEmpty(desc) ? id : desc);
                            if (v < worst) { worst = v; worstId = id ?? ""; }
                        }
                    }
                }
                string note = MoraleView.PanelNote(reasons, worstId);
                if (note.Length == 0) return;
                SetString(text, "text", (current ?? "") + note);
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

        private static string GetString(object obj, string member)
        {
            PropertyInfo p = obj.GetType().GetProperty(member, BindingFlags.Public | BindingFlags.Instance);
            if (p == null) return null;
            return p.GetValue(obj, null) as string;
        }

        private static void SetString(object obj, string member, string value)
        {
            PropertyInfo p = obj.GetType().GetProperty(member, BindingFlags.Public | BindingFlags.Instance);
            if (p != null && p.CanWrite) p.SetValue(obj, value, null);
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
            _mLevelName = null;
            _canvasType = null;
            _fDescription = null;
            _fMoodText = null;
            _pModifiers = null;
            _pModifierId = null;
            _pModifierDesc = null;
            _pModifierValue = null;
            _modifierType = null;
            ResetSession();
            MoraleBubble.Remove();
        }

        public static void ResetSession()
        {
            _instance = null;
            _nextResolve = _nextHud = 0f;
            _warnedPanel = false;
            LastLevel = -1;
            _cachedLevel = -1;
            _cachedEff = -1f;
            ModPackHud.SetMoraleLine("");
            MoraleBubble.Hide();
        }
    }
}
