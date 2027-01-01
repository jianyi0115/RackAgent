using System.Text;

namespace RackAgent.KnowledgeQa;

public interface IKnowledgeQaTokenizer
{
    IReadOnlyList<string> TokenizeForIndex(string? text);

    IReadOnlyList<string> TokenizeQuery(string? text);
}

/// <summary>
/// 一期自研分词：NFKC + 小写；拉丁字母数字连续段整词保留；CJK 连续串取重叠二元组（单字保留单字）；丢弃空白与标点。
/// 索引与查询共用同一套规则。
/// </summary>
public sealed class KnowledgeQaTokenizer : IKnowledgeQaTokenizer
{
    public IReadOnlyList<string> TokenizeForIndex(string? text) => Tokenize(text);

    public IReadOnlyList<string> TokenizeQuery(string? text) => Tokenize(text);

    public static IReadOnlyList<string> Tokenize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Array.Empty<string>();
        }

        var normalized = text.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        var tokens = new List<string>();
        var latin = new StringBuilder();
        var cjk = new StringBuilder();

        void FlushLatin()
        {
            if (latin.Length > 0)
            {
                tokens.Add(latin.ToString());
                latin.Clear();
            }
        }

        void FlushCjk()
        {
            if (cjk.Length == 0)
            {
                return;
            }

            if (cjk.Length == 1)
            {
                tokens.Add(cjk.ToString());
            }
            else
            {
                for (var i = 0; i < cjk.Length - 1; i++)
                {
                    tokens.Add(cjk.ToString(i, 2));
                }
            }

            cjk.Clear();
        }

        foreach (var ch in normalized)
        {
            if (IsCjk(ch))
            {
                FlushLatin();
                cjk.Append(ch);
            }
            else if (char.IsLetterOrDigit(ch))
            {
                FlushCjk();
                latin.Append(ch);
            }
            else
            {
                FlushLatin();
                FlushCjk();
            }
        }

        FlushLatin();
        FlushCjk();
        return tokens;
    }

    public static string TokenizeForIndexString(string? text) => string.Join(' ', Tokenize(text));

    private static bool IsCjk(char ch) =>
        ch is >= '\u3400' and <= '\u4DBF'
            or >= '\u4E00' and <= '\u9FFF'
            or >= '\uF900' and <= '\uFAFF'
            or >= '\u3040' and <= '\u30FF'
            or >= '\uAC00' and <= '\uD7AF';
}
