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

        var rawChatClient = await factory.CreateAsync(provider, model, cancellationToken);
        var chatClient = new ThinkingChatClient(rawChatClient, provider, model, settings.EnableThinking);
        var debugEnabled = AgentDebugModeHelper.IsEnabled(settings.Debug);
        IChatClient effectiveClient = debugEnabled ? new RecordingChatClient(chatClient) : chatClient;

        if (settings.KnowledgeQa.Enabled)
        {
            var qaOptions = settings.KnowledgeQa.Clone();
            qaOptions.Normalize();
            var validation = qaOptions.Validate();
            if (validation is not null)
            {
                throw new InvalidOperationException(validation);
            }

            var captionClient = await TryCreateCaptionClientAsync(
                settings,
                rawChatClient,
                provider,
                model,
                cancellationToken);
            var navigationChatClient = await CreateRetrievalChatClientAsync(
                settings,
                rawChatClient,
                provider,
                model,
                factory,
                cancellationToken);
            if (debugEnabled)
            {
                navigationChatClient = new RecordingChatClient(navigationChatClient);
            }

            var qaRuntime = await _qaRuntimeFactory.CreateAsync(
                effectiveClient,
                navigationChatClient,
                captionClient,
                settings,
                cancellationToken);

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

            var qaAgent = effectiveClient.AsAIAgent(options);
            var qaSession = await qaAgent.CreateSessionAsync(cancellationToken);
            return new AgentRuntime(qaAgent, qaSession, qaRuntime);
        }

        var normalCaptionClient = await TryCreateCaptionClientAsync(
            settings,
            rawChatClient,
            provider,
            model,
            cancellationToken);
        _qaRuntimeFactory.ConfigureForNormalMode(effectiveClient, settings, normalCaptionClient);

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

        var agent = effectiveClient.AsAIAgent(
            name: "RackAgent",
            instructions: settings.SystemPrompt,
            tools: tools);

        var session = await agent.CreateSessionAsync(cancellationToken);
        return new AgentRuntime(agent, session, null);
    }

    private async Task<IChatClient?> TryCreateCaptionClientAsync(
        AppSettings settings,
        IChatClient rawDefaultChatClient,
        ModelProviderConfig defaultProvider,
        ModelConfig defaultModel,
        CancellationToken cancellationToken)
    {
        if (!settings.KnowledgeQa.EnableImageCaption)
        {
            return null;
        }

        var captionReference = settings.KnowledgeQa.CaptionModel;
        if (captionReference is null || captionReference.IsEmpty)
        {
            // 图片描述开启但未指定专用模型时复用全局默认模型；不支持图片输入的模型会在 caption 阶段失败并跳过。
            return new ThinkingChatClient(rawDefaultChatClient, defaultProvider, defaultModel, thinkingEnabled: false);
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
            var rawClient = await factory.CreateAsync(provider, model, cancellationToken);
            // 图片描述不需要思考，默认关闭
            return new ThinkingChatClient(rawClient, provider, model, thinkingEnabled: false);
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

    /// <summary>
    /// 创建知识库读取/导航客户端：优先使用配置的 RetrievalModel，未配置或解析失败时回退到默认模型；
    /// 思考开关独立使用 KnowledgeQa.RetrievalModelEnableThinking（默认关闭）。
    /// </summary>
    private async Task<IChatClient> CreateRetrievalChatClientAsync(
        AppSettings settings,
        IChatClient rawDefaultChatClient,
        ModelProviderConfig defaultProvider,
        ModelConfig defaultModel,
        IChatClientFactory defaultFactory,
        CancellationToken cancellationToken)
    {
        var reference = settings.KnowledgeQa.RetrievalModel;
        var thinkingEnabled = settings.KnowledgeQa.RetrievalModelEnableThinking;
        if (reference is null || reference.IsEmpty)
        {
            return new ThinkingChatClient(rawDefaultChatClient, defaultProvider, defaultModel, thinkingEnabled);
        }

        var provider = settings.Providers.FirstOrDefault(
            p => string.Equals(p.Id, reference.ProviderId, StringComparison.OrdinalIgnoreCase));
        if (provider is null)
        {
            _logger.LogWarning(
                "知识库读取模型对应的提供商不存在，回退到默认模型：{ProviderId}",
                reference.ProviderId);
            return new ThinkingChatClient(rawDefaultChatClient, defaultProvider, defaultModel, thinkingEnabled);
        }

        var model = provider.Models.FirstOrDefault(
            m => string.Equals(m.Id, reference.ModelId, StringComparison.OrdinalIgnoreCase));
        if (model is null)
        {
            _logger.LogWarning(
                "知识库读取模型对应的模型不存在，回退到默认模型：{ModelId}",
                reference.ModelId);
            return new ThinkingChatClient(rawDefaultChatClient, defaultProvider, defaultModel, thinkingEnabled);
        }

        var factory = _chatClientFactories.FirstOrDefault(f => f.Kind == provider.KindValue);
        if (factory is null)
        {
            _logger.LogWarning(
                "知识库读取模型的提供商类型不受支持，回退到默认模型：{Kind}",
                provider.Kind);
            return new ThinkingChatClient(rawDefaultChatClient, defaultProvider, defaultModel, thinkingEnabled);
        }

        try
        {
            var rawRetrievalClient = factory.CreateAsync(provider, model, cancellationToken);
            return new ThinkingChatClient(
                await rawRetrievalClient,
                provider,
                model,
                thinkingEnabled);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "创建知识库读取模型客户端失败，回退到默认模型");
            return new ThinkingChatClient(rawDefaultChatClient, defaultProvider, defaultModel, thinkingEnabled);
        }
    }
}
