using CommunityToolkit.Mvvm.ComponentModel;
using RackAgent.Models;

namespace RackAgent.ViewModels;

public partial class ModelItemViewModel : ObservableObject
{
    public ModelItemViewModel(string modelName, string? displayName = null)
    {
        this.modelName = modelName;
        this.displayName = displayName;
    }

    [ObservableProperty]
    private string modelName;

    [ObservableProperty]
    private string? displayName;

    /// <summary>该模型的输出 token 上限；为空时使用全局设置。</summary>
    public int? MaxOutputTokens { get; set; }

    /// <summary>是否支持 temperature；为空时按模型名启发式判定。</summary>
    public bool? SupportsTemperature { get; set; }

    public bool? SupportsTools { get; set; }

    public ModelConfig ToConfig() => new()
    {
        Id = ModelName.Trim(),
        DisplayName = string.IsNullOrWhiteSpace(DisplayName) ? null : DisplayName.Trim(),
        MaxOutputTokens = MaxOutputTokens,
        SupportsTemperature = SupportsTemperature,
        SupportsTools = SupportsTools,
    };
}
