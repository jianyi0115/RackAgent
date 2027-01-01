using RackAgent.KnowledgeQa.Storage;

namespace RackAgent.KnowledgeQa.Retrieval;

public interface IKnowledgeQaRetriever
{
    Task<KnowledgeQaRetrieval> RetrieveAsync(string query, CancellationToken ct = default);
}

public sealed class KnowledgeQaRetriever : IKnowledgeQaRetriever
{
    private readonly KnowledgeQaEngine _engine;
    private readonly ILogger? _logger;

    public KnowledgeQaRetriever(KnowledgeQaEngine engine)
    {
        _engine = engine;
        _logger = engine.Logger;
    }

    public async Task<KnowledgeQaRetrieval> RetrieveAsync(string query, CancellationToken ct = default)
    {
        var options = _engine.Options.Clone();
        var chatClient = _engine.ChatClient
            ?? throw new KnowledgeQaRetrievalException("知识库检索失败：尚未配置默认模型，请先在设置中选择。");
        var moduleFilter = string.IsNullOrWhiteSpace(options.ModuleFilter) ? null : options.ModuleFilter.Trim();
        var storageType = (options.StorageType ?? string.Empty).Trim().ToLowerInvariant();

        var catalog = _engine.CatalogStore.Read();
        var allowed = catalog.Documents
            .Where(doc => string.Equals(doc.Status, KnowledgeQaConstants.StatusReady, StringComparison.OrdinalIgnoreCase) &&
                          doc.IsActive &&
                          doc.IsEnabled)
            .Where(doc => moduleFilter is null ||
                          string.Equals((doc.ModuleName ?? string.Empty).Trim(), moduleFilter, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (allowed.Count == 0)
        {
            return new KnowledgeQaRetrieval(Array.Empty<QaSource>());
        }

        List<KnowledgeQaDocumentInfo> candidates;
        if (storageType == "sqlite_bm25")
        {
            var bm25 = _engine.CreateBm25();
            IReadOnlyList<string> ids;
            try
            {
                ids = bm25.SearchDocumentIds(
                    query,
                    options.MaxCandidateDocs,
                    moduleFilter,
                    allowed.Select(doc => doc.DocId).ToList());
            }
            catch (Exception ex)
            {
                throw new KnowledgeQaRetrievalException($"知识库检索失败：{ex.Message}", ex);
            }

            var allowedById = allowed.ToDictionary(doc => doc.DocId, StringComparer.Ordinal);
            candidates = new List<KnowledgeQaDocumentInfo>();
            foreach (var id in ids)
            {
                if (allowedById.TryGetValue(id, out var doc))
                {
                    candidates.Add(doc);
                }
            }

            if (candidates.Count == 0)
            {
                return new KnowledgeQaRetrieval(Array.Empty<QaSource>());
            }
        }
        else
        {
            candidates = allowed.ToList();
            if (candidates.Count > 10)
            {
                _logger?.LogWarning(
                    "知识库活跃文档数为 {Count}，非 BM25 模式下全部进入树导航；建议启用 sqlite_bm25 收敛候选。",
                    candidates.Count);
            }
        }

        var repository = _engine.CreateReadRepository();
        var navigator = new TreeNavigator(chatClient, repository, _engine.Tokenizer, _logger);
        var candidatesSources = new List<QaSource>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var degraded = false;

        foreach (var doc in candidates)
        {
            ct.ThrowIfCancellationRequested();
            TreeDocument? tree;
            try
            {
                tree = repository.GetTree(doc.DocId);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "读取树索引失败，跳过文档：{DocId}", doc.DocId);
                continue;
            }

            if (tree is null || tree.Roots.Count == 0)
            {
                _logger?.LogError("文档缺少树索引：{DocId}", doc.DocId);
                continue;
            }

            NavigationResult navigation;
            try
            {
                navigation = await navigator.NavigateAsync(
                    query,
                    doc,
                    tree,
                    options.MaxNavigationDepth,
                    options.MaxNodesPerLevel,
                    options.TopKChapters,
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (KnowledgeQaRetrievalException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new KnowledgeQaRetrievalException($"知识库检索失败：{ex.Message}", ex);
            }

            degraded |= navigation.Degraded;
            foreach (var hit in navigation.Hits)
            {
                var key = doc.DocId + "\u001f" + hit.NodeId;
                if (!seen.Add(key))
                {
                    continue;
                }

                Chunk? chunk;
                try
                {
                    chunk = repository.GetParentChunk(doc.DocId, hit.NodeId);
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "读取父块失败：{DocId}/{NodeId}", doc.DocId, hit.NodeId);
                    continue;
                }

                if (chunk is null || string.IsNullOrWhiteSpace(chunk.Text))
                {
                    _logger?.LogError("父块缺失或为空（索引不一致）：{DocId}/{NodeId}", doc.DocId, hit.NodeId);
                    continue;
                }

                candidatesSources.Add(new QaSource(
                    Rank: 0,
                    DocId: doc.DocId,
                    NodeId: hit.NodeId,
                    DocTitle: doc.Title,
                    DocVersion: doc.Version,
                    ModuleName: doc.ModuleName,
                    SectionPath: string.IsNullOrWhiteSpace(chunk.SectionPath) ? doc.Title : chunk.SectionPath,
                    LocatorKind: doc.LocatorKind,
                    LocatorStart: chunk.LocatorStart,
                    LocatorEnd: chunk.LocatorEnd,
                    Text: chunk.Text,
                    ImageIds: chunk.ImageIds.ToList(),
                    Reason: hit.Reason));
            }
        }

        var sources = new List<QaSource>();
        var totalChars = 0;
        foreach (var candidate in candidatesSources)
        {
            if (sources.Count >= options.TopKChapters)
            {
                break;
            }

            if (candidate.Text.Length > KnowledgeQaConstants.MaxEvidenceChars)
            {
                _logger?.LogError(
                    "父块超过单次证据字符预算，跳过：{DocId}/{NodeId}（{Length} 字符）",
                    candidate.DocId, candidate.NodeId, candidate.Text.Length);
                continue;
            }

            if (sources.Count > 0 && totalChars + candidate.Text.Length > KnowledgeQaConstants.MaxEvidenceChars)
            {
                continue;
            }

            sources.Add(candidate with { Rank = sources.Count + 1 });
            totalChars += candidate.Text.Length;
        }

        if (sources.Count == 0 && candidatesSources.Count > 0)
        {
            _logger?.LogError("没有任何完整父块可注入，本轮按无命中处理。");
        }

        return new KnowledgeQaRetrieval(sources, degraded);
    }
}
