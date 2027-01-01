using System.ClientModel;
using RackAgent.Models;
using Microsoft.Extensions.AI;
using OpenAI;

namespace RackAgent.Services;

/// <summary>
/// OpenAI 协议家族：一个 Base URL + 一个 Bearer 凭证。
/// 子类只决定用哪种端点（Chat Completions / Responses）。
/// </summary>
public abstract class OpenAiProtocolChatClientFactory : IChatClientFactory
{
    private readonly ICredentialStore _credentials;

    protected OpenAiProtocolChatClientFactory(ICredentialStore credentials)
    {
        _credentials = credentials;
    }

    public abstract ProviderKind Kind { get; }

    /// <summary>用已认证的客户端构造 <see cref="IChatClient"/>。</summary>
    protected abstract IChatClient CreateChatClient(OpenAIClient client, string modelId);

    public Task<IChatClient> CreateAsync(
        ModelProviderConfig provider,
        ModelConfig model,
        CancellationToken cancellationToken = default)
    {
        var apiKey = _credentials.GetApiKey(provider.Id);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException(
                $"提供商「{provider.Name}」尚未配置 API Key，请在设置中填写。");
        }

        if (string.IsNullOrWhiteSpace(provider.BaseUrl) ||
            !Uri.TryCreate(provider.BaseUrl.Trim(), UriKind.Absolute, out var endpoint))
        {
            throw new InvalidOperationException("BaseUrl 无效，请输入完整的接口地址（例如 https://api.openai.com/v1）。");
        }

        var client = new OpenAIClient(
            new ApiKeyCredential(apiKey),
            new OpenAIClientOptions { Endpoint = endpoint });

        return Task.FromResult(CreateChatClient(client, model.Id));
    }
}

/// <summary>Chat Completions 端点。</summary>
public sealed class OpenAICompatibleChatClientFactory : OpenAiProtocolChatClientFactory
{
    public OpenAICompatibleChatClientFactory(ICredentialStore credentials)
        : base(credentials)
    {
    }

    public override ProviderKind Kind => ProviderKind.OpenAICompatible;

    protected override IChatClient CreateChatClient(OpenAIClient client, string modelId) =>
        client.GetChatClient(modelId).AsIChatClient();
}

/// <summary>
/// Responses 端点。Copilot 的新模型、OpenAI 的新模型只提供这个端点。
/// </summary>
public sealed class OpenAIResponsesChatClientFactory : OpenAiProtocolChatClientFactory
{
    public OpenAIResponsesChatClientFactory(ICredentialStore credentials)
        : base(credentials)
    {
    }

    public override ProviderKind Kind => ProviderKind.OpenAIResponses;

    // Responses 相关的 OpenAI 客户端 API 在当前版本仍标记为实验性（OPENAI001）。
    // 这是触达 /responses 端点的唯一入口，且是 Copilot 新模型与 OpenAI 新模型的必经之路；
    // 升级 OpenAI / Microsoft.Extensions.AI.OpenAI 时应重新评估该告警。
#pragma warning disable OPENAI001
    protected override IChatClient CreateChatClient(OpenAIClient client, string modelId) =>
        client.GetResponsesClient().AsIChatClient(modelId);
#pragma warning restore OPENAI001
}
