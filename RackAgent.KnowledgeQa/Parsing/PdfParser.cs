using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using UglyToad.PdfPig.Exceptions;

namespace RackAgent.KnowledgeQa.Parsing;

public sealed class PdfParser
{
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
            var pageTexts = new List<(int PageNumber, string Text)>();

            foreach (var page in document.GetPages())
            {
                var text = ContentOrderTextExtractor.GetText(page) ?? string.Empty;
                text = CleanPageText(text);
                var imageCount = 0;
                try
                {
                    var images = page.GetImages().ToList();
                    imageCount = images.Count;
                    var imageIndex = 0;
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

                            parsed.Images.Add(new ParsedImage
                            {
                                Data = bytes,
                                Format = format!,
                                Width = width,
                                Height = height,
                                Sha256 = Hashing.Sha256Hex(bytes),
                                PageNo = page.Number,
                                Bbox = bbox,
                                BlockIndex = parsed.Blocks.Count,
                            });
                        }
                        catch (Exception ex)
                        {
                            _logger?.LogWarning(ex, "读取 PDF 图片失败：第 {Page} 页", page.Number);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "读取 PDF 页面图片集合失败：第 {Page} 页", page.Number);
                }

                pageInfos.Add(new TextLayerDetector.PageInfo(
                    page.Number,
                    TextLayerDetector.CountNonWhitespace(text),
                    imageCount > 0));
                pageTexts.Add((page.Number, text));
            }

            TextLayerDetector.EnsureTextLayer(pageInfos, _minCharsPerPage);

            RemoveRepeatedHeadersFooters(pageTexts);

            for (var i = 0; i < pageTexts.Count; i++)
            {
                var (pageNumber, text) = pageTexts[i];
                parsed.Blocks.Add(new ParsedBlock
                {
                    Index = i,
                    LocatorStart = pageNumber,
                    LocatorEnd = pageNumber,
                    Text = text,
                    HeadingLevel = 0,
                });
            }

            parsed.LocatorCount = pageTexts.Count;
            return parsed;
        }
    }

    private static bool TryGetImageBytes(UglyToad.PdfPig.Content.IPdfImage image, out byte[] bytes, out string? format)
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

    private static void RemoveRepeatedHeadersFooters(List<(int PageNumber, string Text)> pages)
    {
        if (pages.Count < 3)
        {
            return;
        }

        var linesPerPage = pages
            .Select(page => page.Text.Split('\n').Select(line => line.Trim()).ToList())
            .ToList();
        var threshold = Math.Max(2, (int)Math.Ceiling(pages.Count * 0.6));

        var headerCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var footerCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var lines in linesPerPage)
        {
            var nonEmpty = lines.Where(line => !string.IsNullOrWhiteSpace(line)).ToList();
            if (nonEmpty.Count == 0)
            {
                continue;
            }

            Increment(headerCounts, nonEmpty[0]);
            Increment(footerCounts, nonEmpty[^1]);
        }

        var repeatedHeaders = headerCounts.Where(kv => kv.Value >= threshold).Select(kv => kv.Key).ToHashSet(StringComparer.Ordinal);
        var repeatedFooters = footerCounts.Where(kv => kv.Value >= threshold).Select(kv => kv.Key).ToHashSet(StringComparer.Ordinal);
        if (repeatedHeaders.Count == 0 && repeatedFooters.Count == 0)
        {
            return;
        }

        for (var i = 0; i < pages.Count; i++)
        {
            var lines = linesPerPage[i];
            if (lines.Count > 0 && repeatedHeaders.Contains(lines.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)) ?? string.Empty))
            {
                lines.RemoveAt(lines.FindIndex(l => !string.IsNullOrWhiteSpace(l)));
            }

            var lastIndex = lines.FindLastIndex(l => !string.IsNullOrWhiteSpace(l));
            if (lastIndex >= 0 && repeatedFooters.Contains(lines[lastIndex]))
            {
                lines.RemoveAt(lastIndex);
            }

            pages[i] = (pages[i].PageNumber, string.Join('\n', lines));
        }
    }

    private static void Increment(Dictionary<string, int> counts, string key)
    {
        counts[key] = counts.TryGetValue(key, out var count) ? count + 1 : 1;
    }
}
