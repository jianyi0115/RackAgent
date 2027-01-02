using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using RackAgent.KnowledgeQa.Storage;

namespace RackAgent.KnowledgeQa;

public sealed class KnowledgeQaEngineOptions
{
    public string StorageType { get; set; } = "json";
    public int TopKChapters { get; set; } = 3;
    public int MaxCandidateDocs { get; set; } = 3;
    public int MaxNavigationDepth { get; set; } = 4;
    public int MaxNodesPerLevel { get; set; } = 24;
    public int RecentTurns { get; set; } = 0;
    public int MinImageSide { get; set; } = 80;
    public bool RenderPageImages { get; set; } = false;
    public string? ModuleFilter { get; set; }
    public string? CaptionModelLabel { get; set; }

    public KnowledgeQaEngineOptions Clone() => (KnowledgeQaEngineOptions)MemberwiseClone();
}

public sealed class KnowledgeQaVersionConflictException : InvalidOperationException
{
    public KnowledgeQaVersionConflictException(string existingDocId, string message)
        : base(message)
    {
        ExistingDocId = existingDocId;
    }

    public string ExistingDocId { get; }
}

public interface IKnowledgeQaIngestor
{
    Task<KnowledgeQaDocumentInfo> ImportAsync(
        KnowledgeQaImportRequest request,
        IProgress<KnowledgeQaIngestProgress>? progress,
        CancellationToken ct = default);

    /// <summary>使用已保存的源文件重新解析并重建已有文档；保留 DocId/版本/启用与归档语义。</summary>
    Task<KnowledgeQaDocumentInfo> ReprocessAsync(
        string docId,
        IProgress<KnowledgeQaIngestProgress>? progress,
        CancellationToken ct = default) =>
        throw new NotSupportedException("当前入库服务不支持重新处理。");
}

public interface IKnowledgeQaLibrary
{
    IReadOnlyList<KnowledgeQaDocumentInfo> List();

    Task DeleteAsync(string docId, CancellationToken ct = default);

    Task SetEnabledAsync(string docId, bool enabled, CancellationToken ct = default);

    Task ReindexAsync(CancellationToken ct = default);

    Task ReindexAsync(IProgress<KnowledgeQaIngestProgress>? progress, CancellationToken ct = default);
}

/// <summary>
/// 知识库引擎的共享上下文：配置、模型客户端、catalog、写锁与存储工厂。
/// 宿主在设置变更时更新 Options/ChatClient/CaptionClient。
/// </summary>
public sealed class KnowledgeQaEngine
{
    private readonly object _sync = new();

    public KnowledgeQaEngine()
    {
        CatalogStore = new KnowledgeQaCatalogStore();
    }

    public KnowledgeQaEngine(KnowledgeQaEngineOptions options, IChatClient? chatClient = null, ILogger? logger = null)
        : this()
    {
        Options = options.Clone();
        ChatClient = chatClient;
        Logger = logger;
    }

    public KnowledgeQaEngineOptions Options { get; set; } = new();

    public IChatClient? ChatClient { get; set; }

    /// <summary>知识库检索/树导航模型客户端；未配置时回退到 ChatClient。</summary>
    public IChatClient? NavigationChatClient { get; set; }

    public IChatClient? CaptionClient { get; set; }

    public ILogger? Logger { get; set; }

    /// <summary>仅测试/隔离使用；null 表示使用 KnowledgeQaPaths.DatabaseFile。</summary>
    public string? DatabasePath { get; set; }

    public Func<SqliteConnection, bool>? Fts5Probe { get; set; }

    public IKnowledgeQaTokenizer Tokenizer { get; } = new KnowledgeQaTokenizer();

    public KnowledgeQaCatalogStore CatalogStore { get; }

    public SemaphoreSlim WriteLock { get; } = new(1, 1);

    public JsonKnowledgeQaRepository JsonRepository { get; } = new();

    public StoragePipeline CreatePipeline() =>
        StoragePipelineFactory.Create(Options.StorageType, Tokenizer, DatabasePath, Fts5Probe, Logger);

    public SqliteStorageLayer CreateSqlite() => new(DatabasePath, Logger);

    public SqliteBm25StorageLayer CreateBm25() => new(Tokenizer, DatabasePath, Logger, Fts5Probe);

    public KnowledgeQaReindexService CreateReindexService() =>
        new(Tokenizer, Logger, DatabasePath, Fts5Probe);

    public IKnowledgeQaRepository CreateReadRepository()
    {
        var storageType = (Options.StorageType ?? string.Empty).Trim().ToLowerInvariant();
        if (storageType is "sqlite" or "sqlite_bm25")
        {
            return new FallbackKnowledgeQaRepository(CreateSqlite(), JsonRepository, Logger);
        }

        return JsonRepository;
    }

    public void Update(Action<KnowledgeQaEngineOptions> update)
    {
        lock (_sync)
        {
            var next = Options.Clone();
            update(next);
            Options = next;
        }
    }
}

/// <summary>SQLite 读失败（重建中/损坏）时回退 JSON 基础层。</summary>
public sealed class FallbackKnowledgeQaRepository : IKnowledgeQaRepository
{
    private readonly IKnowledgeQaRepository _primary;
    private readonly IKnowledgeQaRepository _fallback;
    private readonly ILogger? _logger;

    public FallbackKnowledgeQaRepository(IKnowledgeQaRepository primary, IKnowledgeQaRepository fallback, ILogger? logger = null)
    {
        _primary = primary;
        _fallback = fallback;
        _logger = logger;
    }

    public TreeDocument? GetTree(string docId)
    {
        try
        {
            return _primary.GetTree(docId) ?? _fallback.GetTree(docId);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "SQLite 读取树失败，回退 JSON：{DocId}", docId);
            return _fallback.GetTree(docId);
        }
    }

    public Chunk? GetParentChunk(string docId, string nodeId)
    {
        try
        {
            return _primary.GetParentChunk(docId, nodeId) ?? _fallback.GetParentChunk(docId, nodeId);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "SQLite 读取父块失败，回退 JSON：{DocId}/{NodeId}", docId, nodeId);
            return _fallback.GetParentChunk(docId, nodeId);
        }
    }

    public ImagesDocument? GetImages(string docId)
    {
        try
        {
            return _primary.GetImages(docId) ?? _fallback.GetImages(docId);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "SQLite 读取图片元数据失败，回退 JSON：{DocId}", docId);
            return _fallback.GetImages(docId);
        }
    }

    public IReadOnlyList<KnowledgeQaDocumentInfo> ListDocuments()
    {
        try
        {
            return _primary.ListDocuments();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "SQLite 列出文档失败，回退 JSON");
            return _fallback.ListDocuments();
        }
    }
}
