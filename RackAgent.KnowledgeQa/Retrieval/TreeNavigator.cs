using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using RackAgent.KnowledgeQa.Prompts;
using RackAgent.KnowledgeQa.Storage;

namespace RackAgent.KnowledgeQa.Retrieval;

public sealed record NavigationHit(string NodeId, string? Reason);

public sealed record NavigationResult(IReadOnlyList<NavigationHit> Hits, bool Degraded, string? Reason = null);

public sealed class KnowledgeQaRetrievalException : Exception
{
    public KnowledgeQaRetrievalException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}

public sealed class NavigationFormatException : Exception
{
    public NavigationFormatException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}

/// <summary>PageIndex 风格的有界逐层树导航；只有叶子节点可成为答案。</summary>
public sealed class TreeNavigator
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly IChatClient _chatClient;
    private readonly IKnowledgeQaRepository _repository;
    private readonly IKnowledgeQaTokenizer _tokenizer;
    private readonly ILogger? _logger;

    public TreeNavigator(
        IChatClient chatClient,
        IKnowledgeQaRepository repository,
        IKnowledgeQaTokenizer tokenizer,
        ILogger? logger = null)
    {
        _chatClient = chatClient;
        _repository = repository;
        _tokenizer = tokenizer;
        _logger = logger;
    }

    public async Task<NavigationResult> NavigateAsync(
        string query,
        KnowledgeQaDocumentInfo doc,
        TreeDocument tree,
        int maxDepth,
        int maxNodesPerLevel,
        int topKChapters,
        CancellationToken ct = default)
    {
        var nodesById = new Dictionary<string, TreeNode>(StringComparer.Ordinal);
        var preorder = new Dictionary<string, int>(StringComparer.Ordinal);
        var order = 0;
        void Index(TreeNode node)
        {
            nodesById[node.NodeId] = node;
            preorder[node.NodeId] = order++;
            foreach (var child in node.Children)
            {
                Index(child);
            }
        }

        foreach (var root in tree.Roots)
        {
            Index(root);
        }

        var parentChunkCache = new Dictionary<string, Chunk?>(StringComparer.Ordinal);
        int GetCharCount(TreeNode node)
        {
            if (parentChunkCache.TryGetValue(node.NodeId, out var cached))
            {
                return cached?.Text.Length ?? 0;
            }

            Chunk? chunk = null;
            try
            {
                chunk = _repository.GetParentChunk(doc.DocId, node.NodeId);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "读取父块字符数失败：{DocId}/{NodeId}", doc.DocId, node.NodeId);
            }

            parentChunkCache[node.NodeId] = chunk;
            return chunk?.Text.Length ?? 0;
        }

        var queryTokens = _tokenizer.TokenizeQuery(query).Distinct(StringComparer.Ordinal).ToList();

        int LexicalScore(TreeNode node)
        {
            if (queryTokens.Count == 0)
            {
                return 0;
            }

            static int CountMatches(string? text, IKnowledgeQaTokenizer tokenizer, IReadOnlyList<string> tokens)
            {
                if (string.IsNullOrWhiteSpace(text))
                {
                    return 0;
                }

                var nodeTokens = new HashSet<string>(tokenizer.TokenizeForIndex(text), StringComparer.Ordinal);
                return tokens.Count(nodeTokens.Contains);
            }

            return CountMatches(node.Title, _tokenizer, queryTokens) * 2
                   + CountMatches(node.Summary, _tokenizer, queryTokens)
                   + CountMatches(node.SectionPath, _tokenizer, queryTokens);
        }

        List<TreeNode> TrimFrontier(IEnumerable<TreeNode> nodes)
        {
            var list = nodes.ToList();
            if (list.Count <= maxNodesPerLevel)
            {
                return list;
            }

            return list
                .Select(node => (node, score: LexicalScore(node)))
                .OrderByDescending(item => item.score)
                .ThenBy(item => preorder.GetValueOrDefault(item.node.NodeId, int.MaxValue))
                .Take(maxNodesPerLevel)
                .OrderBy(item => preorder.GetValueOrDefault(item.node.NodeId, int.MaxValue))
                .Select(item => item.node)
                .ToList();
        }

        IEnumerable<TreeNode> LeafDescendants(TreeNode node)
        {
            if (node.Children.Count == 0)
            {
                yield return node;
                yield break;
            }

            foreach (var child in node.Children)
            {
                foreach (var leaf in LeafDescendants(child))
                {
                    yield return leaf;
                }
            }
        }

        IEnumerable<TreeNode> AllLeaves() => tree.Roots.SelectMany(LeafDescendants);

        List<NavigationHit> LexicalFallback(string reason, IEnumerable<TreeNode>? pool = null, int? limit = null)
        {
            var leaves = (pool ?? AllLeaves()).ToList();
            var max = limit ?? topKChapters;
            if (max <= 0)
            {
                return new List<NavigationHit>();
            }

            return leaves
                .Select(node => (node, score: LexicalScore(node)))
                .Where(item => item.score > 0)
                .OrderByDescending(item => item.score)
                .ThenBy(item => preorder.GetValueOrDefault(item.node.NodeId, int.MaxValue))
                .Take(max)
                .OrderBy(item => preorder.GetValueOrDefault(item.node.NodeId, int.MaxValue))
                .Select(item => new NavigationHit(item.node.NodeId, reason))
                .ToList();
        }

        var answers = new List<(TreeNode Node, string? Reason)>();
        var answerIds = new HashSet<string>(StringComparer.Ordinal);
        var frontier = TrimFrontier(tree.Roots);
        var degraded = false;
        string? lastReason = null;

        for (var depth = 1; depth <= maxDepth && frontier.Count > 0; depth++)
        {
            ct.ThrowIfCancellationRequested();
            NavigationResponse response;
            try
            {
                response = await RequestNavigationAsync(query, frontier, doc, GetCharCount, depth, ct).ConfigureAwait(false);
            }
            catch (NavigationFormatException ex)
            {
                _logger?.LogWarning(ex, "树导航输出连续无法解析，回退词面打分：{DocId}", doc.DocId);
                var fallback = LexicalFallback("词面回退：" + ex.Message);
                return new NavigationResult(fallback, true, lastReason);
            }

            lastReason = response.Reason;
            var frontierById = frontier.ToDictionary(node => node.NodeId, StringComparer.Ordinal);
            var drillDown = new Dictionary<string, TreeNode>(StringComparer.Ordinal);

            void AddAnswer(TreeNode node)
            {
                if (answerIds.Add(node.NodeId))
                {
                    answers.Add((node, lastReason));
                }
            }

            foreach (var id in response.DrillDown)
            {
                if (!frontierById.TryGetValue(id, out var node))
                {
                    continue;
                }

                if (node.Children.Count == 0)
                {
                    AddAnswer(node);
                }
                else
                {
                    drillDown[node.NodeId] = node;
                }
            }

            foreach (var id in response.AnswerNodes)
            {
                if (!frontierById.TryGetValue(id, out var node))
                {
                    continue;
                }

                if (node.Children.Count == 0)
                {
                    AddAnswer(node);
                }
                else
                {
                    // 完整流程/整体问题允许直接注入内部节点的完整父块（不超单次证据预算），
                    // 避免跨章节流程被拆成大量叶子后在 TopK 截断中丢失步骤；
                    // 父块过大时仍按下钻处理，由叶子节点提供细节。
                    var charCount = GetCharCount(node);
                    if (charCount > 0 && charCount <= KnowledgeQaConstants.MaxEvidenceChars)
                    {
                        AddAnswer(node);
                    }
                    else
                    {
                        drillDown[node.NodeId] = node;
                    }
                }
            }

            if (depth == maxDepth)
            {
                if (drillDown.Count > 0)
                {
                    var remaining = Math.Max(0, topKChapters - answers.Count);
                    if (remaining > 0)
                    {
                        var leaves = drillDown.Values.SelectMany(LeafDescendants).Distinct().ToList();
                        var fallback = leaves
                            .Select(node => (node, score: LexicalScore(node)))
                            .OrderByDescending(item => item.score)
                            .ThenBy(item => preorder.GetValueOrDefault(item.node.NodeId, int.MaxValue))
                            .Take(remaining)
                            .OrderBy(item => preorder.GetValueOrDefault(item.node.NodeId, int.MaxValue))
                            .ToList();
                        foreach (var (node, _) in fallback)
                        {
                            if (answerIds.Add(node.NodeId))
                            {
                                answers.Add((node, "达到最大导航深度，按词面得分降级命中"));
                            }
                        }

                        if (fallback.Any(item => item.score > 0))
                        {
                            degraded = true;
                        }
                    }
                }

                break;
            }

            if (drillDown.Count == 0)
            {
                break;
            }

            frontier = TrimFrontier(drillDown.Values.SelectMany(node => node.Children));
        }

        var hits = answers
            .GroupBy(item => item.Node.NodeId, StringComparer.Ordinal)
            .Select(group => group.First())
            .OrderBy(item => preorder.GetValueOrDefault(item.Node.NodeId, int.MaxValue))
            .Select(item => new NavigationHit(item.Node.NodeId, item.Reason))
            .ToList();
        return new NavigationResult(hits, degraded, lastReason);
    }

    private async Task<NavigationResponse> RequestNavigationAsync(
        string query,
        IReadOnlyList<TreeNode> frontier,
        KnowledgeQaDocumentInfo doc,
        Func<TreeNode, int> getCharCount,
        int depth,
        CancellationToken ct)
    {
        var prompt = BuildPrompt(query, frontier, doc, getCharCount);
        NavigationFormatException? lastFormatError = null;
        Exception? lastRequestError = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var stopwatch = Stopwatch.StartNew();
            var responseChars = 0;
            var isRetry = attempt > 0;
            try
            {
                var messages = new List<ChatMessage>
                {
                    new(ChatRole.System, KnowledgeQaPrompts.NavigatorSystemPrompt),
                    new(ChatRole.User, attempt == 0 || lastFormatError is null
                        ? prompt
                        : prompt + $"\n上一次输出无效：{lastFormatError.Message}。请重新输出严格 JSON。"),
                };
                var response = await _chatClient.GetResponseAsync(messages, null, ct).ConfigureAwait(false);
                var text = response.Text ?? string.Empty;
                responseChars = text.Length;
                var parsed = ParseResponse(text, frontier);
                stopwatch.Stop();
                _logger?.LogInformation(
                    "树导航请求完成：文档 {DocId} 深度 {Depth} frontier {FrontierCount} 耗时 {ElapsedMs} ms，响应 {ResponseChars} 字符，失败={Failed} 重试={IsRetry}",
                    doc.DocId, depth, frontier.Count, stopwatch.ElapsedMilliseconds, responseChars, false, isRetry);
                return parsed;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (NavigationFormatException ex)
            {
                stopwatch.Stop();
                lastFormatError = ex;
                _logger?.LogWarning(
                    ex,
                    "树导航输出无法解析：文档 {DocId} 深度 {Depth} frontier {FrontierCount} 耗时 {ElapsedMs} ms，响应 {ResponseChars} 字符，失败={Failed} 重试={IsRetry}（第 {Attempt} 次）",
                    doc.DocId, depth, frontier.Count, stopwatch.ElapsedMilliseconds, responseChars, true, isRetry, attempt + 1);
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                lastRequestError = ex;
                _logger?.LogWarning(
                    ex,
                    "树导航调用失败：文档 {DocId} 深度 {Depth} frontier {FrontierCount} 耗时 {ElapsedMs} ms，响应 {ResponseChars} 字符，失败={Failed} 重试={IsRetry}（第 {Attempt} 次）",
                    doc.DocId, depth, frontier.Count, stopwatch.ElapsedMilliseconds, responseChars, true, isRetry, attempt + 1);
            }
        }

        if (lastFormatError is not null)
        {
            throw lastFormatError;
        }

        throw new KnowledgeQaRetrievalException($"知识库检索失败：{lastRequestError?.Message}", lastRequestError);
    }

    private static string BuildPrompt(
        string query,
        IReadOnlyList<TreeNode> frontier,
        KnowledgeQaDocumentInfo doc,
        Func<TreeNode, int> getCharCount)
    {
        var candidates = frontier.Select(node => new
        {
            nodeId = node.NodeId,
            title = node.Title,
            sectionPath = node.SectionPath,
            summary = node.Summary,
            locatorKind = doc.LocatorKind,
            locatorStart = node.Locator.Start,
            locatorEnd = node.Locator.End,
            charCount = getCharCount(node),
            isLeaf = node.Children.Count == 0,
        });

        var builder = new StringBuilder();
        builder.AppendLine("请根据问题选择最相关的章节节点。");
        builder.AppendLine("只输出严格 JSON，结构如下：");
        builder.AppendLine("""{"drillDown":["nodeId"],"answerNodes":["nodeId"],"reason":"选择理由"}""");
        builder.AppendLine("规则：");
        builder.AppendLine("1. 只能从下面给出的候选节点中选择 nodeId；不要编造 nodeId。");
        builder.AppendLine($"2. answerNodes 通常选择 isLeaf=true 的叶子节点；如果问题询问完整流程、整体步骤或要求覆盖全部内容，且某个内部节点的 charCount 不超过 {KnowledgeQaConstants.MaxEvidenceChars}，应优先把该内部节点直接放入 answerNodes（将注入该节点的完整父块），避免拆成大量零碎叶子后被截断。");
        builder.AppendLine("3. 信息足够时把所需节点放入 answerNodes 并让 drillDown 为空；需要继续查看子章节时把内部节点放入 drillDown。对于流程/步骤类问题，应确保选中的节点覆盖从开始到结束的完整步骤，不要只选其中一小段。");
        builder.AppendLine("4. 若一个问题需要多个章节/叶子节点才能回答完整，请把所有必需节点都列入 answerNodes，而不是只列最靠前的少数节点。");
        builder.AppendLine($"文档：《{doc.Title}》 {(string.IsNullOrWhiteSpace(doc.Version) ? string.Empty : "v" + doc.Version)}");
        builder.AppendLine($"问题：{query}");
        builder.AppendLine("候选节点：");
        builder.AppendLine(JsonSerializer.Serialize(candidates, new JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }));
        return builder.ToString();
    }

    private static NavigationResponse ParseResponse(string rawJson, IReadOnlyList<TreeNode> frontier)
    {
        var text = rawJson.Trim();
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
            throw new NavigationFormatException("模型未返回 JSON 对象。");
        }

        NavigationDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<NavigationDto>(text[start..(end + 1)], JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new NavigationFormatException($"模型返回的 JSON 无法解析：{ex.Message}", ex);
        }

        if (dto is null || (dto.DrillDown is null && dto.AnswerNodes is null))
        {
            throw new NavigationFormatException("模型返回的 JSON 缺少 drillDown/answerNodes。");
        }

        var validIds = frontier.Select(node => node.NodeId).ToHashSet(StringComparer.Ordinal);
        List<string> Filter(IEnumerable<string>? ids) =>
            (ids ?? Array.Empty<string>())
                .Where(id => !string.IsNullOrWhiteSpace(id) && validIds.Contains(id))
                .Distinct(StringComparer.Ordinal)
                .ToList();

        return new NavigationResponse(Filter(dto.DrillDown), Filter(dto.AnswerNodes), dto.Reason?.Trim());
    }

    private sealed record NavigationResponse(List<string> DrillDown, List<string> AnswerNodes, string? Reason);

    private sealed class NavigationDto
    {
        public List<string>? DrillDown { get; set; }
        public List<string>? AnswerNodes { get; set; }
        public string? Reason { get; set; }
    }
}
