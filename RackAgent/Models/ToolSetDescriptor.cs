using Microsoft.Extensions.AI;

namespace RackAgent.Models;

public enum ToolSetStatus
{
    Loaded,
    Failed,
    Empty,
}

public sealed class ToolSetDescriptor
{
    public required string Id { get; init; }

    public string AssemblyName { get; init; } = string.Empty;

    public string AssemblyLocation { get; init; } = string.Empty;

    public string DisplayName { get; init; } = string.Empty;

    public string Description { get; init; } = string.Empty;

    public bool Enabled { get; set; }

    public bool RequireConfirmation { get; set; }

    public ToolSetStatus Status { get; init; }

    public string? Error { get; init; }

    public IReadOnlyList<ToolInfo> Tools { get; init; } = Array.Empty<ToolInfo>();

    public IReadOnlyList<AIFunction> Functions { get; init; } = Array.Empty<AIFunction>();
}
