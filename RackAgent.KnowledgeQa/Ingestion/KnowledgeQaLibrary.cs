using RackAgent.KnowledgeQa.Storage;

namespace RackAgent.KnowledgeQa.Ingestion;

public sealed class KnowledgeQaLibrary : IKnowledgeQaLibrary
{
    private readonly KnowledgeQaEngine _engine;
    private readonly ILogger? _logger;

    public KnowledgeQaLibrary(KnowledgeQaEngine engine)
    {
        _engine = engine;
        _logger = engine.Logger;
    }

    public IReadOnlyList<KnowledgeQaDocumentInfo> List()
    {
        return _engine.CatalogStore.Read().Documents
            .OrderByDescending(doc => doc.IsActive)
            .ThenByDescending(doc => doc.IndexedAt ?? doc.CreatedAt)
            .ToList();
    }

    public async Task DeleteAsync(string docId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(docId))
        {
            return;
        }

        await _engine.WriteLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var catalog = _engine.CatalogStore.Read();
            var info = catalog.Documents.FirstOrDefault(doc => string.Equals(doc.DocId, docId, StringComparison.Ordinal));
            if (info is null)
            {
                return;
            }

            var pipeline = _engine.CreatePipeline();
            await pipeline.DeleteAsync(docId, ct).ConfigureAwait(false);
            TryDeleteDirectory(KnowledgeQaPaths.ImagesDirectory(docId));
            TryDeleteDirectory(KnowledgeQaPaths.SourcesDirectory(docId));

            catalog.Documents.RemoveAll(doc => string.Equals(doc.DocId, docId, StringComparison.Ordinal));
            await _engine.CatalogStore.WriteAsync(catalog, ct).ConfigureAwait(false);
        }
        finally
        {
            _engine.WriteLock.Release();
        }
    }

    public async Task SetEnabledAsync(string docId, bool enabled, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(docId))
        {
            return;
        }

        await _engine.WriteLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var catalog = _engine.CatalogStore.Read();
            var info = catalog.Documents.FirstOrDefault(doc => string.Equals(doc.DocId, docId, StringComparison.Ordinal));
            if (info is null || info.IsEnabled == enabled)
            {
                return;
            }

            info.IsEnabled = enabled;
            await _engine.CatalogStore.WriteAsync(catalog, ct).ConfigureAwait(false);

            // 同步写入 JSON 基础层的 doc.json，catalog 损坏重建时仍保留禁用状态
            try
            {
                var metadataPath = Path.Combine(KnowledgeQaPaths.JsonDocumentDirectory(docId), "doc.json");
                var metadata = KnowledgeQaJson.Read<DocumentMetadata>(metadataPath);
                if (metadata is not null)
                {
                    metadata.IsEnabled = enabled;
                    await KnowledgeQaJson.WriteAsync(metadataPath, metadata, ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.LogWarning(ex, "同步启用状态到 doc.json 失败：{DocId}", docId);
            }
        }
        finally
        {
            _engine.WriteLock.Release();
        }
    }

    public Task ReindexAsync(CancellationToken ct = default) =>
        ReindexAsync(progress: null, ct);

    public async Task ReindexAsync(IProgress<KnowledgeQaIngestProgress>? progress, CancellationToken ct = default)
    {
        await _engine.WriteLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var catalog = _engine.CatalogStore.Read();
            var readyDocs = catalog.Documents
                .Where(doc => string.Equals(doc.Status, KnowledgeQaConstants.StatusReady, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var bundles = _engine.JsonRepository.LoadAllBundles(readyDocs);
            if (bundles.Count != readyDocs.Count)
            {
                _logger?.LogWarning(
                    "有 {Missing} 份 ready 文档缺少完整 JSON 基础层，重建索引时已跳过",
                    readyDocs.Count - bundles.Count);
            }

            var reindex = _engine.CreateReindexService();
            await reindex.RebuildAsync(_engine.Options.StorageType, bundles, progress, ct).ConfigureAwait(false);
        }
        finally
        {
            _engine.WriteLock.Release();
        }
    }

    /// <summary>启动时：清理残留 staging、恢复/判定中断的 indexing 文档、校验并重建启用的派生层。</summary>
    public async Task<KnowledgeQaIndexState> InitializeAsync(
        IProgress<KnowledgeQaIngestProgress>? progress = null,
        CancellationToken ct = default)
    {
        await _engine.WriteLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            CleanupStaging();
            var catalog = _engine.CatalogStore.Read();
            var changed = false;
            foreach (var doc in catalog.Documents.Where(doc =>
                         string.Equals(doc.Status, KnowledgeQaConstants.StatusIndexing, StringComparison.OrdinalIgnoreCase)))
            {
                var bundle = _engine.JsonRepository.LoadBundle(doc);
                if (bundle is not null)
                {
                    doc.Status = KnowledgeQaConstants.StatusReady;
                    doc.Error = null;
                    doc.IsActive = true;
                    doc.IndexedAt = DateTimeOffset.UtcNow;
                    foreach (var other in catalog.Documents)
                    {
                        if (!ReferenceEquals(other, doc) &&
                            string.Equals(other.DocKey, doc.DocKey, StringComparison.OrdinalIgnoreCase))
                        {
                            other.IsActive = false;
                        }
                    }
                }
                else
                {
                    doc.Status = KnowledgeQaConstants.StatusFailed;
                    doc.Error = "导入被中断，JSON 基础层不完整，请重新导入。";
                    doc.IsActive = false;
                }

                changed = true;
            }

            if (changed)
            {
                await _engine.CatalogStore.WriteAsync(catalog, ct).ConfigureAwait(false);
            }

            var reindex = _engine.CreateReindexService();
            return await reindex.SynchronizeAsync(
                _engine.Options.StorageType,
                catalog.Documents,
                _engine.JsonRepository,
                progress,
                ct).ConfigureAwait(false);
        }
        finally
        {
            _engine.WriteLock.Release();
        }
    }

    private void CleanupStaging()
    {
        try
        {
            var stagingRoot = KnowledgeQaPaths.StagingRoot;
            if (Directory.Exists(stagingRoot))
            {
                Directory.Delete(stagingRoot, recursive: true);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "清理 staging 目录失败");
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }
}
