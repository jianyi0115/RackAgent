using Microsoft.Data.Sqlite;

namespace RackAgent.KnowledgeQa.Storage;

public sealed record KnowledgeQaIndexState(bool Valid, string? Reason, bool Rebuilt);

/// <summary>派生索引（SQLite/BM25）的重建、降级与启动校验。</summary>
public sealed class KnowledgeQaReindexService
{
    private readonly IKnowledgeQaTokenizer _tokenizer;
    private readonly ILogger? _logger;
    private readonly string? _databasePath;
    private readonly Func<SqliteConnection, bool>? _fts5Probe;

    public KnowledgeQaReindexService(
        IKnowledgeQaTokenizer? tokenizer = null,
        ILogger? logger = null,
        string? databasePath = null,
        Func<SqliteConnection, bool>? fts5Probe = null)
    {
        _tokenizer = tokenizer ?? new KnowledgeQaTokenizer();
        _logger = logger;
        _databasePath = databasePath;
        _fts5Probe = fts5Probe;
    }

    public string DatabasePath => _databasePath ?? KnowledgeQaPaths.DatabaseFile;

    private SqliteStorageLayer Sqlite => new(_databasePath, _logger);

    private SqliteBm25StorageLayer Bm25 => new(_tokenizer, _databasePath, _logger, _fts5Probe);

    public async Task RebuildAsync(
        string storageType,
        IReadOnlyList<DocumentBundle> bundles,
        IProgress<KnowledgeQaIngestProgress>? progress = null,
        CancellationToken ct = default)
    {
        var normalized = (storageType ?? string.Empty).Trim().ToLowerInvariant();
        // 禁用的文档不参与派生索引重建
        bundles = bundles.Where(bundle => bundle.Info.IsEnabled).ToList();
        switch (normalized)
        {
            case "json":
                progress?.Report(new KnowledgeQaIngestProgress(IngestStage.Writing, 10, "正在清理 SQLite/BM25 派生索引文件…"));
                DeleteDatabaseFiles();
                progress?.Report(new KnowledgeQaIngestProgress(IngestStage.Ready, 100, "JSON 模式无需派生索引，已清理 SQLite/BM25 派生文件。"));
                return;
            case "sqlite":
                progress?.Report(new KnowledgeQaIngestProgress(IngestStage.Writing, 10, "正在重建 SQLite 索引…"));
                Sqlite.EnsureSchema();
                await SqliteBm25StorageLayer.DropFtsAsync(_databasePath, ct).ConfigureAwait(false);
                await Sqlite.RebuildAsync(bundles, ct).ConfigureAwait(false);
                progress?.Report(new KnowledgeQaIngestProgress(IngestStage.Ready, 100, "SQLite 索引重建完成。"));
                return;
            case "sqlite_bm25":
                progress?.Report(new KnowledgeQaIngestProgress(IngestStage.Writing, 10, "正在检查 FTS5 并重建索引…"));
                var bm25 = Bm25;
                bm25.EnsureAvailable();
                Sqlite.EnsureSchema();
                await Sqlite.RebuildAsync(bundles, ct).ConfigureAwait(false);
                progress?.Report(new KnowledgeQaIngestProgress(IngestStage.Writing, 70, "正在重建 BM25 索引…"));
                await bm25.RebuildAsync(bundles, ct).ConfigureAwait(false);
                progress?.Report(new KnowledgeQaIngestProgress(IngestStage.Ready, 100, "SQLite/BM25 索引重建完成。"));
                return;
            default:
                throw new KnowledgeQaStorageException("知识库存储类型非法：只允许 json、sqlite 或 sqlite_bm25。");
        }
    }

    /// <summary>启动或切换 StorageType 时的轻量校验/修复。</summary>
    public async Task<KnowledgeQaIndexState> SynchronizeAsync(
        string storageType,
        IReadOnlyList<KnowledgeQaDocumentInfo> catalogDocuments,
        JsonKnowledgeQaRepository? jsonRepository = null,
        IProgress<KnowledgeQaIngestProgress>? progress = null,
        CancellationToken ct = default)
    {
        var normalized = (storageType ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized == "json")
        {
            DeleteDatabaseFiles();
            return new KnowledgeQaIndexState(true, null, false);
        }

        if (normalized is not ("sqlite" or "sqlite_bm25"))
        {
            throw new KnowledgeQaStorageException("知识库存储类型非法：只允许 json、sqlite 或 sqlite_bm25。");
        }

        jsonRepository ??= new JsonKnowledgeQaRepository();
        var sqlite = Sqlite;

        if (normalized == "sqlite_bm25")
        {
            Bm25.EnsureAvailable();
        }

        sqlite.EnsureSchema();

        var readyDocs = catalogDocuments
            .Where(doc => string.Equals(doc.Status, KnowledgeQaConstants.StatusReady, StringComparison.OrdinalIgnoreCase) &&
                          doc.IsEnabled)
            .ToList();
        var expectedIds = readyDocs.Select(doc => doc.DocId).ToList();
        var validation = await sqlite.ValidateAsync(expectedIds, ct).ConfigureAwait(false);

        var needsRebuild = !validation.IsValid;
        if (normalized == "sqlite")
        {
            if (SqliteBm25StorageLayer.FtsTableExists(_databasePath))
            {
                await SqliteBm25StorageLayer.DropFtsAsync(_databasePath, ct).ConfigureAwait(false);
            }
        }
        else
        {
            var bm25 = Bm25;
            if (!SqliteBm25StorageLayer.FtsTableExists(_databasePath) || bm25.CountFtsRows() != readyDocs.Count)
            {
                needsRebuild = true;
            }
        }

        if (!needsRebuild)
        {
            return new KnowledgeQaIndexState(true, null, false);
        }

        _logger?.LogInformation("知识库派生索引需要重建：{Reason}", validation.Reason ?? "FTS 索引缺失");
        var bundles = jsonRepository.LoadAllBundles(readyDocs);
        if (bundles.Count != readyDocs.Count)
        {
            _logger?.LogWarning(
                "有 {Missing} 份 ready 文档缺少完整的 JSON 基础层，重建将跳过它们",
                readyDocs.Count - bundles.Count);
        }

        await RebuildAsync(normalized, bundles, progress, ct).ConfigureAwait(false);
        return new KnowledgeQaIndexState(false, validation.Reason, true);
    }

    public void DeleteDatabaseFiles()
    {
        foreach (var path in new[] { DatabasePath, DatabasePath + "-wal", DatabasePath + "-shm" })
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex)
            {
                throw new KnowledgeQaStorageException($"删除 SQLite 派生索引失败（{Path.GetFileName(path)}）：{ex.Message}", ex);
            }
        }
    }
}
