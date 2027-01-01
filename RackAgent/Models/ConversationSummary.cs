namespace RackAgent.Models;

/// <summary>会话列表用的轻量元数据（存在 <c>conversations/index.json</c>）。</summary>
public sealed class ConversationSummary
{
    public required string Id { get; set; }

    public string Title { get; set; } = ConversationTitles.Default;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;

    /// <summary>非空表示已移入回收站。</summary>
    public DateTimeOffset? DeletedAt { get; set; }

    public int MessageCount { get; set; }

    /// <summary>保存时的模型快照，仅用于诊断与列表副标题。</summary>
    public string? ProviderId { get; set; }

    public string? ModelId { get; set; }

    public bool IsDeleted => DeletedAt is not null;
}
