namespace RackAgent.Models;

public sealed class ToolSetDefinition
{
    public required string Id { get; set; }

    public required string Assembly { get; set; }

    public string DisplayName { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    public bool RequireConfirmation { get; set; } = true;

    public ToolSetDefinition Clone() => new()
    {
        Id = Id,
        Assembly = Assembly,
        DisplayName = DisplayName,
        Description = Description,
        Enabled = Enabled,
        RequireConfirmation = RequireConfirmation,
    };
}
