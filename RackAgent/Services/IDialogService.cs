#nullable enable

namespace RackAgent.Services;

public interface IDialogService
{
    Task<bool> ShowSettingsAsync();

    Task ShowKnowledgeLibraryAsync();

    /// <summary>打开全局 Agent 调试窗口；<paramref name="traceId"/> 为空时选中最新一条。</summary>
    Task ShowAgentDebugAsync(string? traceId = null) => Task.CompletedTask;

    Task<bool> ConfirmToolCallAsync(string toolName, string argumentsSummary);

    void ShowError(string title, string message);

    /// <summary>
    /// 弹出输入框。确定返回输入内容（可能为空字符串），取消或关闭返回 <c>null</c>。
    /// </summary>
    Task<string?> PromptAsync(string title, string message, string? initialValue = null);

    /// <summary>
    /// 弹出确认框。确定返回 <c>true</c>，取消或关闭返回 <c>false</c>。
    /// </summary>
    Task<bool> ConfirmAsync(string title, string message);
}
