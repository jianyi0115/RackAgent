using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using RackAgent.Models;

namespace RackAgent.Services;

internal static class AgentStreamingHelper
{
    public static async Task StreamUpdatesAsync(
        AIAgent agent,
        AgentSession session,
        string input,
        ChatClientAgentRunOptions runOptions,
        IProgress<AgentStreamEvent> progress,
        CancellationToken cancellationToken)
    {
        await foreach (var update in agent.RunStreamingAsync(input, session, runOptions, cancellationToken))
        {
            if (!string.IsNullOrEmpty(update.Text))
            {
                progress.Report(new AgentStreamEvent(AgentStreamEventKind.AssistantText, update.Text));
            }

            foreach (var content in update.Contents)
            {
                if (content is FunctionCallContent functionCall)
                {
                    progress.Report(new AgentStreamEvent(AgentStreamEventKind.ToolCall, string.Empty, functionCall.Name));
                }
                else if (content is FunctionResultContent functionResult)
                {
                    progress.Report(new AgentStreamEvent(
                        AgentStreamEventKind.ToolResult,
                        functionResult.Result?.ToString() ?? string.Empty,
                        null));
                }
            }
        }
    }
}
