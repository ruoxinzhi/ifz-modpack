using System;
using System.Collections;
using System.Reflection;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>形态 1 的纯计算部分：显示条件、三档配色、距离缩放与淡出。</summary>
    public static class MoraleBubbleMath
    {
        /// <summary>超过这个距离就不显示——远到看不清，还挂着只会挡视野。</summary>
        public const float MaxDistance = 180f;
        /// <summary>从这个距离开始淡出。</summary>
        public const float FadeFrom = 120f;
        /// <summary>气泡离基地原点的世界高度（米）。太低会埋进屋顶，太高会脱离建筑。</summary>
        public const float HeightOffset = 8f;
        public const float BaseScale = 1f;
        public const float MinScale = 0.55f;

        public static bool ShouldShow(int level)
        {
            return level >= 0 && level <= 1;
        }

        /// <summary>三档配色：1 = 疲惫（琥珀），0 = 濒临崩溃（红）。正常档不显示。</summary>
        public static void Tint(int level, out float r, out float g, out float b)
        {
            if (level <= 0) { r = 0.92f; g = 0.22f; b = 0.18f; return; }
            r = 1.00f; g = 0.62f; b = 0.18f;
        }

        public static float ScaleFor(float distance)
        {
            if (distance <= 0f) return BaseScale;
            float s = 1f - distance / (MaxDistance * 1.8f);
            if (s < MinScale) s = MinScale;
            if (s > BaseScale) s = BaseScale;
            return s;
        }

        /// <summary>远处淡出，避免一个小点悬在天边。</summary>
        public static float AlphaFor(float distance)
        {
            if (distance >= MaxDistance) return 0f;
            if (distance <= FadeFrom) return 1f;
            return 1f - (distance - FadeFrom) / (MaxDistance - FadeFrom);
        }

        /// <summary>气泡文字：说状态，必要时带真实效率损失。</summary>
        public static string TextFor(int level, float efficiency)
        {
            if (!ShouldShow(level)) return "";
            string head = level <= 0 ? "濒临崩溃" : "人心不稳";
            if (efficiency > 0f && efficiency < 0.999f)
            {
                int down = (int)((1f - efficiency) * 100f + 0.5f);
                if (down > 0) return head + " · -" + down + "%";
            }
            return head;
        }

        /// <summary>最差档的呼吸动画：0.85 ~ 1.0 之间来回。</summary>
        public static float Pulse(int level, float time)
        {
            if (level > 0) return 1f;
            float phase = (time * 3.2f) % 6.2831855f;
            float tri = phase < 3.1415927f ? phase / 3.1415927f : 2f - phase / 3.1415927f;
            return 0.85f + 0.15f * tri;
        }
    }

    /// <summary>
    /// 士气低档的纯状态追踪器。2026-11-29 起不再画世界气泡：
    /// 自建的世界空间画布属于另起炉灶，违反「全部用官方界面」的约束，已经撤掉。
    /// 这里只保留「哪一档该提醒、提醒什么」的判断，供官方悬浮面板（MoodCanvas）
    /// 追加文本时复用同一套口径。不创建任何 GameObject / Canvas / Text / Image。
    /// </summary>
    public static class MoraleBubble
    {
        private static string _lastText = "";

        /// <summary>气泡已经撤掉，屏幕上永远没有自建物件。</summary>
        public static bool Visible { get { return false; } }
        public static string LastText { get { return _lastText; } }

        /// <summary>基地坐标，测试可替换。保留入口是为了不破坏既有调用契约。</summary>
        public static Func<Vector3?> Anchor;

        public static void Tick(int level, float efficiency)
        {
            if (!MoraleBubbleMath.ShouldShow(level)) { _lastText = ""; return; }
            _lastText = MoraleBubbleMath.TextFor(level, efficiency);
        }

        public static void Hide() { _lastText = ""; }

        public static void Remove() { _lastText = ""; Anchor = null; }
    }
}
