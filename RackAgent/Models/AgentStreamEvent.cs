namespace RackAgent.Models;

public enum AgentStreamEventKind
{
    AssistantText,
    ToolCall,
    ToolResult,
    Error,
    Status,
}

public sealed record AgentStreamEvent(AgentStreamEventKind Kind, string Text, string? ToolName = null);
