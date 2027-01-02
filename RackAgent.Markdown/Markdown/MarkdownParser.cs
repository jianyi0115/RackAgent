using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using Localization = RackAgent.Markdown.Localization;

namespace RackAgent.Markdown
{
    /// <summary>
    /// 将设计文档第 5.1 节定义的 Markdown 子集解析为与 Word 无关的块结构。
    /// 不支持的块级/行内语法降级为普通文本并收集带行号的警告；硬限制以异常报告。
    /// </summary>
    public static class MarkdownParser
    {
        private static readonly Regex HeadingPattern = new Regex(@"^(#{1,6})[ \t]+(.*)$", RegexOptions.Compiled);
        private static readonly Regex UnorderedItemPattern = new Regex(@"^([ \t]*)([-*+])[ \t]+(.*)$", RegexOptions.Compiled);
        private static readonly Regex OrderedItemPattern = new Regex(@"^([ \t]*)(\d+)\.[ \t]+(.*)$", RegexOptions.Compiled);
        private static readonly Regex HorizontalRulePattern = new Regex(@"^(?:(?:\*[ \t]*){3,}|(?:-[ \t]*){3,}|(?:_[ \t]*){3,})$", RegexOptions.Compiled);
        private static readonly Regex SeparatorCellPattern = new Regex(@"^:?-+:?$", RegexOptions.Compiled);

        private struct SourceLine
        {
            public string Text;
            public int Line;
        }

        public static MarkdownParseResult Parse(string markdown)
        {
            if (markdown == null)
            {
                markdown = string.Empty;
            }

            var result = new MarkdownParseResult();
            List<string> warnings = result.Warnings;
            string[] lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            var paragraph = new List<SourceLine>();
            ListBlock currentList = null;
            bool inFence = false;

            for (int index = 0; index < lines.Length; index++)
            {
                int lineNumber = index + 1;
                string raw = lines[index];
                string trimmed = raw.Trim();

                if (inFence)
                {
                    if (trimmed.StartsWith("```", StringComparison.Ordinal) ||
                        trimmed.StartsWith("~~~", StringComparison.Ordinal))
                    {
                        inFence = false;
                        continue;
                    }

                    if (trimmed.Length == 0)
                    {
                        continue;
                    }

                    FlushParagraph(result, paragraph, warnings);
                    FlushList(result, ref currentList);
                    AddLiteralParagraph(result, raw, lineNumber);
                    continue;
                }

                if (trimmed.Length == 0)
                {
                    FlushParagraph(result, paragraph, warnings);
                    FlushList(result, ref currentList);
                    continue;
                }

                if (trimmed.StartsWith("```", StringComparison.Ordinal) ||
                    trimmed.StartsWith("~~~", StringComparison.Ordinal))
                {
                    FlushParagraph(result, paragraph, warnings);
                    FlushList(result, ref currentList);
                    warnings.Add(FormatWarning(lineNumber, Localization.Get("Msg.Tools.Markdown.Warning.FencedCode")));
                    inFence = true;
                    continue;
                }

                Match heading = HeadingPattern.Match(trimmed);
                if (heading.Success)
                {
                    FlushParagraph(result, paragraph, warnings);
                    FlushList(result, ref currentList);
                    result.Blocks.Add(new HeadingBlock
                    {
                        Line = lineNumber,
                        Level = heading.Groups[1].Value.Length,
                        Inlines = ParseInlines(heading.Groups[2].Value, lineNumber, warnings)
                    });
                    continue;
                }

                if (HorizontalRulePattern.IsMatch(trimmed))
                {
                    FlushParagraph(result, paragraph, warnings);
                    FlushList(result, ref currentList);
                    warnings.Add(FormatWarning(lineNumber, Localization.Get("Msg.Tools.Markdown.Warning.HorizontalRule")));
                    AddLiteralParagraph(result, trimmed, lineNumber);
                    continue;
                }

                if (trimmed[0] == '>')
                {
                    FlushList(result, ref currentList);
                    warnings.Add(FormatWarning(lineNumber, Localization.Get("Msg.Tools.Markdown.Warning.Blockquote")));
                    string quoteText = trimmed.Substring(1);
                    if (quoteText.StartsWith(" ", StringComparison.Ordinal))
                    {
                        quoteText = quoteText.Substring(1);
                    }

                    paragraph.Add(new SourceLine { Text = quoteText, Line = lineNumber });
                    continue;
                }

                if (IsHtmlBlockStart(trimmed))
                {
                    FlushParagraph(result, paragraph, warnings);
                    FlushList(result, ref currentList);
                    warnings.Add(FormatWarning(lineNumber, Localization.Get("Msg.Tools.Markdown.Warning.HtmlBlock")));
                    AddLiteralParagraph(result, trimmed, lineNumber);
                    continue;
                }

                string caption;
                string imagePath;
                if (TryParseImageLine(trimmed, out caption, out imagePath))
                {
                    FlushParagraph(result, paragraph, warnings);
                    FlushList(result, ref currentList);
                    if (imagePath.Length == 0)
                    {
                        warnings.Add(FormatWarning(lineNumber, Localization.Get("Msg.Tools.Markdown.Warning.ImagePathEmpty")));
                        AddLiteralParagraph(result, trimmed, lineNumber);
                    }
                    else
                    {
                        result.Blocks.Add(new ImageBlock
                        {
                            Line = lineNumber,
                            Caption = caption,
                            ImagePath = imagePath
                        });
                    }

                    continue;
                }

                string rawTrimEnd = raw.TrimEnd();
                Match unordered = UnorderedItemPattern.Match(rawTrimEnd);
                Match ordered = OrderedItemPattern.Match(rawTrimEnd);
                if (unordered.Success || ordered.Success)
                {
                    FlushParagraph(result, paragraph, warnings);
                    bool isOrdered = ordered.Success;
                    string indent = isOrdered ? ordered.Groups[1].Value : unordered.Groups[1].Value;
                    string itemText = isOrdered ? ordered.Groups[3].Value : unordered.Groups[3].Value;
                    if (indent.Length > 0)
                    {
                        warnings.Add(FormatWarning(lineNumber, Localization.Get("Msg.Tools.Markdown.Warning.NestedList")));
                    }

                    if (currentList == null || currentList.Ordered != isOrdered)
                    {
                        FlushList(result, ref currentList);
                        currentList = new ListBlock { Ordered = isOrdered, Line = lineNumber };
                    }

                    currentList.Items.Add(ParseInlines(itemText, lineNumber, warnings));
                    continue;
                }

                if (ContainsUnescapedPipe(trimmed))
                {
                    List<SourceLine> candidate = CollectTableCandidate(lines, index);
                    if (candidate.Count >= 2)
                    {
                        FlushParagraph(result, paragraph, warnings);
                        FlushList(result, ref currentList);
                        if (TryBuildTable(candidate, result, warnings))
                        {
                            index += candidate.Count - 1;
                            continue;
                        }

                        foreach (SourceLine fallbackLine in candidate)
                        {
                            result.Blocks.Add(new ParagraphBlock
                            {
                                Line = fallbackLine.Line,
                                Inlines = ParseInlines(fallbackLine.Text, fallbackLine.Line, warnings)
                            });
                        }

                        index += candidate.Count - 1;
                        continue;
                    }
                }

                FlushList(result, ref currentList);
                paragraph.Add(new SourceLine { Text = trimmed, Line = lineNumber });
            }

            FlushParagraph(result, paragraph, warnings);
            FlushList(result, ref currentList);
            return result;
        }

        private static void FlushParagraph(MarkdownParseResult result, List<SourceLine> paragraph, List<string> warnings)
        {
            if (paragraph.Count == 0)
            {
                return;
            }

            var inlines = new List<InlineRun>();
            for (int i = 0; i < paragraph.Count; i++)
            {
                if (i > 0)
                {
                    inlines.Add(new InlineRun { IsLineBreak = true });
                }

                inlines.AddRange(ParseInlines(paragraph[i].Text, paragraph[i].Line, warnings));
            }

            result.Blocks.Add(new ParagraphBlock { Line = paragraph[0].Line, Inlines = inlines });
            paragraph.Clear();
        }

        private static void FlushList(MarkdownParseResult result, ref ListBlock currentList)
        {
            if (currentList == null)
            {
                return;
            }

            result.Blocks.Add(currentList);
            currentList = null;
        }

        private static void AddLiteralParagraph(MarkdownParseResult result, string text, int lineNumber)
        {
            result.Blocks.Add(new ParagraphBlock
            {
                Line = lineNumber,
                Inlines = new List<InlineRun> { new InlineRun { Text = text } }
            });
        }

        private static List<SourceLine> CollectTableCandidate(string[] lines, int start)
        {
            var candidate = new List<SourceLine>();
            for (int i = start; i < lines.Length; i++)
            {
                string trimmed = lines[i].Trim();
                if (trimmed.Length == 0 || !ContainsUnescapedPipe(trimmed))
                {
                    break;
                }

                if (i > start && IsOtherBlockStart(trimmed))
                {
                    break;
                }

                candidate.Add(new SourceLine { Text = trimmed, Line = i + 1 });
            }

            return candidate;
        }

        private static bool IsOtherBlockStart(string trimmed)
        {
            if (trimmed.Length == 0)
            {
                return false;
            }

            if (HeadingPattern.IsMatch(trimmed) ||
                UnorderedItemPattern.IsMatch(trimmed) ||
                OrderedItemPattern.IsMatch(trimmed) ||
                HorizontalRulePattern.IsMatch(trimmed))
            {
                return true;
            }

            if (trimmed[0] == '>' ||
                trimmed.StartsWith("```", StringComparison.Ordinal) ||
                trimmed.StartsWith("~~~", StringComparison.Ordinal) ||
                trimmed.StartsWith("![", StringComparison.Ordinal))
            {
                return true;
            }

            return IsHtmlBlockStart(trimmed);
        }

        private static bool TryBuildTable(List<SourceLine> candidate, MarkdownParseResult result, List<string> warnings)
        {
            List<string> headerCells = SplitTableRow(candidate[0].Text);
            if (headerCells.Count == 0)
            {
                warnings.Add(FormatWarning(candidate[0].Line, Localization.Get("Msg.Tools.Markdown.Warning.TableMissingCells")));
                return false;
            }

            if (!IsSeparatorRow(candidate[1].Text))
            {
                warnings.Add(FormatWarning(candidate[0].Line, Localization.Get("Msg.Tools.Markdown.Warning.TableMissingSeparator")));
                return false;
            }

            List<string> separatorCells = SplitTableRow(candidate[1].Text);
            if (separatorCells.Count != headerCells.Count)
            {
                warnings.Add(FormatWarning(candidate[1].Line, Localization.Get("Msg.Tools.Markdown.Warning.TableSeparatorColumnMismatch")));
                return false;
            }

            if (headerCells.Count > MarkdownLimits.MaxTableColumns)
            {
                throw new MarkdownException(Localization.Format("Msg.Tools.Markdown.Error.TableColumnLimit", candidate[0].Line, MarkdownLimits.MaxTableColumns));
            }

            var table = new TableBlock { Line = candidate[0].Line };
            table.Rows.Add(BuildTableRow(headerCells, candidate[0].Line, warnings));
            for (int i = 2; i < candidate.Count; i++)
            {
                List<string> cells = SplitTableRow(candidate[i].Text);
                if (cells.Count != headerCells.Count)
                {
                    warnings.Add(FormatWarning(candidate[i].Line, Localization.Get("Msg.Tools.Markdown.Warning.TableColumnMismatch")));
                    return false;
                }

                table.Rows.Add(BuildTableRow(cells, candidate[i].Line, warnings));
            }

            if (table.Rows.Count > MarkdownLimits.MaxTableRows)
            {
                throw new MarkdownException(Localization.Format("Msg.Tools.Markdown.Error.TableRowLimit", candidate[0].Line, MarkdownLimits.MaxTableRows));
            }

            result.Blocks.Add(table);
            return true;
        }

        private static TableRowBlock BuildTableRow(List<string> cells, int line, List<string> warnings)
        {
            var row = new TableRowBlock { Line = line, Cells = new List<TableCellBlock>() };
            foreach (string cell in cells)
            {
                row.Cells.Add(new TableCellBlock { Inlines = ParseInlines(cell, line, warnings) });
            }

            return row;
        }

        private static bool IsSeparatorRow(string line)
        {
            List<string> cells = SplitTableRow(line);
            if (cells.Count == 0)
            {
                return false;
            }

            foreach (string cell in cells)
            {
                if (!SeparatorCellPattern.IsMatch(cell))
                {
                    return false;
                }
            }

            return true;
        }

        private static List<string> SplitTableRow(string line)
        {
            var cells = new List<string>();
            var sb = new StringBuilder();
            bool startsWithPipe = line.Length > 0 && line[0] == '|';
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (c == '\\' && i + 1 < line.Length && line[i + 1] == '|')
                {
                    sb.Append('|');
                    i++;
                }
                else if (c == '|')
                {
                    cells.Add(sb.ToString().Trim());
                    sb.Clear();
                }
                else
                {
                    sb.Append(c);
                }
            }

            cells.Add(sb.ToString().Trim());
            if (startsWithPipe && cells.Count > 0 && cells[0].Length == 0)
            {
                cells.RemoveAt(0);
            }

            if (EndsWithUnescapedPipe(line) && cells.Count > 0 && cells[cells.Count - 1].Length == 0)
            {
                cells.RemoveAt(cells.Count - 1);
            }

            return cells;
        }

        private static bool ContainsUnescapedPipe(string text)
        {
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '\\')
                {
                    i++;
                    continue;
                }

                if (text[i] == '|')
                {
                    return true;
                }
            }

            return false;
        }

        private static bool EndsWithUnescapedPipe(string text)
        {
            if (text.Length == 0 || text[text.Length - 1] != '|')
            {
                return false;
            }

            int backslashes = 0;
            for (int i = text.Length - 2; i >= 0 && text[i] == '\\'; i--)
            {
                backslashes++;
            }

            return backslashes % 2 == 0;
        }

        private static bool IsHtmlBlockStart(string trimmed)
        {
            if (trimmed.Length < 2 || trimmed[0] != '<')
            {
                return false;
            }

            char next = trimmed[1];
            return char.IsLetter(next) || next == '/' || next == '!' || next == '?';
        }

        private static bool TryParseImageLine(string trimmed, out string caption, out string imagePath)
        {
            caption = null;
            imagePath = null;
            if (!trimmed.StartsWith("![", StringComparison.Ordinal))
            {
                return false;
            }

            int closeBracket = -1;
            for (int i = 2; i < trimmed.Length; i++)
            {
                if (trimmed[i] == '\\')
                {
                    i++;
                    continue;
                }

                if (trimmed[i] == ']')
                {
                    closeBracket = i;
                    break;
                }
            }

            if (closeBracket < 0 || closeBracket + 1 >= trimmed.Length || trimmed[closeBracket + 1] != '(')
            {
                return false;
            }

            int closeParen = -1;
            for (int i = closeBracket + 2; i < trimmed.Length; i++)
            {
                if (trimmed[i] == '\\')
                {
                    i++;
                    continue;
                }

                if (trimmed[i] == ')')
                {
                    closeParen = i;
                    break;
                }
            }

            if (closeParen != trimmed.Length - 1)
            {
                return false;
            }

            caption = UnescapeSimple(trimmed.Substring(2, closeBracket - 2));
            imagePath = trimmed.Substring(closeBracket + 2, closeParen - closeBracket - 2).Trim();
            return true;
        }

        private static string UnescapeSimple(string text)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\\' && i + 1 < text.Length && IsEscapable(text[i + 1]))
                {
                    sb.Append(text[i + 1]);
                    i++;
                }
                else
                {
                    sb.Append(c);
                }
            }

            return sb.ToString();
        }

        private static List<InlineRun> ParseInlines(string text, int line, List<string> warnings)
        {
            var runs = new List<InlineRun>();
            if (string.IsNullOrEmpty(text))
            {
                return runs;
            }

            ParseInlineSegment(text, 0, text.Length, false, false, line, warnings, runs);
            return runs;
        }

        private static void ParseInlineSegment(
            string text,
            int start,
            int end,
            bool bold,
            bool italic,
            int line,
            List<string> warnings,
            List<InlineRun> output)
        {
            var literal = new StringBuilder();
            int i = start;
            while (i < end)
            {
                char c = text[i];
                if (c == '\\' && i + 1 < end && IsEscapable(text[i + 1]))
                {
                    literal.Append(text[i + 1]);
                    i += 2;
                    continue;
                }

                if (c == '*')
                {
                    int runLength = 1;
                    while (i + runLength < end && text[i + runLength] == '*')
                    {
                        runLength++;
                    }

                    if (runLength > 3)
                    {
                        FlushLiteral(output, literal, bold, italic);
                        warnings.Add(FormatWarning(line, Localization.Get("Msg.Tools.Markdown.Warning.UnsupportedInlineMarkup")));
                        AppendText(output, new string('*', runLength), bold, italic);
                        i += runLength;
                        continue;
                    }

                    int closing = FindClosingStars(text, i + runLength, end, runLength);
                    if (closing >= 0)
                    {
                        FlushLiteral(output, literal, bold, italic);
                        bool innerBold = bold || runLength >= 2;
                        bool innerItalic = italic || runLength == 1 || runLength == 3;
                        ParseInlineSegment(text, i + runLength, closing, innerBold, innerItalic, line, warnings, output);
                        i = closing + runLength;
                        continue;
                    }

                    warnings.Add(FormatWarning(line, Localization.Get("Msg.Tools.Markdown.Warning.UnclosedInlineMarkup")));
                    literal.Append('*', runLength);
                    i += runLength;
                    continue;
                }

                if (c == '[' || (c == '!' && i + 1 < end && text[i + 1] == '['))
                {
                    int inlineLinkEnd = FindInlineLinkEnd(text, i, end);
                    if (inlineLinkEnd > 0)
                    {
                        FlushLiteral(output, literal, bold, italic);
                        AppendText(output, text.Substring(i, inlineLinkEnd - i), bold, italic);
                        warnings.Add(FormatWarning(line,
                            c == '!' ? Localization.Get("Msg.Tools.Markdown.Warning.InlineImageSyntax") : Localization.Get("Msg.Tools.Markdown.Warning.InlineLinkSyntax")));
                        i = inlineLinkEnd;
                        continue;
                    }
                }

                if (c == '`')
                {
                    int closeTick = text.IndexOf('`', i + 1);
                    if (closeTick >= 0 && closeTick < end)
                    {
                        FlushLiteral(output, literal, bold, italic);
                        AppendText(output, text.Substring(i, closeTick - i + 1), bold, italic);
                        warnings.Add(FormatWarning(line, Localization.Get("Msg.Tools.Markdown.Warning.InlineCodeSyntax")));
                        i = closeTick + 1;
                        continue;
                    }
                }

                literal.Append(c);
                i++;
            }

            FlushLiteral(output, literal, bold, italic);
        }

        private static int FindClosingStars(string text, int searchStart, int end, int length)
        {
            for (int i = searchStart; i < end; i++)
            {
                if (text[i] == '\\')
                {
                    i++;
                    continue;
                }

                if (text[i] != '*')
                {
                    continue;
                }

                int run = 1;
                while (i + run < end && text[i + run] == '*')
                {
                    run++;
                }

                if (run == length)
                {
                    return i;
                }

                i += run - 1;
            }

            return -1;
        }

        private static int FindInlineLinkEnd(string text, int start, int end)
        {
            int i = start;
            if (i < end && text[i] == '!')
            {
                i++;
            }

            if (i >= end || text[i] != '[')
            {
                return -1;
            }

            int closeBracket = -1;
            for (int j = i + 1; j < end; j++)
            {
                if (text[j] == '\\')
                {
                    j++;
                    continue;
                }

                if (text[j] == ']')
                {
                    closeBracket = j;
                    break;
                }
            }

            if (closeBracket < 0 || closeBracket + 1 >= end || text[closeBracket + 1] != '(')
            {
                return -1;
            }

            int depth = 0;
            for (int j = closeBracket + 1; j < end; j++)
            {
                if (text[j] == '\\')
                {
                    j++;
                    continue;
                }

                if (text[j] == '(')
                {
                    depth++;
                }
                else if (text[j] == ')')
                {
                    depth--;
                    if (depth == 0)
                    {
                        return j + 1;
                    }
                }
            }

            return -1;
        }

        private static void FlushLiteral(List<InlineRun> output, StringBuilder literal, bool bold, bool italic)
        {
            if (literal.Length == 0)
            {
                return;
            }

            AppendText(output, literal.ToString(), bold, italic);
            literal.Clear();
        }

        private static void AppendText(List<InlineRun> output, string text, bool bold, bool italic)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            if (output.Count > 0)
            {
                InlineRun last = output[output.Count - 1];
                if (!last.IsLineBreak && last.Bold == bold && last.Italic == italic)
                {
                    last.Text = (last.Text ?? string.Empty) + text;
                    return;
                }
            }

            output.Add(new InlineRun { Text = text, Bold = bold, Italic = italic });
        }

        private static bool IsEscapable(char c)
        {
            switch (c)
            {
                case '!':
                case '"':
                case '#':
                case '$':
                case '%':
                case '&':
                case '\'':
                case '(':
                case ')':
                case '*':
                case '+':
                case ',':
                case '-':
                case '.':
                case '/':
                case ':':
                case ';':
                case '<':
                case '=':
                case '>':
                case '?':
                case '@':
                case '[':
                case '\\':
                case ']':
                case '^':
                case '_':
                case '`':
                case '{':
                case '|':
                case '}':
                case '~':
                    return true;
                default:
                    return false;
            }
        }

        private static string FormatWarning(int line, string message)
        {
            return Localization.Format("Msg.Tools.Markdown.Warning.LineFormat", line, message);
        }
    }
}
