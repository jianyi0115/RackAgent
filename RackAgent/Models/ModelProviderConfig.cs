namespace RackAgent.Models;

public sealed class ModelProviderConfig
{
    public required string Id { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>接口地址。GitHub Models 留空时使用官方入口。</summary>
    public string BaseUrl { get; set; } = string.Empty;

    public List<ModelConfig> Models { get; set; } = new();

    /// <summary>接入方式，见 <see cref="ProviderKinds"/>。缺省为 OpenAI 兼容。</summary>
    public string Kind { get; set; } = ProviderKinds.OpenAiCompatible;

    public ProviderKind KindValue => ProviderKinds.Parse(Kind);

    public ModelProviderConfig Clone() => new()
    {
        Id = Id,
        Name = Name,
        BaseUrl = BaseUrl,
        Kind = Kind,
        Models = Models.Select(model => model.Clone()).ToList(),
    };
}
