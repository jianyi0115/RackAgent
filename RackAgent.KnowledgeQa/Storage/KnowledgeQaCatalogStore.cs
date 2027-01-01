namespace RackAgent.KnowledgeQa.Storage;

/// <summary>catalog.json 的读写与损坏重建。</summary>
public sealed class KnowledgeQaCatalogStore
{
    private readonly ILogger? _logger;

    public KnowledgeQaCatalogStore(ILogger? logger = null)
    {
        _logger = logger;
    }

    public string CatalogFile => KnowledgeQaPaths.CatalogFile;

    public CatalogDocument Read()
    {
        try
        {
            if (File.Exists(CatalogFile))
            {
                var catalog = KnowledgeQaJson.Read<CatalogDocument>(CatalogFile);
                if (catalog is not null)
                {
                    catalog.Documents ??= new List<KnowledgeQaDocumentInfo>();
                    return catalog;
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "catalog.json 损坏，尝试从 JSON 基础层重建");
        }

        var rebuilt = RebuildFromJsonStorage();
        if (rebuilt.Documents.Count > 0 || File.Exists(CatalogFile))
        {
            try
            {
                Write(rebuilt);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "写回重建后的 catalog.json 失败");
            }
        }

        return rebuilt;
    }

    public void Write(CatalogDocument catalog)
    {
        catalog.SchemaVersion = KnowledgeQaConstants.SchemaVersion;
        KnowledgeQaJson.Write(CatalogFile, catalog);
    }

    public async Task WriteAsync(CatalogDocument catalog, CancellationToken ct = default)
    {
        catalog.SchemaVersion = KnowledgeQaConstants.SchemaVersion;
        await KnowledgeQaJson.WriteAsync(CatalogFile, catalog, ct).ConfigureAwait(false);
    }

    public CatalogDocument RebuildFromJsonStorage()
    {
        var repository = new JsonKnowledgeQaRepository();
        var docs = repository.ListDocuments()
            .OrderByDescending(doc => doc.IndexedAt ?? doc.CreatedAt)
            .ToList();

        // 同一 docKey 只保留最新版本为活动版本
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in docs)
        {
            if (seenKeys.Add(doc.DocKey))
            {
                doc.IsActive = true;
            }
            else
            {
                doc.IsActive = false;
            }
        }

        return new CatalogDocument
        {
            SchemaVersion = KnowledgeQaConstants.SchemaVersion,
            Documents = docs,
        };
    }
}
