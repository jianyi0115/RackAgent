using RackAgent.KnowledgeQa.Parsing;

namespace RackAgent.KnowledgeQa.Ingestion;

public sealed class ExtractedImage
{
    public required ImageMetadata Metadata { get; init; }
    public required byte[] Data { get; init; }
    public required string ContentRelativePath { get; init; }
    public int BlockIndex { get; init; }
    public int? PageNo { get; init; }
    public int? ParagraphNo { get; init; }
    public double[]? Bbox { get; init; }
    public int? AnchorOffset { get; init; }
}

public sealed class ImageExtractor
{
    private readonly ILogger? _logger;

    public ImageExtractor(ILogger? logger = null)
    {
        _logger = logger;
    }

    public IReadOnlyList<ExtractedImage> Extract(ParsedDocument parsed, string docId, int minSide)
    {
        var result = new List<ExtractedImage>();
        var seenHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sequence = 0;

        foreach (var image in parsed.Images)
        {
            if (image.Width < minSide || image.Height < minSide)
            {
                _logger?.LogDebug(
                    "过滤小图片（{Width}x{Height} < {MinSide}）：{Format}",
                    image.Width, image.Height, minSide, image.Format);
                continue;
            }

            if (!seenHashes.Add(image.Sha256))
            {
                continue;
            }

            sequence++;
            var folder = image.PageNo is not null
                ? $"page_{image.PageNo.Value:D3}"
                : "word";
            var fileName = $"img_{sequence:D3}.{image.Format}";
            var contentRelative = $"{folder}/{fileName}";
            var storagePath = $"images/{docId}/{contentRelative}";
            var imageId = $"img_{docId[..Math.Min(8, docId.Length)]}_{sequence:D3}";

            var metadata = new ImageMetadata
            {
                ImageId = imageId,
                DocId = docId,
                PageNo = image.PageNo,
                Bbox = image.Bbox,
                Width = image.Width,
                Height = image.Height,
                Format = image.Format,
                Sha256 = image.Sha256,
                StoragePath = storagePath,
            };

            result.Add(new ExtractedImage
            {
                Metadata = metadata,
                Data = image.Data,
                ContentRelativePath = contentRelative,
                BlockIndex = image.BlockIndex,
                PageNo = image.PageNo,
                ParagraphNo = image.ParagraphNo,
                Bbox = image.Bbox,
                AnchorOffset = image.AnchorOffset,
            });
        }

        return result;
    }
}
