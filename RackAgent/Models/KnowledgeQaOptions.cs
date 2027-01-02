namespace RackAgent.Models;

/// <summary>知识库问答模式的配置。</summary>
public sealed class KnowledgeQaOptions
{
    public const string StorageJson = "json";
    public const string StorageSqlite = "sqlite";
    public const string StorageSqliteBm25 = "sqlite_bm25";

    public bool Enabled { get; set; } = false;

    public string StorageType { get; set; } = StorageJson;

    public int TopKChapters { get; set; } = 3;

    public int MaxCandidateDocs { get; set; } = 3;

    public int MaxNavigationDepth { get; set; } = 4;

    public int MaxNodesPerLevel { get; set; } = 24;

    public int RecentTurns { get; set; } = 0;

    public int MinImageSide { get; set; } = 80;

    public bool RenderPageImages { get; set; } = false;

    /// <summary>是否在导入文档时生成图片描述；开启且 CaptionModel 为空时使用全局默认模型。</summary>
    public bool EnableImageCaption { get; set; } = false;

    public ModelReference? CaptionModel { get; set; }

    /// <summary>知识库读取/导航模型；为 null 时使用全局默认模型。</summary>
    public ModelReference? RetrievalModel { get; set; }

    /// <summary>知识库读取模型是否启用思考；默认关闭以降低检索耗时。</summary>
    public bool RetrievalModelEnableThinking { get; set; } = false;

    public string? ModuleFilter { get; set; }

    /// <summary>归一化可空白/大小写无关的字段。非法 StorageType 保留原值以便校验报错。</summary>
    public void Normalize()
    {
        StorageType = (StorageType ?? string.Empty).Trim().ToLowerInvariant();
        ModuleFilter = string.IsNullOrWhiteSpace(ModuleFilter) ? null : ModuleFilter.Trim();
    }

    /// <summary>校验配置；返回 null 表示合法，否则返回中文错误消息。</summary>
    public string? Validate()
    {
        if (StorageType is not (StorageJson or StorageSqlite or StorageSqliteBm25))
        {
            return "知识库存储类型非法：只允许 json、sqlite 或 sqlite_bm25。";
        }

        if (TopKChapters is < 1 or > 5)
        {
            return "TopKChapters 必须在 1 到 5 之间。";
        }

        if (MaxCandidateDocs is < 1 or > 5)
        {
            return "MaxCandidateDocs 必须在 1 到 5 之间。";
        }

        if (MaxNavigationDepth is < 1 or > 6)
        {
            return "MaxNavigationDepth 必须在 1 到 6 之间。";
        }

        if (MaxNodesPerLevel is < 8 or > 64)
        {
            return "MaxNodesPerLevel 必须在 8 到 64 之间。";
        }

        if (RecentTurns is < 0 or > 2)
        {
            return "RecentTurns 必须在 0 到 2 之间。";
        }

        if (MinImageSide is < 0 or > 512)
        {
            return "MinImageSide 必须在 0 到 512 之间。";
        }

        if (RetrievalModel is not null && RetrievalModel.IsEmpty)
        {
            return "知识库读取模型配置不完整：请选择提供商和模型，或留空使用默认模型。";
        }

        return null;
    }

    public KnowledgeQaOptions Clone() => new()
    {
        Enabled = Enabled,
        StorageType = StorageType,
        TopKChapters = TopKChapters,
        MaxCandidateDocs = MaxCandidateDocs,
        MaxNavigationDepth = MaxNavigationDepth,
        MaxNodesPerLevel = MaxNodesPerLevel,
        RecentTurns = RecentTurns,
        MinImageSide = MinImageSide,
        RenderPageImages = RenderPageImages,
        EnableImageCaption = EnableImageCaption,
        CaptionModel = CaptionModel?.Clone(),
        RetrievalModel = RetrievalModel?.Clone(),
        RetrievalModelEnableThinking = RetrievalModelEnableThinking,
        ModuleFilter = ModuleFilter,
    };
}
