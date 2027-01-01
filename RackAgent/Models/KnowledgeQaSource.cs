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
    public bool HasImages => ImagePaths.Count > 0;

    [JsonIgnore]
    public IReadOnlyList<string> ThumbnailPaths => ImagePaths.Take(4).ToList();

    [JsonIgnore]
    public string ScreenshotHeader => $"截图 ({ImagePaths.Count})";

    [JsonIgnore]
    public string MoreImagesText => ImagePaths.Count > 4 ? $"另有 {ImagePaths.Count - 4} 张图片" : string.Empty;

    [JsonIgnore]
    public string TitleWithVersion => string.IsNullOrWhiteSpace(DocVersion) ? DocTitle : $"{DocTitle} v{DocVersion}";

    [JsonIgnore]
    public string LocatorText => LocatorKind == "paragraph"
        ? (LocatorStart == LocatorEnd ? $"段落 {LocatorStart}" : $"段落 {LocatorStart}–{LocatorEnd}")
        : (LocatorStart == LocatorEnd ? $"第 {LocatorStart} 页" : $"第 {LocatorStart}–{LocatorEnd} 页");
}
