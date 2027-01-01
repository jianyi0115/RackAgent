using System.Text.Json.Serialization;

namespace RackAgent.Models;

public sealed class ConversationSnapshot
{
    public List<PersistedMessage> Messages { get; set; } = new();

    public string? SessionJson { get; set; }

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
}

public sealed class PersistedMessage
{
    public string Role { get; set; } = "info";

    public string Text { get; set; } = string.Empty;

    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.Now;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<KnowledgeQaSource>? Sources { get; set; }
}
