using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using RackAgent.KnowledgeQa.Parsing;
using RackAgent.KnowledgeQa.Prompts;

namespace RackAgent.KnowledgeQa.Ingestion;

/// <summary>PageIndex 风格树生成：默认模型输出结构化 JSON，程序校验并分配 nodeId/sectionPath。</summary>
public sealed class TreeBuilder
{
    private const int MaxPromptChars = 48000;
    private const int WindowChars = 20000;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly ILogger? _logger;

    public TreeBuilder(ILogger? logger = null)
    {
        _logger = logger;
    }

    public async Task<TreeDocument> BuildAsync(
        ParsedDocument parsed,
        string docId,
        IChatClient chatClient,
        CancellationToken ct = default)
    {
        if (parsed.LocatorCount <= 0)
        {
            throw new InvalidOperationException("文档不包含可索引的正文内容。");
        }

        var windows = BuildWindows(parsed);
        var roots = new List<TreeNode>();
        foreach (var window in windows)
        {
            ct.ThrowIfCancellationRequested();
            var windowRoots = await RequestWindowRootsAsync(parsed, window, chatClient, ct).ConfigureAwait(false);
            roots.AddRange(windowRoots);
        }

        roots = roots.OrderBy(node => node.Locator.Start).ThenBy(node => node.Locator.End).ToList();
        ValidateCoverage(roots, parsed.LocatorCount);
        var counter = 0;
        foreach (var root in roots)
        {
            AssignIdsAndPaths(root, parentPath: null, ref counter);
        }

        var tree = new TreeDocument
        {
            SchemaVersion = KnowledgeQaConstants.SchemaVersion,
            DocId = docId,
            LocatorKind = parsed.LocatorKind,
            Roots = roots,
        };
        return tree;
    }

    private static List<List<ParsedBlock>> BuildWindows(ParsedDocument parsed)
    {
        var text = FormatPromptText(parsed.Blocks, parsed.LocatorKind);
        if (text.Length <= MaxPromptChars)
        {
            return new List<List<ParsedBlock>> { parsed.Blocks.ToList() };
        }

        var windows = new List<List<ParsedBlock>>();
        var current = new List<ParsedBlock>();
        var currentChars = 0;
        foreach (var block in parsed.Blocks)
        {
            var length = block.Text.Length + 32;
            if (current.Count > 0 && currentChars + length > WindowChars)
            {
                windows.Add(current);
                current = new List<ParsedBlock>();
                currentChars = 0;
            }

            current.Add(block);
            currentChars += length;
        }

        if (current.Count > 0)
        {
            windows.Add(current);
        }

        return windows;
    }

    private async Task<List<TreeNode>> RequestWindowRootsAsync(
        ParsedDocument parsed,
        IReadOnlyList<ParsedBlock> windowBlocks,
        IChatClient chatClient,
        CancellationToken ct)
    {
        var windowStart = windowBlocks.Count > 0 ? windowBlocks.Min(block => block.LocatorStart) : 1;
        var windowEnd = windowBlocks.Count > 0 ? windowBlocks.Max(block => block.LocatorEnd) : parsed.LocatorCount;
        var promptText = FormatPromptText(windowBlocks, parsed.LocatorKind);
        string? feedback = null;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var messages = new List<ChatMessage>
                {
                    new(ChatRole.System, KnowledgeQaPrompts.TreeSystemPrompt),
                    new(ChatRole.User, BuildPrompt(promptText, parsed.LocatorKind, parsed.LocatorCount, windowStart, windowEnd, feedback)),
                };
                var response = await chatClient.GetResponseAsync(messages, null, ct).ConfigureAwait(false);
                var json = response.Text ?? string.Empty;
                var roots = ParseRoots(json, parsed.LocatorCount);
                ValidateRoots(roots, parsed.LocatorCount);
                return roots;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                feedback = ex.Message;
                _logger?.LogWarning(ex, "树生成第 {Attempt} 次失败：{Reason}", attempt + 1, ex.Message);
                if (attempt == 1)
                {
                    throw new InvalidOperationException($"树生成失败：{ex.Message}", ex);
                }
            }
        }

        throw new InvalidOperationException("树生成失败。");
    }

    private static string BuildPrompt(
        string blocksText,
        string locatorKind,
        int locatorCount,
        int windowStart,
        int windowEnd,
        string? feedback)
    {
        var unit = locatorKind == KnowledgeQaConstants.LocatorPage ? "页码" : "段落号";
        var builder = new StringBuilder();
        builder.AppendLine("请根据以下文档内容生成层级目录树。");
        builder.AppendLine("只输出严格 JSON，结构如下：");
        builder.AppendLine("""{"roots":[{"title":"章节标题","summary":"本章内容摘要","locator":{"start":1,"end":3},"children":[...]}]}""");
        builder.AppendLine($"要求：");
        builder.AppendLine($"1. 每个节点必须包含 title、summary、locator.start、locator.end、children（数组）。");
        builder.AppendLine($"2. locator 使用{unit}，必须满足 1 <= start <= end <= {locatorCount}；子节点范围必须在父节点范围内。");
        builder.AppendLine($"3. 根节点范围必须完整覆盖本段内容的 {unit} {windowStart} 到 {windowEnd}，不得留空洞。");
        builder.AppendLine("4. 标题尽量使用原文标题；没有明确标题时按主题归纳。");
        if (!string.IsNullOrWhiteSpace(feedback))
        {
            builder.AppendLine($"上一次输出无效：{feedback}。请重新输出严格 JSON。");
        }

        builder.AppendLine();
        builder.AppendLine("文档内容：");
        builder.Append(blocksText);
        return builder.ToString();
    }

    private static string FormatPromptText(IReadOnlyList<ParsedBlock> blocks, string locatorKind)
    {
        var builder = new StringBuilder();
        foreach (var block in blocks)
        {
            var text = block.Text?.Trim() ?? string.Empty;
            if (locatorKind == KnowledgeQaConstants.LocatorPage)
            {
                builder.Append("【第 ").Append(block.LocatorStart).Append(" 页】\n");
            }
            else
            {
                builder.Append("【段落 ").Append(block.LocatorStart).Append('】');
                if (block.HeadingLevel > 0)
                {
                    builder.Append("[标题级别 ").Append(block.HeadingLevel).Append(']');
                }

                builder.Append('\n');
            }

            if (!string.IsNullOrEmpty(text))
            {
                builder.AppendLine(text);
            }
        }

        return builder.ToString();
    }

    private static List<TreeNode> ParseRoots(string rawJson, int locatorCount)
    {
        var json = ExtractJsonObject(rawJson);
        if (json is null)
        {
            throw new InvalidDataException("模型未返回 JSON 对象。");
        }

        TreeDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<TreeDto>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"模型返回的 JSON 无法解析：{ex.Message}", ex);
        }

        if (dto?.Roots is null || dto.Roots.Count == 0)
        {
            throw new InvalidDataException("模型返回的 roots 为空。");
        }

        return dto.Roots.Select(ConvertNode).ToList();
    }

    private static TreeNode ConvertNode(NodeDto dto)
    {
        var title = dto.Title?.Trim();
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new InvalidDataException("节点缺少 title。");
        }

        if (dto.Locator is null || dto.Locator.Start is null || dto.Locator.End is null)
        {
            throw new InvalidDataException($"节点“{title}”缺少 locator.start/end。");
        }

        var node = new TreeNode
        {
            Title = title,
            Summary = dto.Summary?.Trim() ?? string.Empty,
            Locator = new Locator { Start = dto.Locator.Start.Value, End = dto.Locator.End.Value },
        };
        if (dto.Children is not null)
        {
            foreach (var child in dto.Children)
            {
                node.Children.Add(ConvertNode(child));
            }
        }

        return node;
    }

    private static string? ExtractJsonObject(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var text = raw.Trim();
        // 去掉 ```json ... ``` 围栏
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewLine = text.IndexOf('\n');
            if (firstNewLine >= 0)
            {
                text = text[(firstNewLine + 1)..];
            }

            if (text.EndsWith("```", StringComparison.Ordinal))
            {
                text = text[..^3];
            }
        }

        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            return null;
        }

        return text[start..(end + 1)];
    }

    private static void ValidateRoots(List<TreeNode> roots, int locatorCount)
    {
        foreach (var root in roots)
        {
            ValidateNode(root, locatorCount, parent: null);
        }
    }

    private static void ValidateNode(TreeNode node, int locatorCount, TreeNode? parent)
    {
        if (string.IsNullOrWhiteSpace(node.Title))
        {
            throw new InvalidDataException("节点缺少 title。");
        }

        if (node.Locator.Start < 1 || node.Locator.End > locatorCount || node.Locator.Start > node.Locator.End)
        {
            throw new InvalidDataException(
                $"节点“{node.Title}”范围非法：[{node.Locator.Start}, {node.Locator.End}]");
        }

        if (parent is not null &&
            (node.Locator.Start < parent.Locator.Start || node.Locator.End > parent.Locator.End))
        {
            throw new InvalidDataException($"子节点“{node.Title}”范围超出父节点。");
        }

        foreach (var child in node.Children)
        {
            ValidateNode(child, locatorCount, node);
        }
    }

    private static void ValidateCoverage(List<TreeNode> roots, int locatorCount)
    {
        if (roots.Count == 0)
        {
            throw new InvalidDataException("树为空。");
        }

        var covered = 0;
        foreach (var root in roots.OrderBy(node => node.Locator.Start))
        {
            if (root.Locator.Start > covered + 1)
            {
                throw new InvalidDataException(
                    $"树未覆盖正文：缺少第 {covered + 1} 到第 {root.Locator.Start - 1} 范围。");
            }

            covered = Math.Max(covered, root.Locator.End);
        }

        if (covered < locatorCount)
        {
            throw new InvalidDataException($"树未覆盖正文：缺少第 {covered + 1} 到第 {locatorCount} 范围。");
        }
    }

    private static void AssignIdsAndPaths(TreeNode node, string? parentPath, ref int counter)
    {
        counter++;
        node.NodeId = $"n{counter:D4}";
        node.SectionPath = string.IsNullOrWhiteSpace(parentPath)
            ? node.Title
            : $"{parentPath} > {node.Title}";
        node.Children = node.Children
            .OrderBy(child => child.Locator.Start)
            .ThenBy(child => child.Locator.End)
            .ToList();
        foreach (var child in node.Children)
        {
            AssignIdsAndPaths(child, node.SectionPath, ref counter);
        }
    }

    private sealed class TreeDto
    {
        public List<NodeDto>? Roots { get; set; }
    }

    private sealed class NodeDto
    {
        public string? Title { get; set; }
        public string? Summary { get; set; }
        public LocatorDto? Locator { get; set; }
        public List<NodeDto>? Children { get; set; }
    }

    private sealed class LocatorDto
    {
        public int? Start { get; set; }
        public int? End { get; set; }
    }
}
