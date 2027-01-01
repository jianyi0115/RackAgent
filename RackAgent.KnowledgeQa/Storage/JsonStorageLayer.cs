namespace RackAgent.KnowledgeQa.Storage;

public interface IStorageLayer
{
    string Name { get; }

    Task WriteAsync(DocumentBundle bundle, CancellationToken ct = default);

    Task DeleteAsync(string docId, CancellationToken ct = default);

    Task RebuildAsync(IEnumerable<DocumentBundle> bundles, CancellationToken ct = default);
}

public sealed class KnowledgeQaStorageException : Exception
{
    public KnowledgeQaStorageException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}

/// <summary>层一：JSON 基础层（事实来源）。写 doc/tree/chunks/images 四个 JSON 文件。</summary>
public sealed class FileJsonStorageLayer : IStorageLayer
{
    public string Name => "json";

    public async Task WriteAsync(DocumentBundle bundle, CancellationToken ct = default)
    {
        try
        {
            var directory = KnowledgeQaPaths.JsonDocumentDirectory(bundle.Info.DocId);
            Directory.CreateDirectory(directory);
            var indexedAt = bundle.Info.IndexedAt ?? DateTimeOffset.UtcNow;
            await KnowledgeQaJson.WriteAsync(
                Path.Combine(directory, "doc.json"),
                DocumentMetadata.FromInfo(bundle.Info, indexedAt),
                ct).ConfigureAwait(false);
            await KnowledgeQaJson.WriteAsync(Path.Combine(directory, "tree.json"), bundle.Tree, ct).ConfigureAwait(false);
            await KnowledgeQaJson.WriteAsync(Path.Combine(directory, "chunks.json"), bundle.Chunks, ct).ConfigureAwait(false);
            await KnowledgeQaJson.WriteAsync(Path.Combine(directory, "images.json"), bundle.Images, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new KnowledgeQaStorageException($"写入 JSON 基础层失败：{ex.Message}", ex);
        }
    }

    public Task DeleteAsync(string docId, CancellationToken ct = default)
    {
        var directory = KnowledgeQaPaths.JsonDocumentDirectory(docId);
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }

        return Task.CompletedTask;
    }

    public async Task RebuildAsync(IEnumerable<DocumentBundle> bundles, CancellationToken ct = default)
    {
        foreach (var bundle in bundles)
        {
            ct.ThrowIfCancellationRequested();
            await WriteAsync(bundle, ct).ConfigureAwait(false);
        }
    }
}

public interface IKnowledgeQaRepository
{
    TreeDocument? GetTree(string docId);

    Chunk? GetParentChunk(string docId, string nodeId);

    ImagesDocument? GetImages(string docId);

    IReadOnlyList<KnowledgeQaDocumentInfo> ListDocuments();
}

public sealed class JsonKnowledgeQaRepository : IKnowledgeQaRepository
{
    public TreeDocument? GetTree(string docId) =>
        KnowledgeQaJson.Read<TreeDocument>(Path.Combine(KnowledgeQaPaths.JsonDocumentDirectory(docId), "tree.json"));

    public Chunk? GetParentChunk(string docId, string nodeId)
    {
        var chunks = KnowledgeQaJson.Read<ChunksDocument>(
            Path.Combine(KnowledgeQaPaths.JsonDocumentDirectory(docId), "chunks.json"));
        return chunks?.Chunks.FirstOrDefault(chunk =>
            string.Equals(chunk.NodeId, nodeId, StringComparison.Ordinal) &&
            string.Equals(chunk.ChunkKind, "parent", StringComparison.OrdinalIgnoreCase));
    }

    public ImagesDocument? GetImages(string docId) =>
        KnowledgeQaJson.Read<ImagesDocument>(Path.Combine(KnowledgeQaPaths.JsonDocumentDirectory(docId), "images.json"));

    public IReadOnlyList<KnowledgeQaDocumentInfo> ListDocuments()
    {
        var result = new List<KnowledgeQaDocumentInfo>();
        var root = KnowledgeQaPaths.JsonStorageRoot;
        if (!Directory.Exists(root))
        {
            return result;
        }

        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            var doc = KnowledgeQaJson.Read<DocumentMetadata>(Path.Combine(directory, "doc.json"));
            if (doc is null)
            {
                continue;
            }

            result.Add(new KnowledgeQaDocumentInfo
            {
                DocId = doc.DocId,
                DocKey = doc.DocKey,
                Title = doc.Title,
                ModuleName = doc.ModuleName,
                DocType = doc.DocType,
                Version = doc.Version,
                Summary = doc.Summary,
                SourceFile = doc.SourceFile,
                SourceSha256 = doc.SourceSha256,
                LocatorKind = doc.LocatorKind,
                CreatedAt = doc.CreatedAt,
                IndexedAt = doc.IndexedAt,
                Status = KnowledgeQaConstants.StatusReady,
                IsActive = true,
                IsEnabled = doc.IsEnabled,
            });
        }

        return result;
    }

    public DocumentBundle? LoadBundle(KnowledgeQaDocumentInfo info)
    {
        var directory = KnowledgeQaPaths.JsonDocumentDirectory(info.DocId);
        var doc = KnowledgeQaJson.Read<DocumentMetadata>(Path.Combine(directory, "doc.json"));
        var tree = KnowledgeQaJson.Read<TreeDocument>(Path.Combine(directory, "tree.json"));
        var chunks = KnowledgeQaJson.Read<ChunksDocument>(Path.Combine(directory, "chunks.json"));
        var images = KnowledgeQaJson.Read<ImagesDocument>(Path.Combine(directory, "images.json"));
        if (doc is null || tree is null || chunks is null || images is null)
        {
            return null;
        }

        return new DocumentBundle
        {
            Info = info,
            Tree = tree,
            Chunks = chunks,
            Images = images,
        };
    }

    public IReadOnlyList<DocumentBundle> LoadAllBundles(IReadOnlyList<KnowledgeQaDocumentInfo> catalogDocuments)
    {
        var bundles = new List<DocumentBundle>();
        foreach (var info in catalogDocuments)
        {
            if (!string.Equals(info.Status, KnowledgeQaConstants.StatusReady, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var bundle = LoadBundle(info);
            if (bundle is not null)
            {
                bundles.Add(bundle);
            }
        }

        return bundles;
    }
}
