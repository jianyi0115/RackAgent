using System.Diagnostics;
using System.Runtime.ExceptionServices;
using RackAgent.KnowledgeQa.Storage;

namespace RackAgent.KnowledgeQa.Retrieval;

public interface IKnowledgeQaRetriever
{
    Task<KnowledgeQaRetrieval> RetrieveAsync(string query, CancellationToken ct = default);

    Task<KnowledgeQaRetrieval> RetrieveAsync(KnowledgeQaRetrievalRequest request, CancellationToken ct = default) =>
        RetrieveAsync(request.Query, ct);
}

public sealed class KnowledgeQaRetriever : IKnowledgeQaRetriever
{
    public const int DefaultNavigationConcurrency = 3;

    private readonly KnowledgeQaEngine _engine;
    private readonly ILogger? _logger;

    public KnowledgeQaRetriever(KnowledgeQaEngine engine)
    {
        _engine = engine;
        _logger = engine.Logger;
    }

    public Task<KnowledgeQaRetrieval> RetrieveAsync(string query, CancellationToken ct = default) =>
        RetrieveAsync(new KnowledgeQaRetrievalRequest(query), ct);

    public async Task<KnowledgeQaRetrieval> RetrieveAsync(KnowledgeQaRetrievalRequest request, CancellationToken ct = default)
    {
        var totalStopwatch = Stopwatch.StartNew();
        var query = request.Query;
        var options = _engine.Options.Clone();
        var chatClient = _engine.NavigationChatClient ?? _engine.ChatClient
            ?? throw new KnowledgeQaRetrievalException("知识库检索失败：尚未配置默认模型，请先在设置中选择。");
        var moduleFilter = !string.IsNullOrWhiteSpace(options.ModuleFilter)
            ? options.ModuleFilter.Trim()
            : string.IsNullOrWhiteSpace(request.ModuleFilter) ? null : request.ModuleFilter.Trim();
        var storageType = (options.StorageType ?? string.Empty).Trim().ToLowerInvariant();
        var topK = Math.Clamp(request.TopK ?? options.TopKChapters, 1, 5);
        var docIdFilter = request.DocIds is { Count: > 0 }
            ? new HashSet<string>(request.DocIds.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()), StringComparer.OrdinalIgnoreCase)
            : null;
        var excludeNodeKeys = request.ExcludeNodeKeys is { Count: > 0 }
            ? new HashSet<string>(request.ExcludeNodeKeys, StringComparer.Ordinal)
            : null;

        var catalog = _engine.CatalogStore.Read();
        var allowed = catalog.Documents
            .Where(doc => string.Equals(doc.Status, KnowledgeQaConstants.StatusReady, StringComparison.OrdinalIgnoreCase) &&
                          doc.IsActive &&
                          doc.IsEnabled)
            .Where(doc => docIdFilter is null || docIdFilter.Contains(doc.DocId))
            .Where(doc => moduleFilter is null ||
                          string.Equals((doc.ModuleName ?? string.Empty).Trim(), moduleFilter, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (allowed.Count == 0)
        {
            totalStopwatch.Stop();
            _logger?.LogInformation(
                "知识库检索完成：耗时 {ElapsedMs} ms，候选文档 0，最终来源 0",
                totalStopwatch.ElapsedMilliseconds);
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
                totalStopwatch.Stop();
                _logger?.LogInformation(
                    "知识库检索完成：耗时 {ElapsedMs} ms，候选文档 0，最终来源 0",
                    totalStopwatch.ElapsedMilliseconds);
                return new KnowledgeQaRetrieval(Array.Empty<QaSource>());
            }
        }
        else
        {
            // 非 BM25 模式没有文档级排序，不能按 catalog 导入顺序把第一份文档当作最优证据；
            // 按查询词元对文档标题/模块/类型/摘要做确定性词面排序，避免弱相关文档先占满 TopK 与证据预算。
            var queryTokens = _engine.Tokenizer.TokenizeQuery(query)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            int ScoreText(string? text)
            {
                if (string.IsNullOrWhiteSpace(text) || queryTokens.Count == 0)
                {
                    return 0;
                }

                var tokens = new HashSet<string>(_engine.Tokenizer.TokenizeForIndex(text), StringComparer.Ordinal);
                return queryTokens.Count(tokens.Contains);
            }

            candidates = allowed
                .Select((doc, index) => (doc, index, score:
                    ScoreText(doc.Title) * 4 +
                    ScoreText(doc.ModuleName) * 2 +
                    ScoreText(doc.DocType) +
                    ScoreText(doc.Summary)))
                .OrderByDescending(item => item.score)
                .ThenBy(item => item.index)
                .Select(item => item.doc)
                .ToList();

            if (candidates.Count > 1)
            {
                _logger?.LogInformation(
                    "非 BM25 模式按词面相关度排列候选文档：{Order}",
                    string.Join(", ", candidates.Select(doc => doc.Title)));
            }

            if (candidates.Count > 10)
            {
                _logger?.LogWarning(
                    "知识库活跃文档数为 {Count}，非 BM25 模式下全部进入树导航；建议启用 sqlite_bm25 收敛候选。",
                    candidates.Count);
            }
        }

        // 同一次检索内共享缓存仓储：并行导航和最终父块读取复用同一份树/父块数据。
        var repository = new CachingKnowledgeQaRepository(_engine.CreateReadRepository(), _logger);
        var navigator = new TreeNavigator(chatClient, repository, _engine.Tokenizer, _logger);
        var outcomes = await NavigateCandidatesAsync(candidates, query, options, topK, repository, navigator, ct)
            .ConfigureAwait(false);

        var candidatesSources = new List<QaSource>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var degraded = false;

        foreach (var outcome in outcomes)
        {
            if (outcome is null)
            {
                continue;
            }

            var doc = outcome.Document;
            var navigation = outcome.Navigation;
            degraded |= navigation.Degraded;
            foreach (var hit in navigation.Hits)
            {
                var key = doc.DocId + "\u001f" + hit.NodeId;
                if (excludeNodeKeys is not null && excludeNodeKeys.Contains(key))
                {
                    continue;
                }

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
            if (sources.Count >= topK)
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

        totalStopwatch.Stop();
        _logger?.LogInformation(
            "知识库检索完成：耗时 {ElapsedMs} ms，候选文档 {CandidateCount}，最终来源 {SourceCount}，降级={Degraded}",
            totalStopwatch.ElapsedMilliseconds, candidates.Count, sources.Count, degraded);
        return new KnowledgeQaRetrieval(sources, degraded);
    }

    private async Task<DocumentNavigation?[]> NavigateCandidatesAsync(
        List<KnowledgeQaDocumentInfo> candidates,
        string query,
        KnowledgeQaEngineOptions options,
        int topK,
        IKnowledgeQaRepository repository,
        TreeNavigator navigator,
        CancellationToken ct)
    {
        var concurrency = Math.Max(1, DefaultNavigationConcurrency);
        using var gate = new SemaphoreSlim(concurrency, concurrency);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var linkedCt = linkedCts.Token;
        var outcomes = new DocumentNavigation?[candidates.Count];
        var errorLock = new object();
        Exception? firstError = null;

        async Task RunAsync(int index, KnowledgeQaDocumentInfo doc)
        {
            try
            {
                await gate.WaitAsync(linkedCt).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                linkedCt.ThrowIfCancellationRequested();
                var stopwatch = Stopwatch.StartNew();
                TreeDocument? tree;
                try
                {
                    tree = repository.GetTree(doc.DocId);
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "读取树索引失败，跳过文档：{DocId}", doc.DocId);
                    return;
                }

                if (tree is null || tree.Roots.Count == 0)
                {
                    _logger?.LogError("文档缺少树索引：{DocId}", doc.DocId);
                    return;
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
                        topK,
                        linkedCt).ConfigureAwait(false);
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

                stopwatch.Stop();
                outcomes[index] = new DocumentNavigation(doc, navigation);
                _logger?.LogInformation(
                    "文档导航完成：文档 {DocId} 耗时 {ElapsedMs} ms，命中 {HitCount}，降级={Degraded}",
                    doc.DocId, stopwatch.ElapsedMilliseconds, navigation.Hits.Count, navigation.Degraded);
            }
            catch (OperationCanceledException) when (linkedCt.IsCancellationRequested)
            {
                // 外部取消或其它文档失败触发取消：由调用方统一抛出取消/首个错误。
            }
            catch (Exception ex)
            {
                lock (errorLock)
                {
                    firstError ??= ex;
                }

                linkedCts.Cancel();
            }
            finally
            {
                gate.Release();
            }
        }

        var tasks = new Task[candidates.Count];
        for (var i = 0; i < candidates.Count; i++)
        {
            var index = i;
            var doc = candidates[i];
            tasks[i] = RunAsync(index, doc);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (firstError is not null)
        {
            if (firstError is KnowledgeQaRetrievalException or OperationCanceledException)
            {
                ExceptionDispatchInfo.Capture(firstError).Throw();
            }

            throw new KnowledgeQaRetrievalException($"知识库检索失败：{firstError.Message}", firstError);
        }

        return outcomes;
    }

    private sealed record DocumentNavigation(KnowledgeQaDocumentInfo Document, NavigationResult Navigation);
}
