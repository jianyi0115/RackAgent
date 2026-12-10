namespace RackAgent.Models;

public sealed class ModelProviderConfig
{
    public required string Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public string BaseUrl { get; set; } = string.Empty;

    public List<ModelConfig> Models { get; set; } = new();

    public ModelProviderConfig Clone() => new()
    {
        Id = Id,
        Name = Name,
        BaseUrl = BaseUrl,
        Models = Models.Select(model => model.Clone()).ToList(),
    };
}
