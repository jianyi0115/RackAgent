using RackAgent.Models;
using Microsoft.Extensions.AI;

namespace RackAgent.Services;

/// <summary>
/// 按模型能力收敛发给服务端的请求参数。
/// 推理模型（o1/o3/o4/gpt-5 系）不接受 temperature，带上会直接 400。
/// </summary>
public static class ModelCapabilities
{
    private static readonly string[] ReasoningPrefixes = { "o1", "o3", "o4", "gpt-5", "gpt5" };

    public static bool SupportsTemperature(ModelConfig? model) =>
        model?.SupportsTemperature ?? !IsReasoningModel(model?.Id);

    /// <summary>按模型配置收敛一份运行参数；未配置的模型不受影响。</summary>
    public static ChatOptions Build(ChatOptions source, ModelConfig? model)
    {
        var options = source.Clone();

        if (model is null)
        {
            return options;
        }

        if (!SupportsTemperature(model))
        {
            options.Temperature = null;
        }

        if (model.MaxOutputTokens is > 0 and var maxOutputTokens)
        {
            options.MaxOutputTokens = maxOutputTokens;
        }

        return options;
    }

    /// <summary>
    /// 模型名启发式判定（仅在配置未显式给出 <see cref="ModelConfig.SupportsTemperature"/> 时使用）。
    /// <list type="bullet">
    /// <item>o1 / o3 / o4 系：推理模型。</item>
    /// <item>gpt-5 及以上（gpt-5.x、gpt-6.1-sol、gpt-6.2-astra…）：一律视为不接受 temperature。
    /// Copilot 的实测结果是 <c>Unsupported parameter: 'temperature'</c>，gpt-4.1 及更早仍然接受。</item>
    /// <item>可能带 <c>owner/</c> 前缀（如 <c>openai/o4-mini</c>），先取最后一段。</item>
    /// </list>
    /// </summary>
    public static bool IsReasoningModel(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return false;
        }

        var id = modelId.Trim().ToLowerInvariant();
        var separator = id.LastIndexOf('/');
        if (separator >= 0 && separator < id.Length - 1)
        {
            id = id[(separator + 1)..];
        }

        foreach (var prefix in ReasoningPrefixes)
        {
            if (id.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        // gpt-<major>：主版本 >= 5 的都不接受 temperature。
        if (id.StartsWith("gpt-", StringComparison.Ordinal))
        {
            var digits = new string(id[4..].TakeWhile(char.IsDigit).ToArray());
            if (digits.Length > 0 && int.TryParse(digits, out var major) && major >= 5)
            {
                return true;
            }
        }

        return false;
    }
}
