using System.Text;

namespace RackAgent.Tools.Pdf
{
    /// <summary>
    /// MigraDoc 只按空白断行，中文长段落/单元格会超出可视区域。这里在文本中插入零宽断行机会 U+200B：
    /// CJK 字符之间按基本禁则插入（避免行首标点、行尾开括号），超长无空白 token 按间隔插入。
    /// U+200B 不参与排版宽度，FreePDF 文本提取结果中也不出现。
    /// </summary>
    internal static class PdfTextWrapping
    {
        internal const char BreakOpportunity = '\u200B';
        internal const int ParagraphTokenLength = 24;
        internal const int TableCellTokenLength = 8;

        // 不能出现在行首的字符：CJK 关闭标点/句读及常见 ASCII 关闭标点。
        private const string NoLineStartChars =
            "\uFF0C\u3002\u3001\uFF1B\uFF1A\uFF01\uFF1F\uFF09\u300B\u300D\u300F\u3011\u3015\u3009" +
            "\u201D\u2019\u2026\u2014\uFF5E\u00B7,.;:!?%)]}";

        // 不能出现在行尾的字符：CJK 开括号/引号及常见 ASCII 开括号。
        private const string NoLineEndChars =
            "\uFF08\u300A\u300C\u300E\u3010\u3014\u3008\u201C\u2018([{";

        public static string InsertBreakOpportunities(string text, int maxTokenLength)
        {
            if (string.IsNullOrEmpty(text))
            {
                return text;
            }

            if (maxTokenLength < 2)
            {
                maxTokenLength = 2;
            }

            var builder = new StringBuilder(text.Length + text.Length / 4 + 8);
            int tokenLength = 0;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                {
                    builder.Append(c);
                    builder.Append(text[i + 1]);
                    i++;
                    tokenLength = 0;
                    continue;
                }

                builder.Append(c);
                if (c == BreakOpportunity)
                {
                    tokenLength = 0;
                    continue;
                }

                bool isWhitespace = char.IsWhiteSpace(c);
                bool isCjk = IsCjkChar(c);
                if (isWhitespace || isCjk)
                {
                    tokenLength = 0;
                }
                else
                {
                    tokenLength++;
                }

                if (i == text.Length - 1)
                {
                    break;
                }

                char next = text[i + 1];
                if (next == BreakOpportunity || char.IsWhiteSpace(next))
                {
                    continue;
                }

                if (isCjk || IsCjkChar(next))
                {
                    if (!IsNoLineEnd(c) && !IsNoLineStart(next))
                    {
                        builder.Append(BreakOpportunity);
                        tokenLength = 0;
                    }

                    continue;
                }

                if (tokenLength >= maxTokenLength && !IsNoLineEnd(c) && !IsNoLineStart(next))
                {
                    builder.Append(BreakOpportunity);
                    tokenLength = 0;
                }
            }

            return builder.ToString();
        }

        private static bool IsNoLineStart(char c)
        {
            return NoLineStartChars.IndexOf(c) >= 0;
        }

        private static bool IsNoLineEnd(char c)
        {
            return NoLineEndChars.IndexOf(c) >= 0;
        }

        internal static bool IsCjkChar(char c)
        {
            return (c >= '\u2E80' && c <= '\u2EFF') ||
                   (c >= '\u3000' && c <= '\u303F') ||
                   (c >= '\u3040' && c <= '\u30FF') ||
                   (c >= '\u3100' && c <= '\u312F') ||
                   (c >= '\u3190' && c <= '\u31FF') ||
                   (c >= '\u3400' && c <= '\u4DBF') ||
                   (c >= '\u4E00' && c <= '\u9FFF') ||
                   (c >= '\uA960' && c <= '\uA97F') ||
                   (c >= '\uAC00' && c <= '\uD7FF') ||
                   (c >= '\uF900' && c <= '\uFAFF') ||
                   (c >= '\uFE30' && c <= '\uFE4F') ||
                   (c >= '\uFF00' && c <= '\uFFEF');
        }
    }
}
