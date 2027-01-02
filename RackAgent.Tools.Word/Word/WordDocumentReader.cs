using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Localization = RackAgent.Tools.Word.Localization;

namespace RackAgent.Tools.Word
{
    /// <summary>读取 .docx 并尽量还原为 Markdown 近似文本。</summary>
    internal static class WordDocumentReader
    {
        public static string Read(string fullPath)
        {
            try
            {
                var file = new FileInfo(fullPath);
                if (!file.Exists)
                {
                    throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.DocumentMissing"));
                }

                if (file.Length > WordLimits.MaxReadFileBytes)
                {
                    throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.ReadTooLarge"));
                }

                if (!HasZipSignature(fullPath))
                {
                    throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.NotValidDocx"));
                }

                using (WordprocessingDocument package = WordprocessingDocument.Open(fullPath, false))
                {
                    return ReadPackage(package);
                }
            }
            catch (WordDocumentException)
            {
                throw;
            }
            catch (IOException ex)
            {
                int code = ex.HResult & 0xFFFF;
                if (code == 0x20 || code == 0x21)
                {
                    throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.Locked"), ex);
                }

                throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.ReadCorrupt"), ex);
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.ReadNoAccess"), ex);
            }
            catch (Exception ex)
            {
                throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.ReadCorrupt"), ex);
            }
        }

        private static bool HasZipSignature(string fullPath)
        {
            using (var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                var header = new byte[4];
                int read = stream.Read(header, 0, 4);
                return read == 4 && header[0] == 0x50 && header[1] == 0x4B &&
                       header[2] == 0x03 && header[3] == 0x04;
            }
        }

        private static string ReadPackage(WordprocessingDocument package)
        {
            MainDocumentPart mainPart = package.MainDocumentPart;
            if (mainPart == null || mainPart.Document == null)
            {
                throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.MissingBody"));
            }

            Body body = mainPart.Document.Body;
            if (body == null)
            {
                throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.MissingBody"));
            }

            Dictionary<string, Style> styles = BuildStyleMap(mainPart);
            var blocks = new List<OpenXmlElement>();
            CollectBlocks(body.ChildElements, blocks);

            var lines = new List<string>();
            bool previousWasList = false;
            int index = 0;
            while (index < blocks.Count)
            {
                var paragraph = blocks[index] as Paragraph;
                if (paragraph != null)
                {
                    int imageCount = paragraph.Descendants<Drawing>().Count();
                    string imageCaption = null;
                    bool skipCaption = false;
                    if (imageCount > 0 && index + 1 < blocks.Count)
                    {
                        var nextParagraph = blocks[index + 1] as Paragraph;
                        if (nextParagraph != null && IsCaptionParagraph(nextParagraph, styles))
                        {
                            imageCaption = GetParagraphText(nextParagraph, false);
                            skipCaption = true;
                        }
                    }

                    int headingLevel;
                    bool isHeading = TryGetHeadingLevel(paragraph, styles, out headingLevel);
                    string text = GetParagraphText(paragraph, !isHeading);
                    bool isList = !isHeading && IsListParagraph(paragraph);

                    if (imageCount > 0)
                    {
                        EnsureBlockSeparator(lines, false);
                        if (!string.IsNullOrEmpty(text))
                        {
                            lines.Add(text);
                        }

                        string alt = string.IsNullOrEmpty(imageCaption) ? Localization.Get("Msg.Tools.Word.Image.DefaultAlt") : imageCaption;
                        for (int i = 0; i < imageCount; i++)
                        {
                            lines.Add("![" + alt + "]");
                        }

                        previousWasList = false;
                        if (skipCaption)
                        {
                            index++;
                        }
                    }
                    else if (isHeading)
                    {
                        EnsureBlockSeparator(lines, false);
                        int hashes = Math.Min(WordLimits.HeadingCount, headingLevel + 1);
                        lines.Add(new string('#', hashes) + " " + text);
                        previousWasList = false;
                    }
                    else if (isList)
                    {
                        EnsureBlockSeparator(lines, previousWasList);
                        lines.Add("- " + text);
                        previousWasList = true;
                    }
                    else if (!string.IsNullOrEmpty(text))
                    {
                        EnsureBlockSeparator(lines, false);
                        lines.Add(text);
                        previousWasList = false;
                    }
                }
                else
                {
                    var table = blocks[index] as Table;
                    if (table != null)
                    {
                        List<string> tableLines = ReadTable(table);
                        if (tableLines.Count > 0)
                        {
                            EnsureBlockSeparator(lines, false);
                            lines.AddRange(tableLines);
                            previousWasList = false;
                        }
                    }
                }

                index++;
            }

            string result = string.Join("\n", lines.ToArray());
            if (result.Length > WordLimits.MaxReadChars)
            {
                int cut = WordLimits.MaxReadChars;
                if (cut > 0 && char.IsHighSurrogate(result[cut - 1]))
                {
                    cut--;
                }

                result = result.Substring(0, cut) + Localization.Get("Msg.Tools.Word.TruncatedSuffix");
            }

            return result;
        }

        /// <summary>previousWasList 为 true 表示当前是紧跟上一条的列表项，不插入空行。</summary>
        private static void EnsureBlockSeparator(List<string> lines, bool previousWasList)
        {
            if (lines.Count == 0 || previousWasList)
            {
                return;
            }

            lines.Add(string.Empty);
        }

        private static void CollectBlocks(IEnumerable<OpenXmlElement> source, List<OpenXmlElement> target)
        {
            foreach (OpenXmlElement element in source)
            {
                if (element is SdtBlock)
                {
                    SdtContentBlock content = ((SdtBlock)element).SdtContentBlock;
                    if (content != null)
                    {
                        CollectBlocks(content.ChildElements, target);
                    }

                    continue;
                }

                if (element is SdtContentBlock)
                {
                    CollectBlocks(element.ChildElements, target);
                    continue;
                }

                if (element is Paragraph || element is Table)
                {
                    target.Add(element);
                }
            }
        }

        private static Dictionary<string, Style> BuildStyleMap(MainDocumentPart mainPart)
        {
            var styles = new Dictionary<string, Style>(StringComparer.OrdinalIgnoreCase);
            StyleDefinitionsPart stylesPart = mainPart.StyleDefinitionsPart;
            if (stylesPart == null || stylesPart.Styles == null)
            {
                return styles;
            }

            foreach (Style style in stylesPart.Styles.Elements<Style>())
            {
                if (style.StyleId != null && !string.IsNullOrEmpty(style.StyleId.Value) &&
                    !styles.ContainsKey(style.StyleId.Value))
                {
                    styles[style.StyleId.Value] = style;
                }
            }

            return styles;
        }

        private static bool IsListParagraph(Paragraph paragraph)
        {
            ParagraphProperties properties = paragraph.ParagraphProperties;
            if (properties != null && properties.NumberingProperties != null)
            {
                return true;
            }

            string styleId = GetStyleId(paragraph);
            return string.Equals(styleId, WordStyles.ListParagraphStyleId, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(styleId, "ListParagraph", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(styleId, "ListBullet", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(styleId, "ListNumber", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsCaptionParagraph(Paragraph paragraph, Dictionary<string, Style> styles)
        {
            string styleId = GetStyleId(paragraph);
            if (string.Equals(styleId, WordStyles.CaptionStyleId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(styleId, "Caption", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            Style style;
            if (styleId != null && styles.TryGetValue(styleId, out style) && style.StyleName != null &&
                style.StyleName.Val != null && style.StyleName.Val.Value != null &&
                string.Equals(style.StyleName.Val.Value, "caption", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        private static bool TryGetHeadingLevel(Paragraph paragraph, Dictionary<string, Style> styles, out int level)
        {
            level = 0;
            ParagraphProperties properties = paragraph.ParagraphProperties;
            if (properties != null && properties.OutlineLevel != null && properties.OutlineLevel.Val != null &&
                properties.OutlineLevel.Val.HasValue)
            {
                return TryNormalizeOutline(properties.OutlineLevel.Val.Value, out level);
            }

            string styleId = GetStyleId(paragraph);
            int parsed;
            if (TryParseHeadingNumber(styleId, out parsed))
            {
                level = parsed - 1;
                return true;
            }

            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (!string.IsNullOrEmpty(styleId) && visited.Add(styleId))
            {
                Style style;
                if (!styles.TryGetValue(styleId, out style) || style == null)
                {
                    break;
                }

                StyleParagraphProperties styleProperties = style.StyleParagraphProperties;
                if (styleProperties != null && styleProperties.OutlineLevel != null &&
                    styleProperties.OutlineLevel.Val != null && styleProperties.OutlineLevel.Val.HasValue)
                {
                    return TryNormalizeOutline(styleProperties.OutlineLevel.Val.Value, out level);
                }

                if (style.StyleName != null && style.StyleName.Val != null &&
                    TryParseHeadingName(style.StyleName.Val.Value, out parsed))
                {
                    level = parsed - 1;
                    return true;
                }

                styleId = style.BasedOn != null && style.BasedOn.Val != null ? style.BasedOn.Val.Value : null;
            }

            return false;
        }

        private static bool TryNormalizeOutline(int outlineLevel, out int level)
        {
            level = 0;
            if (outlineLevel < 0 || outlineLevel >= 9)
            {
                return false;
            }

            level = Math.Min(outlineLevel, WordLimits.HeadingCount - 1);
            return true;
        }

        private static bool TryParseHeadingNumber(string styleId, out int number)
        {
            number = 0;
            if (string.IsNullOrEmpty(styleId))
            {
                return false;
            }

            string suffix = null;
            if (styleId.StartsWith("RackAgentHeading", StringComparison.OrdinalIgnoreCase))
            {
                suffix = styleId.Substring("RackAgentHeading".Length);
            }
            else if (styleId.StartsWith("Heading", StringComparison.OrdinalIgnoreCase))
            {
                suffix = styleId.Substring("Heading".Length);
            }

            if (string.IsNullOrEmpty(suffix))
            {
                return false;
            }

            if (!int.TryParse(suffix, out number))
            {
                number = 0;
                return false;
            }

            if (number < 1 || number > WordLimits.HeadingCount)
            {
                number = 0;
                return false;
            }

            return true;
        }

        private static bool TryParseHeadingName(string styleName, out int number)
        {
            number = 0;
            if (string.IsNullOrEmpty(styleName))
            {
                return false;
            }

            string trimmed = styleName.Trim();
            if (!trimmed.StartsWith("heading ", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string suffix = trimmed.Substring("heading ".Length).Trim();
            if (!int.TryParse(suffix, out number))
            {
                number = 0;
                return false;
            }

            if (number < 1 || number > WordLimits.HeadingCount)
            {
                number = 0;
                return false;
            }

            return true;
        }

        private static string GetStyleId(Paragraph paragraph)
        {
            ParagraphProperties properties = paragraph.ParagraphProperties;
            if (properties == null || properties.ParagraphStyleId == null || properties.ParagraphStyleId.Val == null)
            {
                return null;
            }

            return properties.ParagraphStyleId.Val.Value;
        }

        private static string GetParagraphText(Paragraph paragraph, bool withEmphasis)
        {
            var builder = new StringBuilder();
            foreach (Run run in paragraph.Descendants<Run>())
            {
                Paragraph ancestor = run.Ancestors<Paragraph>().FirstOrDefault();
                if (!ReferenceEquals(ancestor, paragraph))
                {
                    continue;
                }

                string runText = GetRunText(run);
                if (runText.Length == 0)
                {
                    continue;
                }

                bool bold = run.RunProperties != null && IsOnOff(run.RunProperties.Bold);
                bool italic = run.RunProperties != null && IsOnOff(run.RunProperties.Italic);
                if (withEmphasis && (bold || italic))
                {
                    if (bold && italic)
                    {
                        builder.Append("***").Append(runText).Append("***");
                    }
                    else if (bold)
                    {
                        builder.Append("**").Append(runText).Append("**");
                    }
                    else
                    {
                        builder.Append('*').Append(runText).Append('*');
                    }
                }
                else
                {
                    builder.Append(runText);
                }
            }

            return builder.ToString();
        }

        private static string GetRunText(Run run)
        {
            var builder = new StringBuilder();
            foreach (OpenXmlElement child in run.ChildElements)
            {
                var text = child as Text;
                if (text != null)
                {
                    builder.Append(text.Text ?? string.Empty);
                    continue;
                }

                if (child is Break || child is CarriageReturn)
                {
                    builder.Append('\n');
                    continue;
                }

                if (child is TabChar)
                {
                    builder.Append('\t');
                }
            }

            return builder.ToString();
        }

        private static bool IsOnOff(OpenXmlElement element)
        {
            if (element == null)
            {
                return false;
            }

            foreach (OpenXmlAttribute attribute in element.GetAttributes())
            {
                if (attribute.LocalName == "val")
                {
                    string value = attribute.Value;
                    return string.Equals(value, "1", StringComparison.Ordinal) ||
                           string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(value, "on", StringComparison.OrdinalIgnoreCase);
                }
            }

            return true;
        }

        private static List<string> ReadTable(Table table)
        {
            var lines = new List<string>();
            bool headerAdded = false;
            foreach (TableRow row in table.Elements<TableRow>())
            {
                var cells = new List<string>();
                foreach (TableCell cell in row.Elements<TableCell>())
                {
                    cells.Add(EscapeTableCell(GetCellText(cell)));
                }

                if (cells.Count == 0)
                {
                    continue;
                }

                lines.Add("| " + string.Join(" | ", cells.ToArray()) + " |");
                if (!headerAdded)
                {
                    var separators = new List<string>();
                    for (int i = 0; i < cells.Count; i++)
                    {
                        separators.Add("---");
                    }

                    lines.Add("| " + string.Join(" | ", separators.ToArray()) + " |");
                    headerAdded = true;
                }
            }

            return lines;
        }

        private static string GetCellText(TableCell cell)
        {
            var parts = new List<string>();
            foreach (Paragraph paragraph in cell.Elements<Paragraph>())
            {
                string text = GetParagraphText(paragraph, false);
                if (!string.IsNullOrEmpty(text))
                {
                    parts.Add(text);
                }
            }

            return string.Join(" ", parts.ToArray());
        }

        private static string EscapeTableCell(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }

            return text.Replace("|", "\\|").Replace("\r", string.Empty).Replace("\n", " ").Replace("\t", " ");
        }
    }
}
