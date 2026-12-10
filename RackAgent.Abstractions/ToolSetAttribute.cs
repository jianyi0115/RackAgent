namespace RackAgent.Abstractions;

[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = false)]
public sealed class ToolSetAttribute : Attribute
{
    public ToolSetAttribute(string displayName) => DisplayName = displayName;

    public string DisplayName { get; }

    public string? Description { get; set; }

    public string? Id { get; set; }
}
