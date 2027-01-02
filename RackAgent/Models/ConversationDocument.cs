using System.Text.Json.Serialization;

namespace RackAgent.Models;

/// <summary>单个会话的完整内容（存在 <c>conversations/&lt;id&gt;.json</c>）。</summary>
public sealed class ConversationDocument
{
    public int Version { get; set; } = 2;

    public required string Id { get; set; }

    public List<PersistedMessage> Messages { get; set; } = new();

    /// <summary>Agent 侧会话状态；为空表示新会话或恢复失败。</summary>
    public string? SessionJson { get; set; }

    public string? ProviderId { get; set; }

    public string? ModelId { get; set; }

    /// <summary>知识库多轮编排状态；旧会话缺省为空。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ConversationQaState? QaState { get; set; }
}
