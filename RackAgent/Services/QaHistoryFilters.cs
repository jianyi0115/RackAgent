using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace RackAgent.Services;

/// <summary>
/// MAF 1.29.0 默认会把 TextSearchProvider 注入的 user 消息写入 AgentSession；必须在存储输入过滤中剔除
/// AIContextProvider 注入消息与来自 ChatHistory 的历史回放，避免证据全文进入 SessionJson 并逐轮累积。
/// </summary>
public static class QaHistoryFilters
{
    public static IEnumerable<ChatMessage> RemoveInjectedContext(IEnumerable<ChatMessage> messages)
    {
        return messages
            .Where(message =>
            {
                var sourceType = message.GetAgentRequestMessageSourceType();
                return sourceType != AgentRequestMessageSourceType.AIContextProvider &&
                       sourceType != AgentRequestMessageSourceType.ChatHistory;
            })
            .ToList();
    }
}
