namespace RackAgent.Models;

/// <summary>单个会话的完整内容（存在 <c>conversations/&lt;id&gt;.json</c>）。</summary>
public sealed class ConversationDocument
{
    public int Version { get; set; } = 1;

    public required string Id { get; set; }

    public List<PersistedMessage> Messages { get; set; } = new();

    /// <summary>Agent 侧会话状态；为空表示新会话或恢复失败。</summary>
    public string? SessionJson { get; set; }

    public string? ProviderId { get; set; }

    public string? ModelId { get; set; }
}
