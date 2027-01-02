using System.Text.Json.Serialization;

namespace RackAgent.KnowledgeQa;

public enum IngestStage
{
    Queued,
    Parsing,
    ExtractingImages,
    BuildingTree,
    Captioning,
    Chunking,
    Writing,
    Ready,
    Failed,
    Cancelled,
}

public sealed record KnowledgeQaImportRequest(
    string SourcePath,
    string Title,
    string? ModuleName,
    string? DocType,
    string Version,
    bool ReplaceExistingVersion = false);

public sealed record KnowledgeQaIngestProgress(IngestStage Stage, int Percent, string Message);

public sealed record KnowledgeQaDocumentInfo
{
    public string DocId { get; set; } = string.Empty;
    public string DocKey { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? ModuleName { get; set; }
    public string? DocType { get; set; }
    public string Version { get; set; } = string.Empty;
    public string? Summary { get; set; }
    public bool IsActive { get; set; } = true;
    public bool IsEnabled { get; set; } = true;
    public string Status { get; set; } = "indexing";
    public string? Error { get; set; }
    public string SourceFile { get; set; } = string.Empty;
    public string SourceSha256 { get; set; } = string.Empty;
    public string LocatorKind { get; set; } = "page";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? IndexedAt { get; set; }
}

public sealed class Locator
{
    public int Start { get; set; }
    public int End { get; set; }
}

public sealed class TreeNode
{
    public string NodeId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string SectionPath { get; set; } = string.Empty;
    public Locator Locator { get; set; } = new();
    public string Summary { get; set; } = string.Empty;
    public List<string> ImageIds { get; set; } = new();
    public List<TreeNode> Children { get; set; } = new();
}

public sealed class TreeDocument
{
    public int SchemaVersion { get; set; } = 1;
    public string DocId { get; set; } = string.Empty;
    public string LocatorKind { get; set; } = "page";
    public List<TreeNode> Roots { get; set; } = new();
}

public sealed class Chunk
{
    public string ChunkId { get; set; } = string.Empty;
    public string? ParentId { get; set; }
    public string DocId { get; set; } = string.Empty;
    public string NodeId { get; set; } = string.Empty;
    public string ChunkKind { get; set; } = "parent";
    public int Ordinal { get; set; }
    public string SectionPath { get; set; } = string.Empty;
    public int LocatorStart { get; set; }
    public int LocatorEnd { get; set; }
    public string Text { get; set; } = string.Empty;
    public List<string> ImageIds { get; set; } = new();
}

public sealed class ChunksDocument
{
    public int SchemaVersion { get; set; } = 1;
    public string DocId { get; set; } = string.Empty;
    public List<Chunk> Chunks { get; set; } = new();
}

public sealed class ImageMetadata
{
    public string ImageId { get; set; } = string.Empty;
    public string DocId { get; set; } = string.Empty;
    public int? PageNo { get; set; }
    public string? SectionPath { get; set; }
    public double[]? Bbox { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public string Format { get; set; } = "png";
    public string Sha256 { get; set; } = string.Empty;
    public string StoragePath { get; set; } = string.Empty;
    public string? Caption { get; set; }
    public string? CaptionModel { get; set; }
}

public sealed class ImagesDocument
{
    public int SchemaVersion { get; set; } = 1;
    public string DocId { get; set; } = string.Empty;
    public List<ImageMetadata> Images { get; set; } = new();
}

public sealed class DocumentMetadata
{
    public int SchemaVersion { get; set; } = 1;
    public string DocId { get; set; } = string.Empty;
    public string DocKey { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? ModuleName { get; set; }
    public string? DocType { get; set; }
    public string Version { get; set; } = string.Empty;
    public string? Summary { get; set; }
    public string SourceFile { get; set; } = string.Empty;
    public string SourceSha256 { get; set; } = string.Empty;
    public string LocatorKind { get; set; } = "page";
    public bool IsEnabled { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset IndexedAt { get; set; }

    public static DocumentMetadata FromInfo(KnowledgeQaDocumentInfo info, DateTimeOffset indexedAt) => new()
    {
        DocId = info.DocId,
        DocKey = info.DocKey,
        Title = info.Title,
        ModuleName = info.ModuleName,
        DocType = info.DocType,
        Version = info.Version,
        Summary = info.Summary,
        SourceFile = info.SourceFile,
        SourceSha256 = info.SourceSha256,
        LocatorKind = info.LocatorKind,
        IsEnabled = info.IsEnabled,
        CreatedAt = info.CreatedAt,
        IndexedAt = indexedAt,
    };
}

public sealed class CatalogDocument
{
    public int SchemaVersion { get; set; } = 1;
    public List<KnowledgeQaDocumentInfo> Documents { get; set; } = new();
}

/// <summary>入库产出的完整文档包（JSON 事实来源的载体）。</summary>
public sealed class DocumentBundle
{
    public required KnowledgeQaDocumentInfo Info { get; set; }
    public required TreeDocument Tree { get; set; }
    public required ChunksDocument Chunks { get; set; }
    public required ImagesDocument Images { get; set; }

    [JsonIgnore]
    public string? SourceFilePath { get; set; }
}

public sealed record QaSource(
    int Rank,
    string DocId,
    string NodeId,
    string DocTitle,
    string? DocVersion,
    string? ModuleName,
    string SectionPath,
    string LocatorKind,
    int LocatorStart,
    int LocatorEnd,
    string Text,
    IReadOnlyList<string> ImageIds,
    string? Reason);

public sealed record KnowledgeQaRetrieval(IReadOnlyList<QaSource> Sources, bool Degraded = false);

/// <summary>检索请求约束：模式二补充检索、模式三知识库工具共用同一检索链路。</summary>
public sealed record KnowledgeQaRetrievalRequest(
    string Query,
    IReadOnlyList<string>? DocIds = null,
    string? ModuleFilter = null,
    IReadOnlyList<string>? ExcludeNodeKeys = null,
    int? TopK = null);

public static class KnowledgeQaConstants
{
    public const int SchemaVersion = 1;
    public const int MaxParentChunkChars = 8000;
    public const int MaxEvidenceChars = 12000;
    public const int MinChildChunkChars = 300;
    public const int MaxChildChunkChars = 600;
    public const double ChildChunkOverlapRatio = 0.15;
    public const int ScanMinCharsPerPage = 20;
    public const long MaxImportFileBytes = 200L * 1024 * 1024;

    public const string StatusIndexing = "indexing";
    public const string StatusReady = "ready";
    public const string StatusFailed = "failed";

    public const string LocatorPage = "page";
    public const string LocatorParagraph = "paragraph";
}
