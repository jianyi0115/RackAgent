using System;
using DocumentFormat.OpenXml.Wordprocessing;

namespace RackAgent.Tools.Word
{
    /// <summary>工具集自有的段落/标题/列表/表格/题注样式与编号定义。</summary>
    internal static class WordStyles
    {
        public const string NormalStyleId = "RackAgentNormal";
        public const string ListParagraphStyleId = "RackAgentListParagraph";
        public const string CaptionStyleId = "RackAgentCaption";
        public const string TableTextStyleId = "RackAgentTableText";

        private const string BodyLatinFont = "Calibri";
        private const string BodyEastAsiaFont = "宋体";
        private const string HeadingLatinFont = "Calibri Light";
        private const string HeadingEastAsiaFont = "微软雅黑";

        public static string HeadingStyleId(int level)
        {
            if (level < 1 || level > WordLimits.HeadingCount)
            {
                throw new ArgumentOutOfRangeException("level");
            }

            return "RackAgentHeading" + level;
        }

        public static Styles CreateStyles()
        {
            var styles = new Styles();
            styles.Append(CreateDocDefaults());
            styles.Append(CreateNormalStyle());

            string[] headingSizes = { "40", "32", "28", "24", "22", "22" };
            string[] headingColors = { "1F3864", "2F5496", "1F3763", "1F3864", "1F3864", "595959" };
            string[] headingBefore = { "360", "280", "240", "200", "160", "160" };
            string[] headingAfter = { "160", "120", "100", "80", "80", "80" };
            for (int level = 1; level <= WordLimits.HeadingCount; level++)
            {
                styles.Append(CreateHeadingStyle(level, headingSizes[level - 1], headingColors[level - 1],
                    headingBefore[level - 1], headingAfter[level - 1], level == WordLimits.HeadingCount));
            }

            styles.Append(CreateListParagraphStyle());
            styles.Append(CreateCaptionStyle());
            styles.Append(CreateTableTextStyle());
            return styles;
        }

        public static AbstractNum CreateBulletAbstractNum(int abstractNumId)
        {
            var abstractNum = new AbstractNum { AbstractNumberId = abstractNumId };
            abstractNum.Append(new MultiLevelType { Val = MultiLevelValues.SingleLevel });
            abstractNum.Append(CreateLevel(NumberFormatValues.Bullet, "•"));
            return abstractNum;
        }

        public static AbstractNum CreateDecimalAbstractNum(int abstractNumId)
        {
            var abstractNum = new AbstractNum { AbstractNumberId = abstractNumId };
            abstractNum.Append(new MultiLevelType { Val = MultiLevelValues.SingleLevel });
            abstractNum.Append(CreateLevel(NumberFormatValues.Decimal, "%1."));
            return abstractNum;
        }

        public static NumberingInstance CreateNum(int numId, int abstractNumId)
        {
            var num = new NumberingInstance { NumberID = numId };
            num.Append(new AbstractNumId { Val = abstractNumId });
            return num;
        }

        private static Level CreateLevel(NumberFormatValues format, string levelText)
        {
            var level = new Level { LevelIndex = 0 };
            level.Append(new StartNumberingValue { Val = 1 });
            level.Append(new NumberingFormat { Val = format });
            level.Append(new LevelText { Val = levelText });
            level.Append(new LevelJustification { Val = LevelJustificationValues.Left });
            var paragraphProperties = new PreviousParagraphProperties();
            paragraphProperties.Append(new Indentation { Left = "720", Hanging = "360" });
            level.Append(paragraphProperties);
            return level;
        }

        private static DocDefaults CreateDocDefaults()
        {
            var defaults = new DocDefaults();

            var runDefaults = new RunPropertiesDefault();
            var runBase = new RunPropertiesBaseStyle();
            runBase.Append(CreateRunFonts(BodyLatinFont, BodyEastAsiaFont));
            runBase.Append(new Color { Val = "000000" });
            runBase.Append(new FontSize { Val = "22" });
            runDefaults.Append(runBase);
            defaults.Append(runDefaults);

            var paragraphDefaults = new ParagraphPropertiesDefault();
            var paragraphBase = new ParagraphPropertiesBaseStyle();
            paragraphBase.Append(new SpacingBetweenLines
            {
                After = "120",
                Line = "276",
                LineRule = LineSpacingRuleValues.Auto
            });
            paragraphDefaults.Append(paragraphBase);
            defaults.Append(paragraphDefaults);
            return defaults;
        }

        private static Style CreateNormalStyle()
        {
            var style = NewParagraphStyle(NormalStyleId, "RackAgent Normal", true);
            style.Append(new NextParagraphStyle { Val = NormalStyleId });
            var paragraphProperties = new StyleParagraphProperties();
            paragraphProperties.Append(new SpacingBetweenLines
            {
                After = "120",
                Line = "276",
                LineRule = LineSpacingRuleValues.Auto
            });
            style.Append(paragraphProperties);
            var runProperties = new StyleRunProperties();
            runProperties.Append(CreateRunFonts(BodyLatinFont, BodyEastAsiaFont));
            runProperties.Append(new Color { Val = "000000" });
            runProperties.Append(new FontSize { Val = "22" });
            style.Append(runProperties);
            return style;
        }

        private static Style CreateHeadingStyle(
            int level,
            string fontSize,
            string color,
            string spacingBefore,
            string spacingAfter,
            bool italic)
        {
            var style = NewParagraphStyle(HeadingStyleId(level), "RackAgent Heading " + level, false);
            style.Append(new BasedOn { Val = NormalStyleId });
            style.Append(new NextParagraphStyle { Val = NormalStyleId });

            var paragraphProperties = new StyleParagraphProperties();
            paragraphProperties.Append(new KeepNext());
            paragraphProperties.Append(new KeepLines());
            paragraphProperties.Append(new SpacingBetweenLines
            {
                Before = spacingBefore,
                After = spacingAfter,
                Line = "240",
                LineRule = LineSpacingRuleValues.Auto
            });
            paragraphProperties.Append(new OutlineLevel { Val = level - 1 });
            style.Append(paragraphProperties);

            var runProperties = new StyleRunProperties();
            runProperties.Append(CreateRunFonts(HeadingLatinFont, HeadingEastAsiaFont));
            runProperties.Append(new Bold());
            if (italic)
            {
                runProperties.Append(new Italic());
            }

            runProperties.Append(new Color { Val = color });
            runProperties.Append(new FontSize { Val = fontSize });
            style.Append(runProperties);
            return style;
        }

        private static Style CreateListParagraphStyle()
        {
            var style = NewParagraphStyle(ListParagraphStyleId, "RackAgent List Paragraph", false);
            style.Append(new BasedOn { Val = NormalStyleId });
            style.Append(new NextParagraphStyle { Val = NormalStyleId });

            var paragraphProperties = new StyleParagraphProperties();
            paragraphProperties.Append(new SpacingBetweenLines
            {
                After = "80",
                Line = "276",
                LineRule = LineSpacingRuleValues.Auto
            });
            paragraphProperties.Append(new Indentation { Left = "720", Hanging = "360" });
            style.Append(paragraphProperties);
            return style;
        }

        private static Style CreateCaptionStyle()
        {
            var style = NewParagraphStyle(CaptionStyleId, "RackAgent Caption", false);
            style.Append(new BasedOn { Val = NormalStyleId });
            style.Append(new NextParagraphStyle { Val = NormalStyleId });

            var paragraphProperties = new StyleParagraphProperties();
            paragraphProperties.Append(new SpacingBetweenLines
            {
                Before = "60",
                After = "160",
                Line = "240",
                LineRule = LineSpacingRuleValues.Auto
            });
            paragraphProperties.Append(new Justification { Val = JustificationValues.Center });
            style.Append(paragraphProperties);

            var runProperties = new StyleRunProperties();
            runProperties.Append(new Italic());
            runProperties.Append(new Color { Val = "595959" });
            runProperties.Append(new FontSize { Val = "18" });
            style.Append(runProperties);
            return style;
        }

        private static Style CreateTableTextStyle()
        {
            var style = NewParagraphStyle(TableTextStyleId, "RackAgent Table Text", false);
            style.Append(new BasedOn { Val = NormalStyleId });
            style.Append(new NextParagraphStyle { Val = NormalStyleId });

            var paragraphProperties = new StyleParagraphProperties();
            paragraphProperties.Append(new SpacingBetweenLines
            {
                Before = "20",
                After = "20",
                Line = "240",
                LineRule = LineSpacingRuleValues.Auto
            });
            style.Append(paragraphProperties);
            var runProperties = new StyleRunProperties();
            runProperties.Append(new FontSize { Val = "20" });
            style.Append(runProperties);
            return style;
        }

        private static Style NewParagraphStyle(string styleId, string name, bool isDefault)
        {
            var style = new Style
            {
                Type = StyleValues.Paragraph,
                StyleId = styleId,
                CustomStyle = true,
                Default = isDefault
            };
            style.Append(new StyleName { Val = name });
            return style;
        }

        private static RunFonts CreateRunFonts(string latin, string eastAsia)
        {
            return new RunFonts
            {
                Ascii = latin,
                HighAnsi = latin,
                EastAsia = eastAsia,
                ComplexScript = latin,
                Hint = FontTypeHintValues.EastAsia
            };
        }

        /// <summary>判断样式 ID 是否为本工具集样式。</summary>
        public static bool IsOwnStyleId(string styleId)
        {
            if (string.IsNullOrEmpty(styleId))
            {
                return false;
            }

            return string.Equals(styleId, NormalStyleId, StringComparison.Ordinal) ||
                   string.Equals(styleId, ListParagraphStyleId, StringComparison.Ordinal) ||
                   string.Equals(styleId, CaptionStyleId, StringComparison.Ordinal) ||
                   string.Equals(styleId, TableTextStyleId, StringComparison.Ordinal) ||
                   styleId.StartsWith("RackAgentHeading", StringComparison.Ordinal);
        }
    }
}
