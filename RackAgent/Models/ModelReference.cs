namespace RackAgent.Models;

public sealed class ModelReference
{
    public string ProviderId { get; set; } = string.Empty;

    public string ModelId { get; set; } = string.Empty;

    public bool IsEmpty => string.IsNullOrWhiteSpace(ProviderId) || string.IsNullOrWhiteSpace(ModelId);

    public ModelReference Clone() => new()
    {
        ProviderId = ProviderId,
        ModelId = ModelId,
    };
}
