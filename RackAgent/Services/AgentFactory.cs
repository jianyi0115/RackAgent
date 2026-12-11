using RackAgent.Models;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace RackAgent.Services;

public sealed class AgentFactory : IAgentFactory
{
    private readonly IEnumerable<IChatClientFactory> _chatClientFactories;
    private readonly IToolSetRegistry _toolRegistry;
    private readonly IToolConfirmationService _confirmation;

    public AgentFactory(
        IEnumerable<IChatClientFactory> chatClientFactories,
        IToolSetRegistry toolRegistry,
        IToolConfirmationService confirmation)
    {
        _chatClientFactories = chatClientFactories;
        _toolRegistry = toolRegistry;
        _confirmation = confirmation;
    }

    public async Task<(AIAgent Agent, AgentSession Session)> CreateAsync(
        AppSettings settings,
        CancellationToken cancellationToken = default)
    {
        var reference = settings.DefaultModel;
        if (reference is null || reference.IsEmpty)
        {
            throw new InvalidOperationException("尚未配置默认模型，请在设置中选择默认模型。");
        }

        var provider = settings.Providers.FirstOrDefault(
            p => string.Equals(p.Id, reference.ProviderId, StringComparison.OrdinalIgnoreCase));
        if (provider is null)
        {
            throw new InvalidOperationException("默认模型对应的提供商不存在，请在设置中重新选择默认模型。");
        }

        var model = provider.Models.FirstOrDefault(
            m => string.Equals(m.Id, reference.ModelId, StringComparison.OrdinalIgnoreCase));
        if (model is null)
        {
            throw new InvalidOperationException("默认模型不存在，请在设置中重新选择默认模型。");
        }

        var factory = _chatClientFactories.FirstOrDefault(f => f.Kind == provider.KindValue)
            ?? throw new InvalidOperationException($"不支持的提供商类型：「{provider.Kind}」。");

        var chatClient = await factory.CreateAsync(provider, model, cancellationToken);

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
        return (agent, session);
    }
}
