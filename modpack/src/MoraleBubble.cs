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
    /// 形态 1：基地头顶一个状态气泡（世界空间小画布，始终朝向相机）。
    ///
    /// 为什么只做一个：原版心情是全局值，不是每人一个。全员头顶图标是假精度，
    /// 人一多就糊；基地上面的一个泡反而信息准确——它代表“这个殖民地现在的状态”。
    ///
    /// 全部反射构建，不依赖任何 prefab / sprite；关掉 mod、切图、读档都会销毁。
    /// </summary>
    public static class MoraleBubble
    {
        private static object _root, _bg, _label;
        private static object _cameraTransform;
        private static Type _goType, _canvasType, _imageType, _textType;
        private static MethodInfo _add;
        private static bool _built;
        private static bool _warned;
        private static float _lastAlpha = 1f;
        private static string _lastText = "";

        public static bool Visible { get; private set; }
        public static string LastText { get { return _lastText; } }

        /// <summary>基地坐标，测试可替换。</summary>
        public static Func<Vector3?> Anchor;
        private static Vector3 _anchorCache;
        private static float _anchorAt = -1f;
        private const float AnchorRefresh = 0.5f;

        public static void Tick(int level, float efficiency)
        {
            if (!MoraleBubbleMath.ShouldShow(level))
            {
                Hide();
                return;
            }
            Vector3? anchor = AnchorValue();
            if (!anchor.HasValue) { Hide(); return; }
            if (!Ensure()) { Hide(); return; }
            // 锚点每 0.5s 刷新一次：HQ 不会瞬移，但每帧反射查一次纯属浪费。
            if (Time.unscaledTime >= _anchorAt || _anchorAt < 0f)
            {
                _anchorAt = Time.unscaledTime + AnchorRefresh;
                _anchorCache = anchor.Value;
            }

            try
            {
                Vector3 pos = new Vector3(_anchorCache.x, _anchorCache.y + MoraleBubbleMath.HeightOffset, _anchorCache.z);
                SetT(_root, "position", pos);

                float distance = DistanceTo(pos);
                float alpha = MoraleBubbleMath.AlphaFor(distance);
                if (alpha <= 0.01f) { SetActive(_root, false); Visible = false; return; }

                float pulse = MoraleBubbleMath.Pulse(level, Time.unscaledTime);
                float scale = 0.01f * MoraleBubbleMath.ScaleFor(distance) * pulse;
                SetT(_root, "localScale", new Vector3(scale, scale, scale));
                Billboard();

                string text = MoraleBubbleMath.TextFor(level, efficiency);
                if (!string.Equals(text, _lastText, StringComparison.Ordinal))
                {
                    _lastText = text;
                    Set(_label, "text", text);
                }
                float r, g, b;
                MoraleBubbleMath.Tint(level, out r, out g, out b);
                _lastAlpha = alpha;
                SetColor(_bg, r, g, b, 0.92f * alpha);
                SetColor(_label, 1f, 0.97f, 0.92f, alpha);
                SetActive(_root, true);
                Visible = true;
            }
            catch (Exception e)
            {
                if (!_warned) { _warned = true; ModPackLog.Warn("morale bubble: " + e.Message); }
                Hide();
            }
        }

        private static Vector3? AnchorValue()
        {
            Func<Vector3?> custom = Anchor;
            if (custom != null)
            {
                try { return custom(); }
                catch (Exception) { return null; }
            }
            try
            {
                Type hq = ReflectionUtil.FindType("Controllers.HqController");
                if (hq == null) return null;
                PropertyInfo main = hq.GetProperty("MainHeadquarter",
                    BindingFlags.Public | BindingFlags.Static);
                object structure = main == null ? null : main.GetValue(null, null);
                if (structure == null) return null;
                PropertyInfo pos = structure.GetType().GetProperty("Position",
                    BindingFlags.Public | BindingFlags.Instance);
                if (pos != null) return (Vector3)pos.GetValue(structure, null);
                UnityEngine.Component c = structure as UnityEngine.Component;
                return c == null ? (Vector3?)null : c.transform.position;
            }
            catch (Exception) { return null; }
        }

        private static float DistanceTo(Vector3 world)
        {
            try
            {
                object cam = ReflectionUtil.FindType("UnityEngine.Camera")
                    .GetProperty("main", BindingFlags.Public | BindingFlags.Static)
                    .GetValue(null, null);
                if (cam == null) return 0f;
                PropertyInfo p = cam.GetType().GetProperty("transform",
                    BindingFlags.Public | BindingFlags.Instance);
                object tr = p == null ? null : p.GetValue(cam, null);
                if (tr == null) return 0f;
                Vector3 cp = (Vector3)tr.GetType().GetProperty("position").GetValue(tr, null);
                return Vector3.Distance(cp, world);
            }
            catch (Exception) { return 0f; }
        }

        private static void Billboard()
        {
            try
            {
                if (_cameraTransform == null)
                {
                    object cam = ReflectionUtil.FindType("UnityEngine.Camera")
                        .GetProperty("main", BindingFlags.Public | BindingFlags.Static)
                        .GetValue(null, null);
                    _cameraTransform = cam == null ? null
                        : cam.GetType().GetProperty("transform").GetValue(cam, null);
                }
                if (_cameraTransform == null) return;
                PropertyInfo rot = _cameraTransform.GetType().GetProperty("rotation");
                object q = rot.GetValue(_cameraTransform, null);
                SetT(_root, "rotation", q);
            }
            catch (Exception) { }
        }

        private static bool Ensure()
        {
            if (_built && NativeMount.Alive(_root)) return true;
            if (_built) Remove();                     // 场景把对象带走了，重建
            if (!Bind()) return false;
            try
            {
                _root = Activator.CreateInstance(_goType, new object[] { "IFZ.MoraleBubble" });
                Type rectType = ReflectionUtil.FindType("UnityEngine.RectTransform");
                if (rectType != null) { try { _add.Invoke(_root, new object[] { rectType }); } catch (Exception) { } }
                _add.Invoke(_root, new object[] { _canvasType });
                object canvas = _root;
                PropertyInfo renderMode = _canvasType.GetProperty("renderMode");
                if (renderMode != null)
                {
                    Type t = renderMode.PropertyType;
                    renderMode.SetValue(canvas, Enum.ToObject(t, 2), null);   // WorldSpace
                }
                Set(canvas, "sortingOrder", 30000);
                SetT(_root, "localScale", new Vector3(0.01f, 0.01f, 0.01f));

                _bg = Child("Bg", 220f, 64f);
                object bgImage = _add.Invoke(_bg, new object[] { _imageType });
                Set(bgImage, "raycastTarget", false);
                SetColor(bgImage, 1f, 0.62f, 0.18f, 0.92f);

                _label = Child("Label", 210f, 54f);
                _label = _add.Invoke(_label, new object[] { _textType });
                Set(_label, "raycastTarget", false);
                PropertyInfo align = _label.GetType().GetProperty("alignment");
                if (align != null)
                {
                    // 气泡优先用 uGUI Text（TextAnchor，4 = MiddleCenter），找不到时
                    // 才退回 TMP。原来的 if 只处理 TextAnchor，走 TMP 兜底时对齐就
                    // 没人设，会退回左上；这里按类型取名字，两条路都覆盖。
                    string want = align.PropertyType.Name == "TextAnchor" ? "MiddleCenter" : "Center";
                    try { Set(_label, "alignment", Enum.Parse(align.PropertyType, want)); }
                    catch (Exception e) { ModPackLog.Warn("bubble align: " + e.Message); }
                }
                Set(_label, "text", "人心不稳");
                SetColor(_label, 1f, 0.97f, 0.92f, 1f);
                PropertyInfo overflow = _label.GetType().GetProperty("horizontalOverflow");
                if (overflow != null && overflow.PropertyType.Name == "HorizontalWrapMode")
                    Set(_label, "horizontalOverflow", Enum.ToObject(overflow.PropertyType, 1));  // Overflow
                ApplyFont(_label);

                _built = true;
                _lastAlpha = -1f;
                _lastText = "";
                return true;
            }
            catch (Exception e)
            {
                if (!_warned) { _warned = true; ModPackLog.Warn("morale bubble build: " + e.Message); }
                Remove();
                return false;
            }
        }

        private static object Child(string name, float w, float h)
        {
            object go = Activator.CreateInstance(_goType, new object[] { name });
            Parent(go, _root);
            // 顺序在这里是致命的：new GameObject 只有普通 Transform，Transform 上没有
            // sizeDelta / anchoredPosition，赋值会被 Set() 静默丢掉；等 AddComponent<Image>
            // 因为 [RequireComponent(typeof(RectTransform))] 补上 RectTransform 时，
            // 尺寸早就过去了，气泡会退回默认的 100x100 方块，文字压在方块外面。
            Type rectType = ReflectionUtil.FindType("UnityEngine.RectTransform");
            if (rectType != null)
            {
                try { _add.Invoke(go, new object[] { rectType }); }
                catch (Exception e) { ModPackLog.VerboseInfo("bubble rect: " + e.Message); }
            }
            object rt = go.GetType().GetProperty("transform").GetValue(go, null);
            Set(rt, "sizeDelta", new Vector2(w, h));
            Set(rt, "anchoredPosition", new Vector2(0f, 0f));
            SetT(go, "localPosition", new Vector3(0f, 0f, 0f));
            // 写一次读一次：万一引擎还把 Transform 留在原地，至少在日志里留下证据，
            // 不至于又变成「看起来没坏但就是不对」。
            VerifySize(rt, w, h);
            return go;
        }

        private static void VerifySize(object rectTransform, float w, float h)
        {
            try
            {
                PropertyInfo p = rectTransform.GetType().GetProperty("sizeDelta");
                if (p == null) return;
                object back = p.GetValue(rectTransform, null);
                if (!(back is Vector2)) return;
                Vector2 v = (Vector2)back;
                if (Math.Abs(v.x - w) > 0.5f || Math.Abs(v.y - h) > 0.5f)
                    ModPackLog.Warn("bubble size did not take: want " + w + "x" + h
                                    + ", got " + v.x + "x" + v.y);
            }
            catch (Exception) { }
        }

        private static void ApplyFont(object text)
        {
            try
            {
                Type fontType = ReflectionUtil.FindType("UnityEngine.Font");
                MethodInfo create = fontType == null ? null : fontType.GetMethod(
                    "CreateDynamicFontFromOSFont", BindingFlags.Public | BindingFlags.Static,
                    null, new Type[] { typeof(string), typeof(int) }, null);
                if (create == null) return;
                string[] names = { "Microsoft YaHei", "微软雅黑", "SimHei", "Noto Sans CJK SC" };
                for (int i = 0; i < names.Length; i++)
                {
                    object font = null;
                    try { font = create.Invoke(null, new object[] { names[i], 28 }); }
                    catch (Exception) { }
                    if (font == null) continue;
                    Set(text, "font", font);
                    Set(text, "fontSize", 28);
                    break;
                }
            }
            catch (Exception) { }
        }

        private static bool Bind()
        {
            if (_goType != null) return true;
            _goType = ReflectionUtil.FindType("UnityEngine.GameObject");
            _canvasType = ReflectionUtil.FindType("UnityEngine.Canvas");
            _imageType = ReflectionUtil.FindType("UnityEngine.UI.Image");
            _textType = ReflectionUtil.FindType("UnityEngine.UI.Text")
                        ?? ReflectionUtil.FindType("TMPro.TextMeshProUGUI");
            if (_goType == null || _canvasType == null || _imageType == null || _textType == null)
            {
                ModPackLog.VerboseInfo("morale bubble: uGUI types missing");
                return false;
            }
            _add = _goType.GetMethod("AddComponent", new Type[] { typeof(Type) });
            return _add != null;
        }

        private static void Parent(object child, object parent)
        {
            try
            {
                object ct = child.GetType().GetProperty("transform").GetValue(child, null);
                object pt = parent.GetType().GetProperty("transform").GetValue(parent, null);
                MethodInfo set = ct.GetType().GetMethod("SetParent", new Type[] { pt.GetType(), typeof(bool) });
                if (set != null) { set.Invoke(ct, new object[] { pt, false }); return; }
                ct.GetType().GetMethod("SetParent", new Type[] { pt.GetType() }).Invoke(ct, new object[] { pt });
            }
            catch (Exception) { }
        }

        private static object TransformOf(object go)
        {
            if (go == null) return null;
            PropertyInfo p = go.GetType().GetProperty("transform",
                BindingFlags.Public | BindingFlags.Instance);
            return p == null ? null : p.GetValue(go, null);
        }

        private static void SetT(object go, string member, object value)
        {
            Set(TransformOf(go), member, value);
        }

        private static void SetColor(object target, float r, float g, float b, float a)
        {
            try
            {
                Type colorType = ReflectionUtil.FindType("UnityEngine.Color");
                if (colorType == null) return;
                PropertyInfo p = target.GetType().GetProperty("color");
                if (p != null && p.CanWrite)
                    p.SetValue(target, Activator.CreateInstance(colorType, r, g, b, a), null);
            }
            catch (Exception) { }
        }

        private static void SetActive(object go, bool active)
        {
            try
            {
                MethodInfo m = go.GetType().GetMethod("SetActive", new Type[] { typeof(bool) });
                if (m != null) m.Invoke(go, new object[] { active });
            }
            catch (Exception) { }
        }

        private static void Set(object target, string member, object value)
        {
            if (target == null || value == null) return;
            try
            {
                Type t = target.GetType();
                PropertyInfo p = t.GetProperty(member, BindingFlags.Public | BindingFlags.Instance);
                if (p != null && p.CanWrite) { p.SetValue(target, value, null); return; }
                FieldInfo f = t.GetField(member, BindingFlags.Public | BindingFlags.Instance);
                if (f != null) f.SetValue(target, value);
            }
            catch (Exception) { }
        }

        public static void Hide()
        {
            Visible = false;
            _lastText = "";
            if (NativeMount.Alive(_root)) SetActive(_root, false);
        }

        public static void Remove()
        {
            Visible = false;
            _built = false;
            _lastText = "";
            _lastAlpha = -1f;
            _cameraTransform = null;
            if (_root != null)
            {
                try
                {
                    MethodInfo destroy = ReflectionUtil.FindType("UnityEngine.Object")
                        .GetMethod("Destroy", new Type[] { typeof(UnityEngine.Object) });
                    UnityEngine.Object obj = _root as UnityEngine.Object;
                    if (destroy != null && obj != null) destroy.Invoke(null, new object[] { obj });
                }
                catch (Exception) { }
            }
            _root = _bg = _label = null;
        }
    }
}
