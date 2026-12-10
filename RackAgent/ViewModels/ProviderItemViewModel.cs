using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RackAgent.Models;

namespace RackAgent.ViewModels;

public partial class ProviderItemViewModel : ObservableObject
{
    public ProviderItemViewModel()
    {
        Id = Guid.NewGuid().ToString("N");
        name = "新提供商";
        baseUrl = string.Empty;
    }

    public ProviderItemViewModel(ModelProviderConfig config, bool hasExistingKey)
    {
        Id = config.Id;
        name = config.Name;
        baseUrl = config.BaseUrl;
        this.hasExistingKey = hasExistingKey;

        foreach (var model in config.Models)
        {
            Models.Add(new ModelItemViewModel(model.Id, model.DisplayName));
        }
    }

    public string Id { get; }

    [ObservableProperty]
    private string name;

    [ObservableProperty]
    private string baseUrl;

    [ObservableProperty]
    private string apiKey = string.Empty;

    [ObservableProperty]
    private bool hasExistingKey;

    public ObservableCollection<ModelItemViewModel> Models { get; } = new();

    [RelayCommand]
    public void AddModel() => Models.Add(new ModelItemViewModel(string.Empty));

    [RelayCommand]
    private void RemoveModel(ModelItemViewModel? model)
    {
        if (model is not null)
        {
            Models.Remove(model);
        }
    }

    public ModelProviderConfig ToConfig() => new()
    {
        Id = Id,
        Name = Name.Trim(),
        BaseUrl = BaseUrl.Trim(),
        Models = Models
            .Where(model => !string.IsNullOrWhiteSpace(model.ModelName))
            .Select(model => model.ToConfig())
            .ToList(),
    };
}
