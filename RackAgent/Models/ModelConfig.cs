namespace RackAgent.Models;

public sealed class ModelConfig
{
    public required string Id { get; set; }

    public string? DisplayName { get; set; }

    /// <summary>该模型的输出 token 上限；为空时使用全局设置。</summary>
    public int? MaxOutputTokens { get; set; }

    /// <summary>是否支持 temperature；为空时按模型名启发式判定。</summary>
    public bool? SupportsTemperature { get; set; }

    /// <summary>是否支持工具调用；为空表示未知。</summary>
    public bool? SupportsTools { get; set; }

    public ModelConfig Clone() => new()
    {
        Id = Id,
        DisplayName = DisplayName,
        MaxOutputTokens = MaxOutputTokens,
        SupportsTemperature = SupportsTemperature,
        SupportsTools = SupportsTools,
    };
}
