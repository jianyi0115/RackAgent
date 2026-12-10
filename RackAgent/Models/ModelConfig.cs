namespace RackAgent.Models;

public sealed class ModelConfig
{
    public required string Id { get; set; }

    public string? DisplayName { get; set; }

    public ModelConfig Clone() => new()
    {
        Id = Id,
        DisplayName = DisplayName,
    };
}
