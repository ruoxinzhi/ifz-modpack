using System;
using System.Collections.Generic;
using System.Text;

namespace IFZ.ModPack
{
    /// <summary>
    /// 文字放进固定矩形之前的「行预算」。TMP / uGUI Text 默认 Overflow：内容超了不会
    /// 被裁掉，而是画到框外面，压住下面的页签或按钮。每次把动态字符串写进标签前，
    /// 先用这里估一遍能放几行，超了就截断并补省略号。
    ///
    /// 宽度按「一个中文字 = 1 个字宽」估：项目中所有界面文案以中文为主，ASCII 平均
    /// 0.55。它只是排版估算，不参与裁剪判断以外的任何逻辑，估宽一点比估窄安全。
    /// </summary>
    public static class UiText
    {
        /// <summary>行高相对字号的系数。uGUI 动态字体实测在 1.0-1.2 之间，取 1.15
        /// 偏保守：宁可少放一行，也不让最后一行被裁掉半截。</summary>
        public const float LineHeightRatio = 1.15f;

        public const string Ellipsis = "…";

        /// <summary>这个高度放得下几行。字号异常时按 15pt 处理。</summary>
        public static int MaxLines(float height, int fontSize)
        {
            if (fontSize < 8) fontSize = 15;
            float line = fontSize * LineHeightRatio;
            int fit = (int)Math.Floor((height - 4f) / line);
            if (fit < 1) return 1;
            return fit > 8 ? 8 : fit;
        }

        /// <summary>显示宽度，单位是「一个中文字宽」。</summary>
        public static float WidthEm(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0f;
            float total = 0f;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\t') { total += 2f; continue; }
                total += c > 0x2E80 ? 1f : 0.55f;
            }
            return total;
        }

        /// <summary>富文本标签不占像素，算行宽前必须去掉。</summary>
        public static string StripTags(string text)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf('<') < 0) return text ?? "";
            StringBuilder sb = new StringBuilder(text.Length);
            bool inTag = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '<') { inTag = true; continue; }
                if (c == '>') { inTag = false; continue; }
                if (!inTag) sb.Append(c);
            }
            return sb.ToString();
        }

        /// <summary>
        /// 把 text 压进 maxLines 行（宽度 width、字号 size）。按作者写的换行分段，
        /// 逐段估算要几行；放不下的那一段在行尾截断并补省略号，后面的段落整段丢弃。
        /// 返回的字符串行数不会超过 maxLines。
        /// </summary>
        public static string Cap(string text, int maxLines, int fontSize, float width)
        {
            if (string.IsNullOrEmpty(text)) return text ?? "";
            if (maxLines < 1) maxLines = 1;
            if (fontSize < 8) fontSize = 15;
            float perLine = width / fontSize;
            if (perLine < 1f) perLine = 1f;

            string[] rows = text.Replace("\r", "").Split('\n');
            List<string> kept = new List<string>(rows.Length);
            int used = 0;
            for (int i = 0; i < rows.Length; i++)
            {
                int need = (int)Math.Ceiling(WidthEm(StripTags(rows[i])) / perLine);
                if (need < 1) need = 1;
                if (used + need <= maxLines)
                {
                    kept.Add(rows[i]);
                    used += need;
                    continue;
                }
                int room = maxLines - used;
                if (room > 0) kept.Add(Clip(rows[i], perLine * room - 1f));
                break;
            }
            return string.Join("\n", kept.ToArray());
        }

        /// <summary>按字宽截断到 em 以内，末尾补省略号。Cut 已经够短就原样返回。</summary>
        public static string Clip(string text, float em)
        {
            if (string.IsNullOrEmpty(text)) return text ?? "";
            if (em <= 0f) return Ellipsis;
            float total = 0f;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                float w = c == '\t' ? 2f : (c > 0x2E80 ? 1f : 0.55f);
                if (total + w > em)
                    return text.Substring(0, i) + Ellipsis;
                total += w;
            }
            return text;
        }
    }
}
