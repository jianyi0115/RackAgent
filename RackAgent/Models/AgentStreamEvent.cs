namespace RackAgent.Models;

public enum AgentStreamEventKind
{
    AssistantText,
    ToolCall,
    ToolResult,
    Error,
    Status,
    QaSources,
}

public sealed record AgentStreamEvent(
    AgentStreamEventKind Kind,
    string Text,
    string? ToolName = null,
    IReadOnlyList<KnowledgeQaSource>? Sources = null);
