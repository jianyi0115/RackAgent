using RackAgent.Models;

namespace RackAgent.Services;

public interface IAgentService
{
    bool IsRunning { get; }

    bool IsAgentReady { get; }

    bool IsKnowledgeQaEnabled { get; }

    /// <summary>当前知识库应用模式 ID；未启用或未初始化时为空。</summary>
    string? KnowledgeQaMode => null;

    /// <summary>当前是否开启开发者调试模式（设置开关或 RACKAGENT_DEBUG=1）。</summary>
    bool IsDebugEnabled => false;

    /// <summary>最近一轮产生内存调试 trace 的 id；调试关闭时为 null。</summary>
    string? LastDebugTraceId => null;

    string? LastError { get; }

    string? CurrentModel { get; }

    /// <summary>当前默认模型的提供商 id，用于会话文件的模型快照（设计 §3.2）。</summary>
    string? CurrentProviderId { get; }

    /// <summary>当前默认模型的模型 id，用于会话文件的模型快照（设计 §3.2）。</summary>
    string? CurrentModelId { get; }

    Task ApplySettingsAsync(AppSettings settings, CancellationToken cancellationToken = default);

    Task ResetSessionAsync(CancellationToken cancellationToken = default);

    Task<string?> ExportSessionAsync(CancellationToken cancellationToken = default);

    Task RestoreSessionAsync(string? sessionJson, CancellationToken cancellationToken = default);

    /// <summary>
    /// 切换到另一个会话（设计 §4.3 的第 2 步）：<paramref name="sessionJson"/> 为空表示新会话
    /// （<see cref="ResetSessionAsync"/>），否则尝试恢复（失败沿用现有容错，退化为新会话且不抛异常）。
    /// 调用方必须**先**用 <see cref="ExportSessionAsync"/> 把旧会话写盘，再调用本方法。
    /// </summary>
    Task SwitchConversationAsync(string? sessionJson, CancellationToken cancellationToken = default);

    Task SendAsync(string input, IProgress<AgentStreamEvent> progress, CancellationToken cancellationToken);

    /// <summary>当前会话的知识库多轮状态（由模式二使用；其他模式可为空）。</summary>
    ConversationQaState? CurrentQaState => null;

    void LoadQaState(ConversationQaState? state) { }

    event EventHandler? Changed;
}
