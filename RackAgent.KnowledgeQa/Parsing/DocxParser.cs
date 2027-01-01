using System.Text;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using A = DocumentFormat.OpenXml.Drawing;

namespace RackAgent.KnowledgeQa.Parsing;

public sealed partial class DocxParser
{
    private readonly ILogger? _logger;

    public DocxParser(ILogger? logger = null)
    {
        _logger = logger;
    }

    public ParsedDocument Parse(string path)
    {
        using var document = WordprocessingDocument.Open(path, false);
        var mainPart = document.MainDocumentPart
            ?? throw new InvalidDataException("Word 文档缺少主文档部件。");
        var body = mainPart.Document?.Body
            ?? throw new InvalidDataException("Word 文档缺少正文。");

        var styleNames = BuildStyleNames(mainPart);
        var parsed = new ParsedDocument { LocatorKind = KnowledgeQaConstants.LocatorParagraph };
        var paragraphNumber = 0;

        foreach (var element in body.ChildElements)
        {
            if (element is Paragraph paragraph)
            {
                paragraphNumber++;
                var block = CreateBlock(parsed, paragraphNumber, paragraphNumber, paragraph.InnerText, GetHeadingLevel(paragraph, styleNames));
                var styleId = paragraph.ParagraphProperties?.ParagraphStyleId?.Val?.Value;
                block.StyleName = styleId is not null && styleNames.TryGetValue(styleId, out var styleName) ? styleName : styleId;
                ExtractParagraphImages(paragraph, mainPart, parsed, paragraphNumber, block);
            }
            else if (element is Table table)
            {
                foreach (var row in table.Elements<TableRow>())
                {
                    paragraphNumber++;
                    var cells = row.Elements<TableCell>()
                        .Select(cell => string.Join(" ", cell.Elements<Paragraph>().Select(p => p.InnerText).Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim())));
                    var text = string.Join(" | ", cells);
                    var block = CreateBlock(parsed, paragraphNumber, paragraphNumber, text, 0);
                    foreach (var tableParagraph in row.Descendants<Paragraph>())
                    {
                        ExtractParagraphImages(tableParagraph, mainPart, parsed, paragraphNumber, block);
                    }
                }
            }
        }

        parsed.LocatorCount = paragraphNumber;
        return parsed;
    }

    private static ParsedBlock CreateBlock(ParsedDocument parsed, int start, int end, string text, int headingLevel)
    {
        var block = new ParsedBlock
        {
            Index = parsed.Blocks.Count,
            LocatorStart = start,
            LocatorEnd = end,
            Text = text ?? string.Empty,
            HeadingLevel = headingLevel,
        };
        parsed.Blocks.Add(block);
        return block;
    }

    private static Dictionary<string, string> BuildStyleNames(MainDocumentPart mainPart)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var styles = mainPart.StyleDefinitionsPart?.Styles;
        if (styles is null)
        {
            return result;
        }

        foreach (var style in styles.Elements<Style>())
        {
            var id = style.StyleId?.Value;
            var name = style.StyleName?.Val?.Value;
            if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(name))
            {
                result[id] = name;
            }
        }

        return result;
    }

    private static int GetHeadingLevel(Paragraph paragraph, Dictionary<string, string> styleNames)
    {
        var properties = paragraph.ParagraphProperties;
        if (properties?.OutlineLevel?.Val?.Value is { } outline && outline is >= 0 and < 9)
        {
            return outline + 1;
        }

        var styleId = properties?.ParagraphStyleId?.Val?.Value;
        if (!string.IsNullOrWhiteSpace(styleId))
        {
            if (TryParseHeading(styleId, out var level))
            {
                return level;
            }

            if (styleNames.TryGetValue(styleId, out var name) && TryParseHeading(name, out level))
            {
                return level;
            }
        }

        return 0;
    }

    private static bool TryParseHeading(string value, out int level)
    {
        level = 0;
        var match = HeadingRegex().Match(value.Trim());
        if (match.Success && int.TryParse(match.Groups[1].Value, out var parsed) && parsed is >= 1 and <= 9)
        {
            level = parsed;
            return true;
        }

        return false;
    }

    private void ExtractParagraphImages(Paragraph paragraph, MainDocumentPart mainPart, ParsedDocument parsed, int paragraphNumber, ParsedBlock block)
    {
        foreach (var blip in paragraph.Descendants<A.Blip>())
        {
            var relationshipId = blip.Embed?.Value;
            if (string.IsNullOrWhiteSpace(relationshipId))
            {
                continue;
            }

            try
            {
                if (mainPart.GetPartById(relationshipId) is not ImagePart imagePart)
                {
                    continue;
                }

                using var stream = imagePart.GetStream(FileMode.Open, FileAccess.Read);
                using var memory = new MemoryStream();
                stream.CopyTo(memory);
                var data = memory.ToArray();
                if (data.Length == 0)
                {
                    continue;
                }

                var format = ImageDimensions.DetectFormat(data) ?? FormatFromContentType(imagePart.ContentType);
                if (format is null || !ImageDimensions.TryRead(data, format, out var width, out var height))
                {
                    _logger?.LogWarning("跳过无法解码的 Word 图片：段落 {Paragraph}, 内容类型 {ContentType}", paragraphNumber, imagePart.ContentType);
                    continue;
                }

                parsed.Images.Add(new ParsedImage
                {
                    Data = data,
                    Format = format,
                    Width = width,
                    Height = height,
                    Sha256 = Hashing.Sha256Hex(data),
                    ParagraphNo = paragraphNumber,
                    BlockIndex = block.Index,
                });
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "读取 Word 图片失败：段落 {Paragraph}", paragraphNumber);
            }
        }
    }

    private static string? FormatFromContentType(string? contentType) => contentType?.ToLowerInvariant() switch
    {
        "image/png" => "png",
        "image/jpeg" or "image/jpg" => "jpg",
        "image/gif" => "gif",
        "image/bmp" => "bmp",
        "image/x-emf" or "image/emf" => "emf",
        "image/x-wmf" or "image/wmf" => "wmf",
        _ => null,
    };

    [GeneratedRegex(@"^(?:(?:heading|标题)\s*)?([1-9])$", RegexOptions.IgnoreCase)]
    private static partial Regex HeadingRegex();
}
