using System.Text;
using RackAgent.KnowledgeQa.Parsing;

namespace RackAgent.KnowledgeQa.Ingestion;

public sealed record ChunkingResult(TreeDocument Tree, ChunksDocument Chunks);

public sealed class Chunker
{
    private readonly ILogger? _logger;

    public Chunker(ILogger? logger = null)
    {
        _logger = logger;
    }

    public ChunkingResult Process(
        string docId,
        ParsedDocument parsed,
        IReadOnlyList<ExtractedImage> images,
        TreeDocument tree,
        int maxParentChars = KnowledgeQaConstants.MaxParentChunkChars)
    {
        var blocks = BuildBlocks(parsed, images);
        var imagesByBlock = images
            .GroupBy(image => image.BlockIndex)
            .ToDictionary(group => group.Key, group => group.OrderBy(image => image.Metadata.ImageId, StringComparer.Ordinal).ToList());
        var blockById = parsed.Blocks.ToDictionary(block => block.Index);

        List<BlockText> BlocksInRange(Locator locator) =>
            blocks.Where(block => block.LocatorStart >= locator.Start && block.LocatorEnd <= locator.End).ToList();

        string BuildNodeText(Locator locator)
        {
            var texts = BlocksInRange(locator)
                .Select(block => block.Text)
                .Where(text => !string.IsNullOrEmpty(text))
                .ToList();
            return string.Join("\n", texts);
        }

        List<string> ImagesInRange(Locator locator)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var block in parsed.Blocks)
            {
                if (block.LocatorStart < locator.Start || block.LocatorEnd > locator.End)
                {
                    continue;
                }

                if (!imagesByBlock.TryGetValue(block.Index, out var blockImages))
                {
                    continue;
                }

                foreach (var image in blockImages)
                {
                    if (seen.Add(image.Metadata.ImageId))
                    {
                        result.Add(image.Metadata.ImageId);
                    }
                }
            }

            return result;
        }

        var explicitTexts = new Dictionary<string, string>(StringComparer.Ordinal);
        var nextNodeIndex = FindMaxNodeIndex(tree) + 1;

        string NextNodeId() => $"n{nextNodeIndex++:D4}";

        void SplitLongLeaves(TreeNode node)
        {
            node.ImageIds = ImagesInRange(node.Locator);
            if (node.Children.Count == 0)
            {
                var text = BuildNodeText(node.Locator);
                if (text.Length <= maxParentChars)
                {
                    return;
                }

                var parts = SplitRange(node.Locator, maxParentChars);
                if (parts.Count <= 1)
                {
                    return;
                }

                _logger?.LogInformation(
                    "叶子节点 {NodeId} 父块 {Length} 字符超过上限 {Max}，拆分为 {Parts} 个合成叶子",
                    node.NodeId, text.Length, maxParentChars, parts.Count);
                var syntheticChildren = new List<TreeNode>();
                for (var i = 0; i < parts.Count; i++)
                {
                    var part = parts[i];
                    var childId = NextNodeId();
                    var title = $"{node.Title}（续{ToChineseNumber(i + 1)}）";
                    var child = new TreeNode
                    {
                        NodeId = childId,
                        Title = title,
                        SectionPath = $"{node.SectionPath} > {title}",
                        Locator = new Locator { Start = part.LocatorStart, End = part.LocatorEnd },
                        Summary = node.Summary,
                        ImageIds = ImagesInRange(new Locator { Start = part.LocatorStart, End = part.LocatorEnd }),
                        Children = new List<TreeNode>(),
                    };
                    explicitTexts[childId] = part.Text;
                    syntheticChildren.Add(child);
                }

                node.Children = syntheticChildren;
                return;
            }

            foreach (var child in node.Children)
            {
                SplitLongLeaves(child);
            }

            node.ImageIds = ImagesInRange(node.Locator);
        }

        List<SplitPart> SplitRange(Locator locator, int maxChars)
        {
            var units = new List<TextUnit>();
            var rangeBlocks = BlocksInRange(locator);
            var hasPreviousBlock = false;
            foreach (var block in rangeBlocks)
            {
                if (string.IsNullOrEmpty(block.Text))
                {
                    continue;
                }

                var separator = hasPreviousBlock ? "\n" : string.Empty;
                if (block.Text.Length <= maxChars)
                {
                    units.Add(new TextUnit(block.LocatorStart, block.LocatorEnd, block.Text, separator));
                }
                else
                {
                    var pieces = SplitText(block.Text, maxChars);
                    for (var i = 0; i < pieces.Count; i++)
                    {
                        units.Add(new TextUnit(
                            block.LocatorStart,
                            block.LocatorEnd,
                            pieces[i],
                            i == 0 ? separator : string.Empty));
                    }
                }

                hasPreviousBlock = true;
            }

            var parts = new List<SplitPart>();
            var builder = new StringBuilder();
            var currentStart = 0;
            var currentEnd = 0;

            void Flush()
            {
                if (builder.Length == 0)
                {
                    return;
                }

                parts.Add(new SplitPart(currentStart, currentEnd, builder.ToString()));
                builder.Clear();
            }

            foreach (var unit in units)
            {
                var additionLength = (builder.Length > 0 ? unit.Separator.Length : 0) + unit.Text.Length;
                if (builder.Length > 0 && builder.Length + additionLength > maxChars)
                {
                    Flush();
                }

                if (builder.Length == 0)
                {
                    currentStart = unit.LocatorStart;
                    currentEnd = unit.LocatorEnd;
                    builder.Append(unit.Text);
                }
                else
                {
                    builder.Append(unit.Separator).Append(unit.Text);
                    currentEnd = Math.Max(currentEnd, unit.LocatorEnd);
                }
            }

            Flush();
            return parts;
        }

        foreach (var root in tree.Roots)
        {
            SplitLongLeaves(root);
        }

        var chunks = new ChunksDocument
        {
            SchemaVersion = KnowledgeQaConstants.SchemaVersion,
            DocId = docId,
        };

        void Visit(TreeNode node)
        {
            var text = explicitTexts.TryGetValue(node.NodeId, out var explicitText)
                ? explicitText
                : BuildNodeText(node.Locator);
            var imageIds = ImagesInRange(node.Locator);
            node.ImageIds = imageIds;

            var parentChunkId = $"{docId}:{node.NodeId}:p";
            chunks.Chunks.Add(new Chunk
            {
                ChunkId = parentChunkId,
                ParentId = null,
                DocId = docId,
                NodeId = node.NodeId,
                ChunkKind = "parent",
                Ordinal = 0,
                SectionPath = node.SectionPath,
                LocatorStart = node.Locator.Start,
                LocatorEnd = node.Locator.End,
                Text = text,
                ImageIds = imageIds,
            });

            if (text.Length > 0)
            {
                var childTexts = CreateChildTexts(text);
                for (var i = 0; i < childTexts.Count; i++)
                {
                    chunks.Chunks.Add(new Chunk
                    {
                        ChunkId = $"{docId}:{node.NodeId}:c:{i:D4}",
                        ParentId = parentChunkId,
                        DocId = docId,
                        NodeId = node.NodeId,
                        ChunkKind = "child",
                        Ordinal = i,
                        SectionPath = node.SectionPath,
                        LocatorStart = node.Locator.Start,
                        LocatorEnd = node.Locator.End,
                        Text = childTexts[i],
                        ImageIds = imageIds,
                    });
                }
            }

            foreach (var child in node.Children)
            {
                Visit(child);
            }
        }

        foreach (var root in tree.Roots)
        {
            Visit(root);
        }

        return new ChunkingResult(tree, chunks);
    }

    private static List<BlockText> BuildBlocks(ParsedDocument parsed, IReadOnlyList<ExtractedImage> images)
    {
        var imagesByBlock = images
            .Where(image => image.BlockIndex >= 0)
            .GroupBy(image => image.BlockIndex)
            .ToDictionary(group => group.Key, group => group.ToList());

        var blocks = new List<BlockText>();
        foreach (var block in parsed.Blocks)
        {
            var builder = new StringBuilder();
            imagesByBlock.TryGetValue(block.Index, out var blockImages);
            blockImages ??= new List<ExtractedImage>();
            if (string.Equals(parsed.LocatorKind, KnowledgeQaConstants.LocatorPage, StringComparison.OrdinalIgnoreCase))
            {
                builder.Append("【第 ").Append(block.LocatorStart);
                if (block.LocatorEnd != block.LocatorStart)
                {
                    builder.Append('–').Append(block.LocatorEnd);
                }

                builder.Append(" 页】");
                if (!string.IsNullOrEmpty(block.Text) || blockImages.Count > 0)
                {
                    builder.Append('\n');
                }
            }
            var markers = new Dictionary<ExtractedImage, string>();
            for (var i = 0; i < blockImages.Count; i++)
            {
                markers[blockImages[i]] = FormatImageMarker(blockImages[i], i, blockImages.Count);
            }

            var bodyText = block.Text ?? string.Empty;
            var anchored = blockImages
                .Select((image, index) => (Image: image, Index: index, Offset: image.AnchorOffset))
                .Where(item => item.Offset is not null)
                .OrderBy(item => item.Offset!.Value)
                .ThenBy(item => item.Index)
                .ToList();
            var anchoredImages = new HashSet<ExtractedImage>(anchored.Select(item => item.Image));
            if (anchored.Count > 0)
            {
                var bodyBuilder = new StringBuilder();
                var cursor = 0;
                foreach (var group in anchored.GroupBy(item => Math.Clamp(item.Offset!.Value, 0, bodyText.Length)))
                {
                    if (group.Key > cursor)
                    {
                        bodyBuilder.Append(bodyText, cursor, group.Key - cursor);
                        cursor = group.Key;
                    }

                    foreach (var item in group)
                    {
                        AppendMarkerLine(bodyBuilder, markers[item.Image]);
                    }
                }

                if (cursor < bodyText.Length)
                {
                    bodyBuilder.Append(bodyText, cursor, bodyText.Length - cursor);
                }

                bodyText = bodyBuilder.ToString().TrimEnd('\n');
            }

            builder.Append(bodyText);

            // 未提供锚点的图片（例如 Word 段落内图片）落在所属块末尾；
            // PDF 图片在解析阶段按 bbox 与正文行的位置计算 AnchorOffset，直接嵌入对应行之间。
            foreach (var image in blockImages.Where(image => !anchoredImages.Contains(image)))
            {
                AppendMarkerLine(builder, markers[image]);
            }

            blocks.Add(new BlockText(block.Index, block.LocatorStart, block.LocatorEnd, builder.ToString().TrimEnd('\n')));
        }

        return blocks;
    }

    private static string FormatImageMarker(ExtractedImage image, int index, int total)
    {
        var orderSuffix = total > 1
            ? $"｜本处第 {index + 1}/{total} 张（按原文顺序）"
            : string.Empty;
        var caption = image.Metadata.Caption?.Trim();
        return !string.IsNullOrWhiteSpace(caption)
            ? $"【图：{caption}】【图片ID：{image.Metadata.ImageId}{orderSuffix}】"
            : $"【图片ID：{image.Metadata.ImageId}{orderSuffix}｜未生成描述】";
    }

    private static void AppendMarkerLine(StringBuilder builder, string marker)
    {
        if (builder.Length > 0 && builder[^1] != '\n')
        {
            builder.Append('\n');
        }

        builder.Append(marker).Append('\n');
    }

    private static List<string> CreateChildTexts(string parentText)
    {
        const int minChars = KnowledgeQaConstants.MinChildChunkChars;
        const int maxChars = KnowledgeQaConstants.MaxChildChunkChars;
        if (parentText.Length <= maxChars)
        {
            return new List<string> { parentText };
        }

        var result = new List<string>();
        var start = 0;
        while (start < parentText.Length)
        {
            if (parentText.Length - start <= maxChars)
            {
                result.Add(parentText[start..]);
                break;
            }

            var end = FindChildBoundary(parentText, start, minChars, maxChars);
            if (end <= start)
            {
                end = Math.Min(parentText.Length, start + maxChars);
            }

            result.Add(parentText[start..end]);
            var length = end - start;
            var overlap = (int)Math.Round(length * KnowledgeQaConstants.ChildChunkOverlapRatio);
            overlap = Math.Clamp(
                overlap,
                (int)Math.Ceiling(length * 0.10),
                Math.Max((int)Math.Ceiling(length * 0.10), (int)Math.Floor(length * 0.20)));
            var nextStart = end - overlap;
            if (nextStart <= start)
            {
                nextStart = start + 1;
            }

            start = nextStart;
        }

        return result;
    }

    private static int FindChildBoundary(string text, int start, int minChars, int maxChars)
    {
        var limit = Math.Min(text.Length, start + maxChars);
        var minCut = Math.Min(limit, start + minChars);
        for (var i = limit - 1; i >= minCut; i--)
        {
            var ch = text[i];
            if (ch is '\n' or '。' or '！' or '？' or '；' or '!' or '?' or ';' or '，' or ',' or '、')
            {
                return i + 1;
            }
        }

        return limit;
    }

    private static List<string> SplitText(string text, int maxChars)
    {
        var result = new List<string>();
        var index = 0;
        while (index < text.Length)
        {
            if (text.Length - index <= maxChars)
            {
                result.Add(text[index..]);
                break;
            }

            var limit = index + maxChars;
            var minCut = index + Math.Max(1, maxChars / 2);
            var cut = -1;
            for (var i = limit - 1; i >= minCut; i--)
            {
                var ch = text[i];
                if (ch is '\n' or '。' or '！' or '？' or '；' or '!' or '?' or ';' or '，' or ',' or '、' || char.IsWhiteSpace(ch))
                {
                    cut = i + 1;
                    break;
                }
            }

            if (cut < 0)
            {
                cut = limit;
            }

            // 避免切断英文单词、数字与错误码 token
            while (cut > minCut && cut < text.Length && IsTokenChar(text[cut - 1]) && IsTokenChar(text[cut]))
            {
                cut--;
            }

            if (cut <= index)
            {
                cut = limit;
            }

            result.Add(text[index..cut]);
            index = cut;
        }

        return result;
    }

    private static bool IsTokenChar(char ch) =>
        char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.';

    private static int FindMaxNodeIndex(TreeDocument tree)
    {
        var max = 0;
        void Visit(TreeNode node)
        {
            if (node.NodeId.Length > 1 && int.TryParse(node.NodeId.AsSpan(1), out var index))
            {
                max = Math.Max(max, index);
            }

            foreach (var child in node.Children)
            {
                Visit(child);
            }
        }

        foreach (var root in tree.Roots)
        {
            Visit(root);
        }

        return max;
    }

    private static string ToChineseNumber(int value)
    {
        var digits = new[] { "零", "一", "二", "三", "四", "五", "六", "七", "八", "九" };
        if (value is >= 1 and <= 9)
        {
            return digits[value];
        }

        if (value == 10)
        {
            return "十";
        }

        if (value < 20)
        {
            return "十" + digits[value - 10];
        }

        if (value < 100)
        {
            var tens = value / 10;
            var ones = value % 10;
            return digits[tens] + "十" + (ones == 0 ? string.Empty : digits[ones]);
        }

        return value.ToString();
    }

    private sealed record BlockText(int Index, int LocatorStart, int LocatorEnd, string Text);

    private sealed record TextUnit(int LocatorStart, int LocatorEnd, string Text, string Separator);

    private sealed record SplitPart(int LocatorStart, int LocatorEnd, string Text);
}
