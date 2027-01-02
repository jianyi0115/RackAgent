using Microsoft.Extensions.AI;
using RackAgent.KnowledgeQa.Prompts;

namespace RackAgent.Services;

/// <summary>持久化 Agent 会话前，把知识库工具返回的父块全文替换为紧凑占位，避免证据进入 SessionJson。</summary>
public static class QaToolHistorySanitizer
{
    public static IEnumerable<ChatMessage> SanitizeMessages(IEnumerable<ChatMessage> messages)
    {
        return messages.Select(SanitizeMessage).ToList();
    }

    private static ChatMessage SanitizeMessage(ChatMessage message)
    {
        if (message.Contents.Count == 0 &&
            (message.Text ?? string.Empty).Contains(KnowledgeQaPrompts.ToolResultMarker, StringComparison.Ordinal))
        {
            return CloneWithContents(message, new AIContent[] { new TextContent(KnowledgeQaPrompts.ToolHistoryPlaceholder) });
        }

        var changed = false;
        var contents = new List<AIContent>();
        foreach (var content in message.Contents)
        {
            if (content is FunctionResultContent result &&
                ContainsMarker(result.Result))
            {
                changed = true;
                contents.Add(new FunctionResultContent(result.CallId, KnowledgeQaPrompts.ToolHistoryPlaceholder));
                continue;
            }

            if (content is TextContent text &&
                !string.IsNullOrEmpty(text.Text) &&
                text.Text.Contains(KnowledgeQaPrompts.ToolResultMarker, StringComparison.Ordinal))
            {
                changed = true;
                contents.Add(new TextContent(KnowledgeQaPrompts.ToolHistoryPlaceholder));
                continue;
            }

            contents.Add(content);
        }

        return changed ? CloneWithContents(message, contents) : message;
    }

    private static bool ContainsMarker(object? result)
    {
        if (result is null)
        {
            return false;
        }

        var text = result.ToString() ?? string.Empty;
        return text.Contains(KnowledgeQaPrompts.ToolResultMarker, StringComparison.Ordinal);
    }

    private static ChatMessage CloneWithContents(ChatMessage message, IEnumerable<AIContent> contents)
    {
        var clone = new ChatMessage(message.Role, string.Empty)
        {
            AuthorName = message.AuthorName,
            MessageId = message.MessageId,
        };
        clone.Contents.Clear();
        foreach (var content in contents)
        {
            clone.Contents.Add(content);
        }

        return clone;
    }
}
