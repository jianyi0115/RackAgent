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

    public ModelConfig ToConfig() => new()
    {
        Id = ModelName.Trim(),
        DisplayName = string.IsNullOrWhiteSpace(DisplayName) ? null : DisplayName.Trim(),
    };
}
