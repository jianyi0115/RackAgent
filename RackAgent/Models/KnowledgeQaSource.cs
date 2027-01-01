using System.Text.Json.Serialization;

namespace RackAgent.Models;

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

    public List<string> ImagePaths { get; set; } = new();

    [JsonIgnore]
    public string TitleWithVersion => string.IsNullOrWhiteSpace(DocVersion) ? DocTitle : $"{DocTitle} v{DocVersion}";

    [JsonIgnore]
    public string LocatorText => LocatorKind == "paragraph"
        ? (LocatorStart == LocatorEnd ? $"段落 {LocatorStart}" : $"段落 {LocatorStart}–{LocatorEnd}")
        : (LocatorStart == LocatorEnd ? $"第 {LocatorStart} 页" : $"第 {LocatorStart}–{LocatorEnd} 页");
}
