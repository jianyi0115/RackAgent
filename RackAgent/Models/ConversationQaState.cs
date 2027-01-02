namespace RackAgent.Models;

/// <summary>模式二（多轮编排）的会话级知识库状态；只保存轻量元数据与最近对话摘要，不保存证据全文。</summary>
public sealed class ConversationQaState
{
    public string? ActiveTopic { get; set; }

    public List<string> ActiveDocIds { get; set; } = new();

    public string? ActiveModule { get; set; }

    public string? ActiveVersion { get; set; }

    public List<EvidenceRef> RecentEvidenceRefs { get; set; } = new();

    public string? PendingClarification { get; set; }

    public string? LastOutcome { get; set; }

    /// <summary>最近若干轮用户/助手文本摘要，用于查询规划与跨会话恢复；不包含证据全文。</summary>
    public List<QaDialogueEntry> RecentDialogue { get; set; } = new();

    public ConversationQaState Clone() => new()
    {
        ActiveTopic = ActiveTopic,
        ActiveDocIds = ActiveDocIds.ToList(),
        ActiveModule = ActiveModule,
        ActiveVersion = ActiveVersion,
        RecentEvidenceRefs = RecentEvidenceRefs.Select(item => item.Clone()).ToList(),
        PendingClarification = PendingClarification,
        LastOutcome = LastOutcome,
        RecentDialogue = RecentDialogue.Select(item => item.Clone()).ToList(),
    };
}

public sealed class EvidenceRef
{
    public string DocId { get; set; } = string.Empty;

    public string NodeId { get; set; } = string.Empty;

    public int LastUsedTurn { get; set; }

    public EvidenceRef Clone() => new()
    {
        DocId = DocId,
        NodeId = NodeId,
        LastUsedTurn = LastUsedTurn,
    };
}

public sealed class QaDialogueEntry
{
    public string Role { get; set; } = "user";

    public string Text { get; set; } = string.Empty;

    public QaDialogueEntry Clone() => new()
    {
        Role = Role,
        Text = Text,
    };
}
