using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using UglyToad.PdfPig.Exceptions;

namespace RackAgent.KnowledgeQa.Parsing;

public sealed class PdfParser
{
    private const double LineBaselineTolerance = 2.5;
    private const double ImageAnchorTolerance = 1.0;

    private readonly ILogger? _logger;
    private readonly int _minCharsPerPage;

    public PdfParser(ILogger? logger = null, int minCharsPerPage = KnowledgeQaConstants.ScanMinCharsPerPage)
    {
        _logger = logger;
        _minCharsPerPage = minCharsPerPage;
    }

    public ParsedDocument Parse(string path)
    {
        PdfDocument document;
        try
        {
            document = PdfDocument.Open(path);
        }
        catch (PdfDocumentEncryptedException ex)
        {
            throw new InvalidDataException("PDF 已加密或需要密码，无法读取。", ex);
        }
        catch (Exception ex) when (ex is not IOException and not UnauthorizedAccessException)
        {
            throw new InvalidDataException($"无法解析 PDF：{ex.Message}", ex);
        }

        using (document)
        {
            if (document.IsEncrypted)
            {
                throw new InvalidDataException("PDF 已加密或需要密码，无法读取。");
            }

            var parsed = new ParsedDocument { LocatorKind = KnowledgeQaConstants.LocatorPage };
            var pageInfos = new List<TextLayerDetector.PageInfo>();
            var pageLayouts = new List<PageLayout>();

            foreach (var page in document.GetPages())
            {
                var lines = ExtractPageLines(page);
                var text = CleanPageText(string.Join('\n', lines.Select(line => line.Text)));
                var imageCount = 0;
                var pageImages = new List<ParsedImage>();
                try
                {
                    var images = page.GetImages().ToList();
                    imageCount = images.Count;
                    var imageIndex = 0;
                    var orderedImages = new List<(ParsedImage Image, int OriginalOrder)>();
                    foreach (var image in images)
                    {
                        imageIndex++;
                        try
                        {
                            if (!TryGetImageBytes(image, out var bytes, out var format))
                            {
                                _logger?.LogWarning("跳过无法解码的 PDF 图片：第 {Page} 页第 {Index} 张", page.Number, imageIndex);
                                continue;
                            }

                            if (!ImageDimensions.TryRead(bytes, format, out var width, out var height))
                            {
                                width = Math.Max(1, image.WidthInSamples);
                                height = Math.Max(1, image.HeightInSamples);
                            }

                            double[]? bbox = null;
                            var bounds = image.BoundingBox;
                            if (bounds.Width > 0 && bounds.Height > 0)
                            {
                                bbox = new[] { bounds.Left, bounds.Bottom, bounds.Width, bounds.Height };
                            }

                            orderedImages.Add((new ParsedImage
                            {
                                Data = bytes,
                                Format = format!,
                                Width = width,
                                Height = height,
                                Sha256 = Hashing.Sha256Hex(bytes),
                                PageNo = page.Number,
                                Bbox = bbox,
                                BlockIndex = -1,
                            }, imageIndex));
                        }
                        catch (Exception ex)
                        {
                            _logger?.LogWarning(ex, "读取 PDF 图片失败：第 {Page} 页", page.Number);
                        }
                    }

                    // 同一页多图按页面从上到下、从左到右排序，保证图片 ID 与正文阅读顺序一致；
                    // PDF 坐标原点在左下角，因此顶部 = Bottom + Height。
                    pageImages = orderedImages
                        .OrderByDescending(item => ImageTop(item.Image))
                        .ThenBy(item => ImageLeft(item.Image))
                        .ThenBy(item => item.OriginalOrder)
                        .Select(item => item.Image)
                        .ToList();
                    parsed.Images.AddRange(pageImages);
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "读取 PDF 页面图片集合失败：第 {Page} 页", page.Number);
                }

                pageInfos.Add(new TextLayerDetector.PageInfo(
                    page.Number,
                    TextLayerDetector.CountNonWhitespace(text),
                    imageCount > 0));
                pageLayouts.Add(new PageLayout
                {
                    PageNumber = page.Number,
                    Lines = lines,
                    Images = pageImages,
                });
            }

            TextLayerDetector.EnsureTextLayer(pageInfos, _minCharsPerPage);
            RemoveRepeatedHeadersFooters(pageLayouts);

            for (var i = 0; i < pageLayouts.Count; i++)
            {
                var layout = pageLayouts[i];
                var text = CleanPageText(string.Join('\n', layout.Lines.Select(line => line.Text)));
                parsed.Blocks.Add(new ParsedBlock
                {
                    Index = i,
                    LocatorStart = layout.PageNumber,
                    LocatorEnd = layout.PageNumber,
                    Text = text,
                    HeadingLevel = 0,
                });
                layout.BlockIndex = i;
                foreach (var image in layout.Images)
                {
                    image.BlockIndex = i;
                    image.AnchorOffset = ComputeImageAnchorOffset(layout.Lines, image, text);
                }
            }

            parsed.LocatorCount = pageLayouts.Count;
            return parsed;
        }
    }

    private static List<PageLayoutLine> ExtractPageLines(Page page)
    {
        var result = new List<PageLayoutLine>();
        var wordInfos = new List<WordInfo>();
        foreach (var word in page.GetWords())
        {
            var text = word.Text;
            if (string.IsNullOrEmpty(text))
            {
                continue;
            }

            var bounds = word.BoundingBox;
            var baseline = word.Letters.Count > 0
                ? word.Letters.Average(letter => letter.StartBaseLine.Y)
                : bounds.Bottom;
            wordInfos.Add(new WordInfo(
                text,
                baseline,
                bounds.Left,
                bounds.Right,
                bounds.Top,
                bounds.Bottom));
        }

        if (wordInfos.Count == 0)
        {
            var fallback = CleanPageText(ContentOrderTextExtractor.GetText(page) ?? string.Empty);
            if (string.IsNullOrEmpty(fallback))
            {
                return result;
            }

            return fallback
                .Split('\n')
                .Select((line, index) => new PageLayoutLine
                {
                    Text = line.TrimEnd(),
                    Baseline = -index,
                    Top = -index,
                    Bottom = -index,
                    Left = 0,
                    Right = 0,
                })
                .ToList();
        }

        var groups = new List<(double Baseline, List<WordInfo> Words)>();
        foreach (var word in wordInfos
                     .OrderByDescending(item => item.Baseline)
                     .ThenBy(item => item.Left))
        {
            if (groups.Count > 0 &&
                Math.Abs(groups[^1].Baseline - word.Baseline) <= LineBaselineTolerance)
            {
                var group = groups[^1];
                group.Words.Add(word);
                group.Baseline = (group.Baseline * (group.Words.Count - 1) + word.Baseline) / group.Words.Count;
                groups[^1] = group;
            }
            else
            {
                groups.Add((word.Baseline, new List<WordInfo> { word }));
            }
        }

        foreach (var group in groups.OrderByDescending(item => item.Baseline))
        {
            var words = group.Words.OrderBy(item => item.Left).ToList();
            var builder = new StringBuilder();
            WordInfo? previous = null;
            foreach (var word in words)
            {
                if (previous is not null)
                {
                    var bothCjk = IsCjkOrFullWidth(previous.Text[^1]) && IsCjkOrFullWidth(word.Text[0]);
                    var gap = word.Left - previous.Right;
                    if (!bothCjk && gap > 0.5)
                    {
                        builder.Append(' ');
                    }
                }

                builder.Append(word.Text);
                previous = word;
            }

            var lineText = builder.ToString().TrimEnd();
            if (string.IsNullOrEmpty(lineText))
            {
                continue;
            }

            result.Add(new PageLayoutLine
            {
                Text = lineText,
                Baseline = group.Baseline,
                Top = words.Max(item => item.Top),
                Bottom = words.Min(item => item.Bottom),
                Left = words.Min(item => item.Left),
                Right = words.Max(item => item.Right),
            });
        }

        return result;
    }

    private static int? ComputeImageAnchorOffset(
        IReadOnlyList<PageLayoutLine> lines,
        ParsedImage image,
        string blockText)
    {
        if (image.Bbox is not { Length: >= 4 } bbox || lines.Count == 0)
        {
            return null;
        }

        var imageTop = bbox[1] + bbox[3];
        var aboveCount = 0;
        foreach (var line in lines)
        {
            var lineCenter = (line.Top + line.Bottom) / 2;
            if (lineCenter + ImageAnchorTolerance < imageTop)
            {
                break;
            }

            aboveCount++;
        }

        if (aboveCount <= 0)
        {
            return 0;
        }

        if (aboveCount >= lines.Count)
        {
            return blockText.Length;
        }

        return string.Join('\n', lines.Take(aboveCount).Select(line => line.Text)).Length + 1;
    }

    private static bool IsCjkOrFullWidth(char ch) =>
        ch is >= '\u3000' and <= '\u303F'
            or >= '\u3400' and <= '\u4DBF'
            or >= '\u4E00' and <= '\u9FFF'
            or >= '\uF900' and <= '\uFAFF'
            or >= '\uFF00' and <= '\uFFEF'
            or >= '\u3040' and <= '\u30FF'
            or >= '\uAC00' and <= '\uD7AF';

    private static double ImageTop(ParsedImage image) =>
        image.Bbox is { Length: >= 4 } bbox ? bbox[1] + bbox[3] : double.NegativeInfinity;

    private static double ImageLeft(ParsedImage image) =>
        image.Bbox is { Length: >= 4 } bbox ? bbox[0] : double.PositiveInfinity;

    private static bool TryGetImageBytes(IPdfImage image, out byte[] bytes, out string? format)
    {
        bytes = Array.Empty<byte>();
        format = null;

        if (image.TryGetPng(out var png) && png is { Length: > 0 })
        {
            bytes = png;
            format = "png";
            return true;
        }

        if (image.TryGetBytesAsMemory(out var decoded) && decoded.Length > 0)
        {
            var raw = decoded.ToArray();
            var detected = ImageDimensions.DetectFormat(raw);
            if (detected is not null)
            {
                bytes = raw;
                format = detected;
                return true;
            }
        }

        var rawMemory = image.RawMemory;
        if (!rawMemory.IsEmpty)
        {
            var raw = rawMemory.ToArray();
            var detected = ImageDimensions.DetectFormat(raw);
            if (detected is not null)
            {
                bytes = raw;
                format = detected;
                return true;
            }
        }

        return false;
    }

    private static string CleanPageText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n')
            .Split('\n')
            .Select(line => line.TrimEnd())
            .ToList();

        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[0]))
        {
            lines.RemoveAt(0);
        }

        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1]))
        {
            lines.RemoveAt(lines.Count - 1);
        }

        return string.Join('\n', lines);
    }

    private static void RemoveRepeatedHeadersFooters(List<PageLayout> pages)
    {
        if (pages.Count < 3)
        {
            return;
        }

        var threshold = Math.Max(2, (int)Math.Ceiling(pages.Count * 0.6));
        var headerCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var footerCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var page in pages)
        {
            var nonEmpty = page.Lines.Where(line => !string.IsNullOrWhiteSpace(line.Text)).ToList();
            if (nonEmpty.Count == 0)
            {
                continue;
            }

            Increment(headerCounts, nonEmpty[0].Text.Trim());
            Increment(footerCounts, nonEmpty[^1].Text.Trim());
        }

        var repeatedHeaders = headerCounts
            .Where(kv => kv.Value >= threshold)
            .Select(kv => kv.Key)
            .ToHashSet(StringComparer.Ordinal);
        var repeatedFooters = footerCounts
            .Where(kv => kv.Value >= threshold)
            .Select(kv => kv.Key)
            .ToHashSet(StringComparer.Ordinal);
        if (repeatedHeaders.Count == 0 && repeatedFooters.Count == 0)
        {
            return;
        }

        foreach (var page in pages)
        {
            var firstIndex = page.Lines.FindIndex(line => !string.IsNullOrWhiteSpace(line.Text));
            if (firstIndex >= 0 && repeatedHeaders.Contains(page.Lines[firstIndex].Text.Trim()))
            {
                page.Lines.RemoveAt(firstIndex);
            }

            var lastIndex = page.Lines.FindLastIndex(line => !string.IsNullOrWhiteSpace(line.Text));
            if (lastIndex >= 0 && repeatedFooters.Contains(page.Lines[lastIndex].Text.Trim()))
            {
                page.Lines.RemoveAt(lastIndex);
            }
        }
    }

    private static void Increment(Dictionary<string, int> counts, string key)
    {
        counts[key] = counts.TryGetValue(key, out var count) ? count + 1 : 1;
    }

    private sealed class PageLayout
    {
        public int PageNumber { get; init; }
        public List<PageLayoutLine> Lines { get; init; } = new();
        public List<ParsedImage> Images { get; init; } = new();
        public int BlockIndex { get; set; }
    }

    private sealed class PageLayoutLine
    {
        public string Text { get; init; } = string.Empty;
        public double Baseline { get; init; }
        public double Top { get; init; }
        public double Bottom { get; init; }
        public double Left { get; init; }
        public double Right { get; init; }
    }

    private sealed record WordInfo(string Text, double Baseline, double Left, double Right, double Top, double Bottom);
}
