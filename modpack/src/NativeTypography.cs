using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace IFZ.ModPack
{
    /// <summary>Preserves readable type when an owned panel fits a smaller native canvas.</summary>
    internal static class NativeTypography
    {
        private sealed class Size { internal float Original, Minimum, Maximum = float.PositiveInfinity; }
        private static readonly ConditionalWeakTable<object, Size> Sizes = new ConditionalWeakTable<object, Size>();
        private static readonly ConditionalWeakTable<object, Size> Controls = new ConditionalWeakTable<object, Size>();
        private static readonly Dictionary<Type, MethodInfo> Measurements = new Dictionary<Type, MethodInfo>();

        internal static void Register(object label, float size, float scale, float minimum = 0f, float maximum = float.PositiveInfinity)
        {
            if (label == null) return;
            Sizes.Remove(label);
            Sizes.Add(label, new Size { Original = size, Minimum = minimum > 0f ? minimum : size >= 14f ? 14f : 12f, Maximum = maximum });
            ApplyOne(label, scale);
        }

        internal static void RegisterControl(object button, float height, float scale, float maximum = float.PositiveInfinity)
        {
            if (button == null) return;
            Controls.Remove(button);
            Controls.Add(button, new Size { Original = height, Minimum = 32f, Maximum = maximum });
            ApplyControl(button, scale);
        }

        private static void ApplyControl(object button, float scale)
        {
            Size size;
            if (!Controls.TryGetValue(button, out size)) return;
            object go = NativeSkin.FindMember(button, "gameObject");
            object rect = NativeSkin.FindMember(go, "transform");
            object delta = NativeSkin.FindMember(rect, "sizeDelta");
            if (delta == null) return;
            NativeSkin.Set(delta, "y", Math.Min(size.Maximum, Math.Max(size.Original, size.Minimum / Math.Max(.1f, scale))));
            NativeSkin.Set(rect, "sizeDelta", delta);
        }

        internal static void Apply(object root, Type textType, float scale, Type buttonType = null)
        {
            if (!NativeMount.Alive(root) || textType == null) return;
            MethodInfo get = root.GetType().GetMethod("GetComponentsInChildren", new[] { typeof(Type), typeof(bool) });
            Array labels = get == null ? null : get.Invoke(root, new object[] { textType, true }) as Array;
            if (labels == null) return;
            foreach (object label in labels) ApplyOne(label, scale);
            if (buttonType != null)
            {
                Array buttons = get.Invoke(root, new object[] { buttonType, true }) as Array;
                if (buttons != null) foreach (object button in buttons) ApplyControl(button, scale);
            }
        }

        private static void ApplyOne(object label, float scale)
        {
            Size size;
            if (!NativeMount.Alive(label) || !Sizes.TryGetValue(label, out size)) return;
            float font = Math.Min(size.Maximum, Math.Max(size.Original, size.Minimum / Math.Max(.1f, scale)));
            NativeSkin.Set(label, "fontSize", font);
            if (font <= size.Original) return;
            object transform = NativeSkin.FindMember(label, "rectTransform")
                ?? NativeSkin.FindMember(NativeSkin.FindMember(label, "gameObject"), "transform");
            float height = Number(NativeSkin.FindMember(NativeSkin.FindMember(transform, "rect"), "height"));
            if (height <= 0f) return;
            float lineHeight = font * 1.25f;
            MethodInfo measure = Measurement(label);
            if (measure != null)
                try
                {
                    object preferred = measure.Invoke(label, new object[] { "国Ag", 10000f, float.PositiveInfinity });
                    float actual = Number(NativeSkin.FindMember(preferred, "y"));
                    if (actual > 0f) lineHeight = actual;
                }
                catch (TargetInvocationException) { }
            // A size floor cannot enlarge glyphs beyond the owned row's fixed height.
            if (lineHeight > height - 2f)
                NativeSkin.Set(label, "fontSize", Math.Max(size.Original, font * Math.Max(1f, height - 2f) / lineHeight));
        }

        internal static MethodInfo Measurement(object label)
        {
            Type type = label.GetType(); MethodInfo measure;
            if (!Measurements.TryGetValue(type, out measure))
            {
                measure = type.GetMethod("GetPreferredValues", new[] { typeof(string), typeof(float), typeof(float) });
                Measurements[type] = measure;
            }
            return measure;
        }

        internal static float FontSize(object label, float fallback)
        {
            float size = Number(NativeSkin.FindMember(label, "fontSize"));
            return size > 0f ? size : fallback;
        }

        internal static string Cap(object label, string text, float width, float height, int size)
        {
            if (string.IsNullOrEmpty(text)) return text ?? "";
            float font = FontSize(label, size);
            if (Fits(label, text, width, height, font)) return text;
            string plain = UiText.StripTags(text);
            int[] elements = System.Globalization.StringInfo.ParseCombiningCharacters(plain);
            int low = 0, high = elements.Length;
            while (low < high)
            {
                int mid = (low + high + 1) / 2;
                int end = mid == elements.Length ? plain.Length : elements[mid];
                if (Fits(label, plain.Substring(0, end) + UiText.Ellipsis, width, height, font)) low = mid;
                else high = mid - 1;
            }
            return plain.Substring(0, low == elements.Length ? plain.Length : elements[low]) + UiText.Ellipsis;
        }

        internal static bool Fits(object label, string text, float width, float height, float font)
        {
            if (label != null)
            {
                MethodInfo measure = Measurement(label);
                if (measure != null)
                {
                    try
                    {
                        object preferred = measure.Invoke(label, new object[] { text, Math.Max(1f, width - 4f), float.PositiveInfinity });
                        float wanted = Number(NativeSkin.FindMember(preferred, "y"));
                        float wantedWidth = Number(NativeSkin.FindMember(preferred, "x"));
                        if (wanted > 0f) return wanted <= height - 4f && wantedWidth <= width - 3f;
                    }
                    catch (TargetInvocationException) { /* A font still loading uses the conservative line budget below. */ }
                }
            }
            float perLine = Math.Max(1f, (width - 4f) / font);
            int lines = 0;
            foreach (string row in UiText.StripTags(text).Replace("\r", "").Split('\n'))
                lines += Math.Max(1, (int)Math.Ceiling(UiText.WidthEm(row) / perLine));
            return lines * font * 1.25f <= height - 4f;
        }

        internal static float Number(object value)
        { return value == null ? 0f : Convert.ToSingle(value); }
    }
}
