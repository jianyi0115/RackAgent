namespace RackAgent.Models;

/// <summary><c>GET {base}/models</c> 返回的单个模型条目（只保留本应用用到的字段）。</summary>
public sealed record ModelCatalogEntry(
    string Id,
    string? DisplayName,
    int? MaxOutputTokens,
    bool? SupportsTools);
