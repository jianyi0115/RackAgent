using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Folding;

namespace RackAgent.Controls;

/// <summary>AvalonEdit 没有内置 JSON 折叠策略；扫描成对的花括号/方括号生成折叠区域。</summary>
public sealed class JsonFoldingStrategy
{
    public void UpdateFoldings(FoldingManager manager, TextDocument document)
    {
        var newFoldings = CreateNewFoldings(document, out var firstErrorOffset);
        manager.UpdateFoldings(newFoldings, firstErrorOffset);
    }

    /// <summary>
    /// 「全部折叠」目标：保留根容器展开；折叠对象节点（根对象除外），数组本身不折叠，
    /// 因此数组元素对象会逐个折叠。
    /// </summary>
    public List<NewFolding> CreateCollapseFoldings(TextDocument document)
    {
        var rootOffset = FindRootContainerOffset(document);
        var result = new List<NewFolding>();
        foreach (var folding in CreateNewFoldings(document, out _))
        {
            if (folding.StartOffset < 0 || folding.StartOffset >= document.TextLength)
            {
                continue;
            }

            if (document.GetCharAt(folding.StartOffset) == '{' && folding.StartOffset != rootOffset)
            {
                result.Add(folding);
            }
        }

        return result;
    }

    private static int FindRootContainerOffset(TextDocument document)
    {
        for (var i = 0; i < document.TextLength; i++)
        {
            var c = document.GetCharAt(i);
            if (char.IsWhiteSpace(c))
            {
                continue;
            }

            if (c is '{' or '[')
            {
                return i;
            }
        }

        return -1;
    }

    public IEnumerable<NewFolding> CreateNewFoldings(TextDocument document, out int firstErrorOffset)
    {
        firstErrorOffset = -1;
        var foldings = new List<NewFolding>();
        var stack = new Stack<(int Offset, int Line)>();
        var line = 1;
        var inString = false;
        var escaped = false;

        for (var i = 0; i < document.TextLength; i++)
        {
            var c = document.GetCharAt(i);
            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (c == '\\')
                {
                    escaped = true;
                }
                else if (c == '"')
                {
                    inString = false;
                }

                if (c == '\n')
                {
                    line++;
                }

                continue;
            }

            switch (c)
            {
                case '"':
                    inString = true;
                    break;

                case '{':
                case '[':
                    stack.Push((i, line));
                    break;

                case '}':
                case ']':
                    if (stack.Count > 0)
                    {
                        var start = stack.Pop();
                        if (start.Line != line)
                        {
                            foldings.Add(new NewFolding(start.Offset, i + 1));
                        }
                    }

                    break;
            }

            if (c == '\n')
            {
                line++;
            }
        }

        foldings.Sort((a, b) => a.StartOffset.CompareTo(b.StartOffset));
        return foldings;
    }
}
