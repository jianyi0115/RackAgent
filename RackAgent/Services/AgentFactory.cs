using System.ClientModel;
using RackAgent.Models;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI;

namespace RackAgent.Services;

public sealed class AgentFactory : IAgentFactory
{
    private readonly ICredentialStore _credentials;
    private readonly IToolSetRegistry _toolRegistry;
    private readonly IToolConfirmationService _confirmation;

    public AgentFactory(ICredentialStore credentials, IToolSetRegistry toolRegistry, IToolConfirmationService confirmation)
    {
        _credentials = credentials;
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

        var apiKey = _credentials.GetApiKey(provider.Id);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException($"提供商「{provider.Name}」尚未配置 API Key，请在设置中填写。");
        }

        if (string.IsNullOrWhiteSpace(provider.BaseUrl) ||
            !Uri.TryCreate(provider.BaseUrl, UriKind.Absolute, out var endpoint))
        {
            throw new InvalidOperationException("BaseUrl 无效，请输入完整的接口地址（例如 https://api.openai.com/v1）。");
        }

        IChatClient chatClient = new OpenAIClient(
                new ApiKeyCredential(apiKey),
                new OpenAIClientOptions { Endpoint = endpoint })
            .GetChatClient(model.Id)
            .AsIChatClient();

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
