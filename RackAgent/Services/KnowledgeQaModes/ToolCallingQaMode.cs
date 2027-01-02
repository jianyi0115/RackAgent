using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using RackAgent.KnowledgeQa.Prompts;
using RackAgent.Models;

namespace RackAgent.Services;

/// <summary>模式三：通用工具调用；挂载已启用通用工具，并把知识库查询作为一个只读 AITool。</summary>
public sealed class ToolCallingQaMode : KnowledgeQaModeBase
{
    private readonly AsyncLocal<ToolCallingTurnSession?> _currentTurn = new();

    public override string Id => KnowledgeQaOptions.ModeToolCalling;

    public override async Task<AgentRuntime> CreateRuntimeAsync(
        KnowledgeQaModeBuildContext context,
        CancellationToken cancellationToken)
    {
        var basePrompt = string.IsNullOrWhiteSpace(context.Settings.SystemPrompt)
            ? "你是一个乐于助人的中文 AI 助手。"
            : context.Settings.SystemPrompt.Trim();
        var instructions = basePrompt + "\n\n" + KnowledgeQaPrompts.ToolCallingGuidance;

        var tools = new List<AITool>();
        foreach (var set in context.ToolRegistry.ToolSets)
        {
            if (!set.Enabled || set.Status != ToolSetStatus.Loaded)
            {
                continue;
            }

            foreach (var function in set.Functions)
            {
                tools.Add(set.RequireConfirmation
                    ? new ConfirmingAIFunction(function, context.Confirmation)
                    : function);
            }
        }

        var knowledgeTool = new KnowledgeQueryTool(
            context.QaRuntime,
            () => _currentTurn.Value,
            context.LoggerFactory.CreateLogger<KnowledgeQueryTool>());
        tools.Add(knowledgeTool.CreateFunction());

        var history = new InMemoryChatHistoryProvider(new InMemoryChatHistoryProviderOptions
        {
            StorageInputRequestMessageFilter = QaToolHistorySanitizer.SanitizeMessages,
            StorageInputResponseMessageFilter = QaToolHistorySanitizer.SanitizeMessages,
        });

        var options = new ChatClientAgentOptions
        {
            Name = "RackAgent",
            ChatOptions = new ChatOptions
            {
                Instructions = instructions,
                Tools = tools,
            },
            ChatHistoryProvider = history,
        };

        var agent = context.GenerationClient.AsAIAgent(options);
        var session = await agent.CreateSessionAsync(cancellationToken).ConfigureAwait(false);
        return new AgentRuntime(agent, session, context.QaRuntime, this, history);
    }

    public override async Task<KnowledgeQaTurnResult> ExecuteTurnAsync(
        KnowledgeQaTurnContext context,
        CancellationToken cancellationToken)
    {
        var turnSession = new ToolCallingTurnSession(
            context,
            new EvidenceLedger(),
            context.Qa.Engine.Logger);
        var previous = _currentTurn.Value;
        _currentTurn.Value = turnSession;
        try
        {
            context.Progress.Report(new AgentStreamEvent(AgentStreamEventKind.Status, "正在生成回答…"));
            await AgentStreamingHelper.StreamUpdatesAsync(
                context.Runtime.Agent,
                context.Runtime.Session,
                context.Input,
                context.RunOptions,
                context.Progress,
                cancellationToken).ConfigureAwait(false);

            var sources = turnSession.Ledger.Sources.ToList();
            return new KnowledgeQaTurnResult(KnowledgeQaTurnOutcome.Answered, sources);
        }
        finally
        {
            _currentTurn.Value = previous;
        }
    }
}
