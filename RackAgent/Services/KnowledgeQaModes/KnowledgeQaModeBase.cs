using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using RackAgent.KnowledgeQa;
using RackAgent.KnowledgeQa.Prompts;
using RackAgent.Models;

namespace RackAgent.Services;

public abstract class KnowledgeQaModeBase : IKnowledgeQaMode
{
    public abstract string Id { get; }

    public abstract Task<AgentRuntime> CreateRuntimeAsync(
        KnowledgeQaModeBuildContext context,
        CancellationToken cancellationToken);

    public abstract Task<KnowledgeQaTurnResult> ExecuteTurnAsync(
        KnowledgeQaTurnContext context,
        CancellationToken cancellationToken);

    protected static async Task<(AIAgent Agent, AgentSession Session, InMemoryChatHistoryProvider HistoryProvider)> CreateStrictQaAgentAsync(
        KnowledgeQaModeBuildContext context,
        string instructions,
        CancellationToken cancellationToken)
    {
        // 1.29.0：TextSearchProvider 注入本轮缓存；过滤式 ChatHistoryProvider 阻止证据进入 SessionJson
        var providerOptions = new TextSearchProvider(
            (_, _) => Task.FromResult(context.QaRuntime.GetInjectedResults()),
            new TextSearchProviderOptions
            {
                SearchTime = TextSearchProviderOptions.TextSearchBehavior.BeforeAIInvoke,
                RecentMessageMemoryLimit = 0,
                ContextPrompt = KnowledgeQaPrompts.ContextPrompt,
                CitationsPrompt = KnowledgeQaPrompts.CitationsPrompt,
            },
            context.LoggerFactory);

        var history = new InMemoryChatHistoryProvider(new InMemoryChatHistoryProviderOptions
        {
            StorageInputRequestMessageFilter = QaHistoryFilters.RemoveInjectedContext,
        });

        var options = new ChatClientAgentOptions
        {
            Name = "RackAgent",
            ChatOptions = new ChatOptions { Instructions = instructions },
            ChatHistoryProvider = history,
            AIContextProviders = new AIContextProvider[] { providerOptions },
        };

        var agent = context.GenerationClient.AsAIAgent(options);
        var session = await agent.CreateSessionAsync(cancellationToken);
        return (agent, session, history);
    }

    protected static void AppendHistoryTurn(
        AgentRuntime runtime,
        string userText,
        string assistantText)
    {
        var history = runtime.QaHistoryProvider;
        if (history is null)
        {
            return;
        }

        try
        {
            var messages = history.GetMessages(runtime.Session) ?? new List<ChatMessage>();
            var next = new List<ChatMessage>(messages)
            {
                new(ChatRole.User, userText),
                new(ChatRole.Assistant, assistantText),
            };
            history.SetMessages(runtime.Session, next);
        }
        catch
        {
            // 历史追加失败不影响当前轮输出。
        }
    }

    protected static void EmitSources(
        KnowledgeQaTurnContext context,
        IReadOnlyList<QaSource> sources)
    {
        var displaySources = sources.Select(context.Qa.ToDisplaySource).ToList();
        context.Progress.Report(new AgentStreamEvent(
            AgentStreamEventKind.QaSources,
            string.Empty,
            null,
            displaySources));
    }
}
