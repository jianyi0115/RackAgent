using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using RackAgent.KnowledgeQa.Prompts;
using RackAgent.Models;

namespace RackAgent.Services;

public sealed class AgentFactory : IAgentFactory
{
    private readonly IEnumerable<IChatClientFactory> _chatClientFactories;
    private readonly IToolSetRegistry _toolRegistry;
    private readonly IToolConfirmationService _confirmation;
    private readonly KnowledgeQaRuntimeFactory _qaRuntimeFactory;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<AgentFactory> _logger;

    public AgentFactory(
        IEnumerable<IChatClientFactory> chatClientFactories,
        IToolSetRegistry toolRegistry,
        IToolConfirmationService confirmation,
        KnowledgeQaRuntimeFactory qaRuntimeFactory,
        ILoggerFactory loggerFactory,
        ILogger<AgentFactory> logger)
    {
        _chatClientFactories = chatClientFactories;
        _toolRegistry = toolRegistry;
        _confirmation = confirmation;
        _qaRuntimeFactory = qaRuntimeFactory;
        _loggerFactory = loggerFactory;
        _logger = logger;
    }

    public async Task<AgentRuntime> CreateAsync(
        AppSettings settings,
        CancellationToken cancellationToken = default)
    {
        var reference = settings.DefaultModel;
        if (reference is null || reference.IsEmpty)
        {
            throw new InvalidOperationException("尚未配置默认模型，请先在设置中选择默认模型。");
        }

        var provider = settings.Providers.FirstOrDefault(
            p => string.Equals(p.Id, reference.ProviderId, StringComparison.OrdinalIgnoreCase));
        if (provider is null)
        {
            throw new InvalidOperationException("默认模型对应的提供商不存在，请先在设置中重新选择默认模型。");
        }

        var model = provider.Models.FirstOrDefault(
            m => string.Equals(m.Id, reference.ModelId, StringComparison.OrdinalIgnoreCase));
        if (model is null)
        {
            throw new InvalidOperationException("默认模型不存在，请先在设置中重新选择默认模型。");
        }

        var factory = _chatClientFactories.FirstOrDefault(f => f.Kind == provider.KindValue)
            ?? throw new InvalidOperationException($"不支持的提供商类型：{provider.Kind}。");

        var chatClient = await factory.CreateAsync(provider, model, cancellationToken);

        if (settings.KnowledgeQa.Enabled)
        {
            var qaOptions = settings.KnowledgeQa.Clone();
            qaOptions.Normalize();
            var validation = qaOptions.Validate();
            if (validation is not null)
            {
                throw new InvalidOperationException(validation);
            }

            var captionClient = await TryCreateCaptionClientAsync(settings, cancellationToken);
            var qaRuntime = await _qaRuntimeFactory.CreateAsync(chatClient, captionClient, settings, cancellationToken);

            // 1.29.0：TextSearchProvider 注入本轮缓存；过滤式 ChatHistoryProvider 阻止证据进入 SessionJson
            var providerOptions = new TextSearchProvider(
                (_, _) => Task.FromResult(qaRuntime.GetInjectedResults()),
                new TextSearchProviderOptions
                {
                    SearchTime = TextSearchProviderOptions.TextSearchBehavior.BeforeAIInvoke,
                    RecentMessageMemoryLimit = 0,
                    ContextPrompt = KnowledgeQaPrompts.ContextPrompt,
                    CitationsPrompt = KnowledgeQaPrompts.CitationsPrompt,
                },
                _loggerFactory);

            var history = new InMemoryChatHistoryProvider(new InMemoryChatHistoryProviderOptions
            {
                StorageInputRequestMessageFilter = QaHistoryFilters.RemoveInjectedContext,
            });

            var options = new ChatClientAgentOptions
            {
                Name = "RackAgent",
                ChatOptions = new ChatOptions { Instructions = KnowledgeQaPrompts.Instructions },
                ChatHistoryProvider = history,
                AIContextProviders = new AIContextProvider[] { providerOptions },
            };

            var qaAgent = chatClient.AsAIAgent(options);
            var qaSession = await qaAgent.CreateSessionAsync(cancellationToken);
            return new AgentRuntime(qaAgent, qaSession, qaRuntime);
        }

        _qaRuntimeFactory.ConfigureForNormalMode(chatClient, settings);

        var tools = new List<AITool>();
        foreach (var set in _toolRegistry.ToolSets)
        {
            if (!set.Enabled || set.Status != ToolSetStatus.Loaded)
            {
                continue;
            }

            foreach (var function in set.Functions)
            {
                tools.Add(set.RequireConfirmation
                    ? new ConfirmingAIFunction(function, _confirmation)
                    : function);
            }
        }

        var agent = chatClient.AsAIAgent(
            name: "RackAgent",
            instructions: settings.SystemPrompt,
            tools: tools);

        var session = await agent.CreateSessionAsync(cancellationToken);
        return new AgentRuntime(agent, session, null);
    }

    private async Task<IChatClient?> TryCreateCaptionClientAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        var captionReference = settings.KnowledgeQa.CaptionModel;
        if (captionReference is null || captionReference.IsEmpty)
        {
            return null;
        }

        var provider = settings.Providers.FirstOrDefault(
            p => string.Equals(p.Id, captionReference.ProviderId, StringComparison.OrdinalIgnoreCase));
        if (provider is null)
        {
            _logger.LogWarning("CaptionModel 对应的提供商不存在，已跳过图片 caption：{ProviderId}", captionReference.ProviderId);
            return null;
        }

        var model = provider.Models.FirstOrDefault(
            m => string.Equals(m.Id, captionReference.ModelId, StringComparison.OrdinalIgnoreCase));
        if (model is null)
        {
            _logger.LogWarning("CaptionModel 对应的模型不存在，已跳过图片 caption：{ModelId}", captionReference.ModelId);
            return null;
        }

        var factory = _chatClientFactories.FirstOrDefault(f => f.Kind == provider.KindValue);
        if (factory is null)
        {
            _logger.LogWarning("CaptionModel 的提供商类型不受支持，已跳过图片 caption：{Kind}", provider.Kind);
            return null;
        }

        try
        {
            return await factory.CreateAsync(provider, model, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // caption 失败不能阻断 Agent 构建/入库
            _logger.LogWarning(ex, "创建 CaptionModel 客户端失败，已跳过图片 caption");
            return null;
        }
    }
}
