using System.Collections.Concurrent;
using RackAgent.KnowledgeQa.Storage;

namespace RackAgent.KnowledgeQa.Retrieval;

/// <summary>
/// 单次检索内共享的只读仓储缓存：树索引、父块、图片和文档列表只读取底层一次。
/// 线程安全，支持并行导航；null 结果同样被缓存（异常不会缓存，便于后续重试）。
/// </summary>
public sealed class CachingKnowledgeQaRepository : IKnowledgeQaRepository
{
    private readonly IKnowledgeQaRepository _inner;
    private readonly ILogger? _logger;
    private readonly ConcurrentDictionary<string, Lazy<TreeDocument?>> _trees =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string DocId, string NodeId), Lazy<Chunk?>> _parentChunks =
        new();
    private readonly ConcurrentDictionary<string, Lazy<ImagesDocument?>> _images =
        new(StringComparer.Ordinal);
    private readonly Lazy<IReadOnlyList<KnowledgeQaDocumentInfo>> _documents;

    public CachingKnowledgeQaRepository(IKnowledgeQaRepository inner, ILogger? logger = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _logger = logger;
        _documents = new Lazy<IReadOnlyList<KnowledgeQaDocumentInfo>>(
            _inner.ListDocuments,
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public TreeDocument? GetTree(string docId)
    {
        var lazy = _trees.GetOrAdd(
            docId,
            key => new Lazy<TreeDocument?>(
                () => _inner.GetTree(key),
                LazyThreadSafetyMode.ExecutionAndPublication));
        return GetValueOrEvict(_trees, docId, lazy);
    }

    public Chunk? GetParentChunk(string docId, string nodeId)
    {
        var key = (docId, nodeId);
        var lazy = _parentChunks.GetOrAdd(
            key,
            k => new Lazy<Chunk?>(
                () => _inner.GetParentChunk(k.DocId, k.NodeId),
                LazyThreadSafetyMode.ExecutionAndPublication));
        return GetValueOrEvict(_parentChunks, key, lazy);
    }

    public ImagesDocument? GetImages(string docId)
    {
        var lazy = _images.GetOrAdd(
            docId,
            key => new Lazy<ImagesDocument?>(
                () => _inner.GetImages(key),
                LazyThreadSafetyMode.ExecutionAndPublication));
        return GetValueOrEvict(_images, docId, lazy);
    }

    public IReadOnlyList<KnowledgeQaDocumentInfo> ListDocuments()
    {
        try
        {
            return _documents.Value;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "读取文档列表失败");
            throw;
        }
    }

    private T GetValueOrEvict<TKey, T>(ConcurrentDictionary<TKey, Lazy<T>> cache, TKey key, Lazy<T> lazy)
        where TKey : notnull
    {
        try
        {
            return lazy.Value;
        }
        catch
        {
            // 失败不缓存，避免同一次检索内后续命中缓存异常。
            if (cache.TryGetValue(key, out var existing) && ReferenceEquals(existing, lazy))
            {
                cache.TryRemove(key, out _);
            }

            throw;
        }
    }
}
