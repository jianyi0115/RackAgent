using System.Text;

namespace RackAgent.KnowledgeQa.Parsing;

public sealed class ParsedBlock
{
    public int Index { get; set; }
    public int LocatorStart { get; set; }
    public int LocatorEnd { get; set; }
    public string Text { get; set; } = string.Empty;
    public int HeadingLevel { get; set; }
    public string? StyleName { get; set; }
}

public sealed class ParsedImage
{
    public byte[] Data { get; set; } = Array.Empty<byte>();
    public string Format { get; set; } = "png";
    public int Width { get; set; }
    public int Height { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public int? PageNo { get; set; }
    public int? ParagraphNo { get; set; }
    public double[]? Bbox { get; set; }
    public int BlockIndex { get; set; }
    public int? AnchorOffset { get; set; }
}

public sealed class ParsedDocument
{
    public string LocatorKind { get; set; } = KnowledgeQaConstants.LocatorPage;
    public List<ParsedBlock> Blocks { get; set; } = new();
    public List<ParsedImage> Images { get; set; } = new();
    public int LocatorCount { get; set; }
}

public sealed class ScanNotSupportedException : Exception
{
    public ScanNotSupportedException(IReadOnlyList<int> pages)
        : base($"疑似扫描页：{FormatPages(pages)}；未检测到文本层，本版本不支持 OCR，已终止导入。")
    {
        Pages = pages;
    }

    public IReadOnlyList<int> Pages { get; }

    public static string FormatPages(IReadOnlyList<int> pages)
    {
        if (pages.Count == 0)
        {
            return "未知页码";
        }

        var ordered = pages.Distinct().OrderBy(p => p).ToList();
        var parts = new List<string>();
        var start = ordered[0];
        var previous = ordered[0];
        for (var i = 1; i <= ordered.Count; i++)
        {
            if (i < ordered.Count && ordered[i] == previous + 1)
            {
                previous = ordered[i];
                continue;
            }

            parts.Add(start == previous ? $"第 {start} 页" : $"第 {start}–{previous} 页");
            if (i < ordered.Count)
            {
                start = previous = ordered[i];
            }
        }

        return string.Join("、", parts);
    }
}

public static class TextLayerDetector
{
    public sealed record PageInfo(int PageNumber, int NonWhitespaceChars, bool HasBitmap);

    public static IReadOnlyList<int> FindScannedPages(IReadOnlyList<PageInfo> pages, int minCharsPerPage = KnowledgeQaConstants.ScanMinCharsPerPage)
    {
        if (pages.Count == 0)
        {
            return Array.Empty<int>();
        }

        var average = pages.Average(page => page.NonWhitespaceChars);
        if (average < minCharsPerPage)
        {
            return pages.Select(page => page.PageNumber).ToList();
        }

        return pages
            .Where(page => page.HasBitmap && page.NonWhitespaceChars < minCharsPerPage)
            .Select(page => page.PageNumber)
            .OrderBy(number => number)
            .ToList();
    }

    public static void EnsureTextLayer(IReadOnlyList<PageInfo> pages, int minCharsPerPage = KnowledgeQaConstants.ScanMinCharsPerPage)
    {
        var scanned = FindScannedPages(pages, minCharsPerPage);
        if (scanned.Count > 0)
        {
            throw new ScanNotSupportedException(scanned);
        }
    }

    public static int CountNonWhitespace(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var count = 0;
        foreach (var ch in text)
        {
            if (!char.IsWhiteSpace(ch))
            {
                count++;
            }
        }

        return count;
    }
}
