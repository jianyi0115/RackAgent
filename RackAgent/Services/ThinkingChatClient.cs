using Microsoft.Extensions.AI;
using RackAgent.Models;
using ChatCompletionOptions = OpenAI.Chat.ChatCompletionOptions;

namespace RackAgent.Services;

/// <summary>
/// 根据提供商/模型决定是否注入思考参数。模型思考参数按以下规则适配：
/// DeepSeek 通过原始请求体补充 thinking；OpenAI 推理模型走标准 Reasoning 选项；其他模型不添加参数。
/// </summary>
public static class ModelThinking
{
    /// <summary>
    /// 判断是否 DeepSeek 提供商/模型：BaseUrl host、提供商 Id/Name 或模型 Id 含 deepseek（忽略大小写）。
    /// </summary>
    public static bool IsDeepSeekProvider(ModelProviderConfig provider, ModelConfig model)
    {
        if (provider is not null)
        {
            if (provider.Id?.Contains("deepseek", StringComparison.OrdinalIgnoreCase) == true ||
                provider.Name?.Contains("deepseek", StringComparison.OrdinalIgnoreCase) == true)
            {
                return true;
            }

            if (Uri.TryCreate(provider.BaseUrl?.Trim(), UriKind.Absolute, out var endpoint) &&
                endpoint.Host.Contains("deepseek", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return model?.Id?.Contains("deepseek", StringComparison.OrdinalIgnoreCase) == true;
    }

    /// <summary>
    /// 返回应用了思考开关的 ChatOptions；模型不支持思考参数时不修改并返回原 options。
    /// </summary>
    public static ChatOptions? Apply(
        ChatOptions? options,
        ModelProviderConfig provider,
        ModelConfig model,
        bool thinkingEnabled)
    {
        if (IsDeepSeekProvider(provider, model))
        {
            return ApplyDeepSeek(options, thinkingEnabled);
        }

        if (!ModelCapabilities.IsReasoningModel(model?.Id))
        {
            // 非推理模型不支持思考参数，发送上去可能直接 400。
            return options;
        }

        return ApplyReasoningEffort(options, thinkingEnabled);
    }

    /// <summary>
    /// DeepSeek：通过 ChatOptions.RawRepresentationFactory 在 OpenAI 原始选项中写入 thinking 字段。
    /// </summary>
    private static ChatOptions ApplyDeepSeek(ChatOptions? options, bool thinkingEnabled)
    {
        var cloned = (options ?? new ChatOptions()).Clone();
        var existingFactory = cloned.RawRepresentationFactory;

        cloned.RawRepresentationFactory = client =>
        {
            // 先调用调用方自己的工厂，能复用就复用，否则新建。
            var raw = existingFactory?.Invoke(client);
            var completionOptions = raw as ChatCompletionOptions ?? new ChatCompletionOptions();

#pragma warning disable SCME0001
            completionOptions.Patch.Set(
                "$.thinking"u8,
                BinaryData.FromObjectAsJson(new { type = thinkingEnabled ? "enabled" : "disabled" }));
#pragma warning restore SCME0001

            return completionOptions;
        };

        return cloned;
    }

    /// <summary>
    /// 非 DeepSeek 推理模型：使用标准 Reasoning 选项设置 Effort，并保留原 Reasoning 其他属性。
    /// </summary>
    private static ChatOptions ApplyReasoningEffort(ChatOptions? options, bool thinkingEnabled)
    {
        var cloned = (options ?? new ChatOptions()).Clone();

        // ChatOptions.Clone 是浅拷贝，重建 ReasoningOptions，避免修改调用方原对象。
        var existingReasoning = cloned.Reasoning;
        cloned.Reasoning = new ReasoningOptions
        {
            Effort = thinkingEnabled ? ReasoningEffort.Medium : ReasoningEffort.None,
            Output = existingReasoning?.Output,
        };

        return cloned;
    }
}

/// <summary>
/// 透明包装 IChatClient，每次调用前统一注入思考参数。
/// </summary>
public sealed class ThinkingChatClient : IChatClient
{
    private readonly IChatClient _inner;
    private readonly ModelProviderConfig _provider;
    private readonly ModelConfig _model;
    private readonly bool _thinkingEnabled;

    public ThinkingChatClient(
        IChatClient inner,
        ModelProviderConfig provider,
        ModelConfig model,
        bool thinkingEnabled)
    {
        _inner = inner;
        _provider = provider;
        _model = model;
        _thinkingEnabled = thinkingEnabled;
    }

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var effectiveOptions = ModelThinking.Apply(options, _provider, _model, _thinkingEnabled);
        return _inner.GetResponseAsync(messages, effectiveOptions, cancellationToken);
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var effectiveOptions = ModelThinking.Apply(options, _provider, _model, _thinkingEnabled);
        return _inner.GetStreamingResponseAsync(messages, effectiveOptions, cancellationToken);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        _inner.GetService(serviceType, serviceKey);

    public void Dispose() => _inner.Dispose();
}
