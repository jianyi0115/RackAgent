using System;
using System.Collections.Generic;
using System.Drawing.Text;
using System.Text;
using MigraDoc.DocumentObjectModel;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using Localization = RackAgent.Tools.Pdf.Localization;

namespace RackAgent.Tools.Pdf
{
    /// <summary>MigraDoc 自定义样式（前缀 RackAgent）与页面/字体/颜色渲染常量。</summary>
    internal static class PdfStyles
    {
        public const string NormalStyleName = "RackAgentNormal";
        public const string ListParagraphStyleName = "RackAgentListParagraph";
        public const string CaptionStyleName = "RackAgentCaption";
        public const string TableTextStyleName = "RackAgentTableText";
        public const int HeadingCount = 6;

        public const double PageWidthCm = 21.0;
        public const double PageHeightCm = 29.7;
        public const double PageMarginCm = 2.54;
        public const double ContentWidthCm = PageWidthCm - 2.0 * PageMarginCm;

        public const double BodyFontSizePt = 11.0;
        public const double TableFontSizePt = 10.0;
        public const double CaptionFontSizePt = 9.0;

        public const string TableHeaderShadingHex = "D9E2F3";

        // FreePDF 7.23.1 会跳过 TTC 字体集合，使用单文件 TTF 字体链（见 doc/Pdf-Generation.md 5.2）。
        public static readonly string[] BodyFontCandidates = { "SimHei", "DengXian", "Noto Sans SC", "Arial" };
        public static readonly string[] HeadingFontCandidates = { "SimHei", "DengXian", "Noto Sans SC", "Arial" };

        // Windows 常见可嵌入中文/东亚字体的优先顺序；实际可用性由 XFont 解析 + 字形覆盖校验决定。
        private static readonly string[] PreferredCjkFontFamilies =
        {
            "SimHei", "DengXian", "Noto Sans SC", "FangSong", "KaiTi",
            "STFangsong", "STKaiti", "STSong", "STXihei", "Noto Serif SC",
            "Microsoft YaHei", "Microsoft YaHei UI", "SimSun", "NSimSun",
            "Microsoft JhengHei", "Microsoft JhengHei UI", "Malgun Gothic",
            "MS Gothic", "Yu Gothic", "Yu Gothic UI", "PMingLiU", "MingLiU"
        };

        private static readonly double[] HeadingSizesPt = { 20.0, 16.0, 14.0, 12.0, 11.0, 11.0 };
        private static readonly string[] HeadingColorHex = { "1F3864", "2F5496", "1F3763", "1F3864", "1F3864", "595959" };
        private static readonly double[] HeadingSpaceBeforePt = { 18.0, 14.0, 12.0, 10.0, 8.0, 8.0 };
        private static readonly double[] HeadingSpaceAfterPt = { 8.0, 6.0, 5.0, 4.0, 4.0, 4.0 };

        public static string HeadingStyleName(int level)
        {
            if (level < 1 || level > HeadingCount)
            {
                throw new ArgumentOutOfRangeException("level");
            }

            return "RackAgentHeading" + level;
        }

        public static bool IsFontAvailable(string familyName, double pointSize)
        {
            XFont font;
            return TryCreateFont(familyName, pointSize, out font);
        }

        /// <summary>检查字体可被 FreePDF 解析且覆盖 requiredText 中的所有 CJK 字符。</summary>
        internal static bool IsFontAvailableForText(string familyName, double pointSize, string requiredText)
        {
            XFont font;
            if (!TryCreateFont(familyName, pointSize, out font))
            {
                return false;
            }

            string requiredCjk = ExtractCjkChars(requiredText);
            if (requiredCjk.Length == 0)
            {
                return true;
            }

            try
            {
                // 0 表示字体没有该码点的字形；避免 Arial 等西文字体被误判为可渲染中文。
                var pairs = GlyphHelper.GlyphIndicesFromString(requiredCjk, font);
                for (int i = 0; i < pairs.Length; i++)
                {
                    if (pairs[i].GlyphIndex == 0)
                    {
                        return false;
                    }
                }

                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// 按候选顺序选择第一个可嵌入且覆盖文本所需 CJK 字形的字体；Windows 下自动扫描已安装字体。
        /// 首选字体不可用时写入字体降级警告；没有可用中文字体时返回明确错误而不是产出乱码。
        /// </summary>
        public static string ResolveFontFamily(
            IList<string> candidates,
            double pointSize,
            string requiredText,
            IList<string> warnings,
            IEnumerable<string> installedFontFamilies = null)
        {
            if (candidates == null || candidates.Count == 0)
            {
                throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.RenderFailed"));
            }

            string preferred = candidates[0];
            bool needsCjk = ExtractCjkChars(requiredText).Length > 0;
            HashSet<string> restrictedInstalled = null;
            if (installedFontFamilies != null)
            {
                restrictedInstalled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string family in installedFontFamilies)
                {
                    if (!string.IsNullOrWhiteSpace(family))
                    {
                        restrictedInstalled.Add(family.Trim());
                    }
                }
            }

            var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string selected = TryCandidates(candidates, pointSize, requiredText, restrictedInstalled, tried);
            if (selected == null && needsCjk)
            {
                selected = TryCandidates(PreferredCjkFontFamilies, pointSize, requiredText, restrictedInstalled, tried);
                if (selected == null)
                {
                    IEnumerable<string> installed = restrictedInstalled ?? DiscoverInstalledFontFamilies();
                    foreach (string family in installed)
                    {
                        if (string.IsNullOrWhiteSpace(family) || !tried.Add(family))
                        {
                            continue;
                        }

                        if (IsFontAvailableForText(family, pointSize, requiredText))
                        {
                            selected = family;
                            break;
                        }
                    }
                }
            }

            if (selected == null)
            {
                throw new PdfDocumentException(Localization.Get(
                    needsCjk ? "Msg.Tools.Pdf.Error.NoChineseFont" : "Msg.Tools.Pdf.Error.RenderFailed"));
            }

            if (warnings != null && !string.Equals(selected, preferred, StringComparison.Ordinal))
            {
                string warning = Localization.Format("Msg.Tools.Pdf.Warning.FontFallback", preferred, selected);
                if (!Contains(warnings, warning))
                {
                    warnings.Add(warning);
                }
            }

            return selected;
        }

        private static bool TryCreateFont(string familyName, double pointSize, out XFont font)
        {
            font = null;
            if (string.IsNullOrWhiteSpace(familyName))
            {
                return false;
            }

            try
            {
                // 构造 XFont 会触发 FreePDF 的字体解析与 TTC 检查，无法嵌入的字体在此抛出。
                font = new XFont(familyName, pointSize, XFontStyleEx.Regular);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static string TryCandidates(
            IList<string> candidates,
            double pointSize,
            string requiredText,
            HashSet<string> restrictedInstalled,
            HashSet<string> tried)
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                string candidate = candidates[i];
                if (string.IsNullOrWhiteSpace(candidate))
                {
                    continue;
                }

                string trimmed = candidate.Trim();
                if (!tried.Add(trimmed))
                {
                    continue;
                }

                if (restrictedInstalled != null && !restrictedInstalled.Contains(trimmed))
                {
                    continue;
                }

                if (IsFontAvailableForText(trimmed, pointSize, requiredText))
                {
                    return trimmed;
                }
            }

            return null;
        }

        private static string ExtractCjkChars(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }

            var seen = new HashSet<char>();
            var builder = new StringBuilder();
            foreach (char c in text)
            {
                if (PdfTextWrapping.IsCjkChar(c) && seen.Add(c))
                {
                    builder.Append(c);
                }
            }

            return builder.ToString();
        }

        private static IEnumerable<string> DiscoverInstalledFontFamilies()
        {
            var names = new List<string>();
            try
            {
                using (var collection = new InstalledFontCollection())
                {
                    foreach (System.Drawing.FontFamily family in collection.Families)
                    {
                        if (family != null && !string.IsNullOrWhiteSpace(family.Name))
                        {
                            names.Add(family.Name);
                        }
                    }
                }
            }
            catch (Exception)
            {
            }

            names.Sort(StringComparer.OrdinalIgnoreCase);
            return names;
        }

        public static void ConfigureDocument(Document document, string bodyFontFamily, string headingFontFamily)
        {
            Style normal = document.Styles.AddStyle(NormalStyleName, "Normal");
            normal.Font.Name = bodyFontFamily;
            normal.Font.Size = BodyFontSizePt;
            normal.Font.Color = Colors.Black;
            normal.ParagraphFormat.Alignment = ParagraphAlignment.Left;
            normal.ParagraphFormat.SpaceAfter = Unit.FromPoint(6);
            normal.ParagraphFormat.LineSpacingRule = LineSpacingRule.Multiple;
            normal.ParagraphFormat.LineSpacing = 1.15;

            for (int level = 1; level <= HeadingCount; level++)
            {
                Style heading = document.Styles.AddStyle(HeadingStyleName(level), "Normal");
                heading.Font.Name = headingFontFamily;
                heading.Font.Size = HeadingSizesPt[level - 1];
                heading.Font.Bold = true;
                heading.Font.Italic = level == HeadingCount;
                heading.Font.Color = ColorFromHex(HeadingColorHex[level - 1]);
                heading.ParagraphFormat.SpaceBefore = Unit.FromPoint(HeadingSpaceBeforePt[level - 1]);
                heading.ParagraphFormat.SpaceAfter = Unit.FromPoint(HeadingSpaceAfterPt[level - 1]);
                heading.ParagraphFormat.KeepWithNext = true;
                heading.ParagraphFormat.KeepTogether = true;
                heading.ParagraphFormat.Alignment = ParagraphAlignment.Left;
            }

            Style list = document.Styles.AddStyle(ListParagraphStyleName, "Normal");
            list.Font.Name = bodyFontFamily;
            list.Font.Size = BodyFontSizePt;
            list.ParagraphFormat.SpaceAfter = Unit.FromPoint(4);
            list.ParagraphFormat.Alignment = ParagraphAlignment.Left;

            Style caption = document.Styles.AddStyle(CaptionStyleName, "Normal");
            caption.Font.Name = bodyFontFamily;
            caption.Font.Size = CaptionFontSizePt;
            caption.Font.Italic = true;
            caption.Font.Color = ColorFromHex("595959");
            caption.ParagraphFormat.Alignment = ParagraphAlignment.Center;
            caption.ParagraphFormat.SpaceBefore = Unit.FromPoint(3);
            caption.ParagraphFormat.SpaceAfter = Unit.FromPoint(8);

            Style tableText = document.Styles.AddStyle(TableTextStyleName, "Normal");
            tableText.Font.Name = bodyFontFamily;
            tableText.Font.Size = TableFontSizePt;
            tableText.ParagraphFormat.SpaceBefore = Unit.FromPoint(1);
            tableText.ParagraphFormat.SpaceAfter = Unit.FromPoint(1);
            tableText.ParagraphFormat.LineSpacingRule = LineSpacingRule.Single;
            tableText.ParagraphFormat.Alignment = ParagraphAlignment.Left;
        }

        public static Color ColorFromHex(string hex)
        {
            return Color.FromRgb(
                Convert.ToByte(hex.Substring(0, 2), 16),
                Convert.ToByte(hex.Substring(2, 2), 16),
                Convert.ToByte(hex.Substring(4, 2), 16));
        }

        private static bool Contains(IList<string> values, string value)
        {
            for (int i = 0; i < values.Count; i++)
            {
                if (string.Equals(values[i], value, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
