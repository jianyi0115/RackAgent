namespace RackAgent.Models;

/// <summary>
/// 模型提供商的接入方式。
/// 目前两种都是 OpenAI 协议家族，区别只在端点：Chat Completions 与 Responses。
/// 新模型（Copilot 的 GPT-6 / MAI 系列、OpenAI 新模型）普遍只支持 Responses。
/// </summary>
public enum ProviderKind
{
    /// <summary>OpenAI 兼容服务的 <c>/chat/completions</c>（Ollama / vLLM / 多数自建网关）。</summary>
    OpenAICompatible = 0,

    /// <summary>OpenAI Responses 协议 <c>/responses</c>（Copilot 新模型、OpenAI 新模型）。</summary>
    OpenAIResponses = 1,
}

/// <summary>
/// 提供商类型的字符串常量与容错解析。
/// 配置里存字符串：未知或历史取值只会降级为默认类型，不会让整份设置反序列化失败。
/// </summary>
public static class ProviderKinds
{
    public const string OpenAiCompatible = "openai-compatible";

    public const string OpenAiResponses = "openai-responses";

    public static ProviderKind Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        OpenAiResponses => ProviderKind.OpenAIResponses,
        _ => ProviderKind.OpenAICompatible,
    };

    public static string ToWireValue(ProviderKind kind) => kind switch
    {
        ProviderKind.OpenAIResponses => OpenAiResponses,
        _ => OpenAiCompatible,
    };

    /// <summary>把配置里的任意取值归一化为合法字符串。</summary>
    public static string Normalize(string? value) => ToWireValue(Parse(value));
}
