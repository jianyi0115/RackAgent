using RackAgent.Models;

namespace RackAgent.ViewModels;

/// <summary>提供商类型下拉的选项。</summary>
public sealed record ProviderKindItem(string Value, string Label)
{
    public static IReadOnlyList<ProviderKindItem> All { get; } = new[]
    {
        new ProviderKindItem(ProviderKinds.OpenAiCompatible, "OpenAI 兼容（Chat）"),
        new ProviderKindItem(ProviderKinds.OpenAiResponses, "OpenAI 兼容（Responses）"),
    };

    public static ProviderKindItem FromValue(string? value) =>
        All.FirstOrDefault(item => item.Value == ProviderKinds.Normalize(value)) ?? All[0];
}
