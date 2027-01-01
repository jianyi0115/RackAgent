using System.Text.Json.Serialization;

namespace RackAgent.Models;

public sealed class KnowledgeQaSourceImage
{
    public string ImageId { get; set; } = string.Empty;

    public string Path { get; set; } = string.Empty;

    public string? Caption { get; set; }

    public int? PageNo { get; set; }
}

/// <summary>可持久化的知识库来源快照（只存元数据，不存父块全文）。</summary>
public sealed class KnowledgeQaSource
{
    public int Rank { get; set; }

    public string DocId { get; set; } = string.Empty;

    public string NodeId { get; set; } = string.Empty;

    public string DocTitle { get; set; } = string.Empty;

    public string? DocVersion { get; set; }

    public string? ModuleName { get; set; }

    public string SectionPath { get; set; } = string.Empty;

    public string LocatorKind { get; set; } = "page";

    public int LocatorStart { get; set; }

    public int LocatorEnd { get; set; }

    public List<KnowledgeQaSourceImage> Images { get; set; } = new();

    /// <summary>原文档相对 knowledge 根的路径，底部来源引用单击时打开。</summary>
    public string? SourceFile { get; set; }

    [JsonIgnore]
    public string TitleWithVersion => string.IsNullOrWhiteSpace(DocVersion) ? DocTitle : $"{DocTitle} v{DocVersion}";

    [JsonIgnore]
    public string LocatorText => LocatorKind == "paragraph"
        ? (LocatorStart == LocatorEnd ? $"段落 {LocatorStart}" : $"段落 {LocatorStart}–{LocatorEnd}")
        : (LocatorStart == LocatorEnd ? $"第 {LocatorStart} 页" : $"第 {LocatorStart}–{LocatorEnd} 页");
}
