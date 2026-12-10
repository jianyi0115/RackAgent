namespace RackAgent.Models;

public sealed class ToolSetConfig
{
    public required string Id { get; set; }

    public string? Assembly { get; set; }

    public string? DisplayName { get; set; }

    public string? Description { get; set; }

    public bool? Enabled { get; set; }

    public bool? RequireConfirmation { get; set; }
}
