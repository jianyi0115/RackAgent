using Microsoft.Data.Sqlite;

namespace RackAgent.KnowledgeQa.Storage;

public sealed class StoragePipeline
{
    private readonly IReadOnlyList<IStorageLayer> _layers;

    public StoragePipeline(IReadOnlyList<IStorageLayer> layers)
    {
        _layers = layers;
    }

    public IReadOnlyList<IStorageLayer> Layers => _layers;

    public async Task WriteAsync(DocumentBundle bundle, CancellationToken ct = default)
    {
        foreach (var layer in _layers)
        {
            ct.ThrowIfCancellationRequested();
            await layer.WriteAsync(bundle, ct).ConfigureAwait(false);
        }
    }

    public async Task DeleteAsync(string docId, CancellationToken ct = default)
    {
        // 逆序：先删派生层（BM25/SQLite），失败时 JSON 事实来源仍在，可重试
        for (var i = _layers.Count - 1; i >= 0; i--)
        {
            ct.ThrowIfCancellationRequested();
            await _layers[i].DeleteAsync(docId, ct).ConfigureAwait(false);
        }
    }

    public async Task RebuildAsync(IEnumerable<DocumentBundle> bundles, CancellationToken ct = default)
    {
        var list = bundles.ToList();
        foreach (var layer in _layers)
        {
            ct.ThrowIfCancellationRequested();
            await layer.RebuildAsync(list, ct).ConfigureAwait(false);
        }
    }
}

public static class StoragePipelineFactory
{
    public static StoragePipeline Create(
        string storageType,
        IKnowledgeQaTokenizer? tokenizer = null,
        string? databasePath = null,
        Func<SqliteConnection, bool>? fts5Probe = null,
        ILogger? logger = null)
    {
        var normalized = (storageType ?? string.Empty).Trim().ToLowerInvariant();
        var layers = new List<IStorageLayer> { new FileJsonStorageLayer() };
        switch (normalized)
        {
            case "json":
                break;
            case "sqlite":
                layers.Add(new SqliteStorageLayer(databasePath, logger));
                break;
            case "sqlite_bm25":
                layers.Add(new SqliteStorageLayer(databasePath, logger));
                layers.Add(new SqliteBm25StorageLayer(tokenizer, databasePath, logger, fts5Probe));
                break;
            default:
                throw new KnowledgeQaStorageException(
                    "知识库存储类型非法：只允许 json、sqlite 或 sqlite_bm25。");
        }

        return new StoragePipeline(layers);
    }
}
