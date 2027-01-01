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
        kind = ProviderKinds.OpenAiCompatible;
    }

    public ProviderItemViewModel(ModelProviderConfig config, bool hasExistingKey)
    {
        Id = config.Id;
        name = config.Name;
        baseUrl = config.BaseUrl;
        kind = ProviderKinds.Normalize(config.Kind);
        this.hasExistingKey = hasExistingKey;

        foreach (var model in config.Models)
        {
            Models.Add(new ModelItemViewModel(model.Id, model.DisplayName)
            {
                MaxOutputTokens = model.MaxOutputTokens,
                SupportsTemperature = model.SupportsTemperature,
                SupportsTools = model.SupportsTools,
            });
        }
    }

    public string Id { get; }

    [ObservableProperty]
    private string name;

    [ObservableProperty]
    private string baseUrl;

    /// <summary>接入方式（见 <see cref="ProviderKinds"/>）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsResponses))]
    [NotifyPropertyChangedFor(nameof(BaseUrlHint))]
    [NotifyPropertyChangedFor(nameof(KindLabel))]
    private string kind;

    public IReadOnlyList<ProviderKindItem> KindOptions => ProviderKindItem.All;

    public bool IsResponses => ProviderKinds.Parse(Kind) == ProviderKind.OpenAIResponses;

    public string KindLabel => ProviderKindItem.FromValue(Kind).Label;

    public string BaseUrlHint => IsResponses
        ? "响应式端点，例如 http://127.0.0.1:15721/v1（Copilot 新模型、OpenAI 新模型只支持 Responses）"
        : "例如 https://api.openai.com/v1";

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

    /// <summary>
    /// 用服务端返回的清单重建模型列表：返回的条目覆盖同名项，用户手工添加但未出现在返回里的条目保留。
    /// </summary>
    public void ApplyFetchedModels(IReadOnlyList<ModelCatalogEntry> fetched)
    {
        var fetchedIds = new HashSet<string>(fetched.Select(model => model.Id), StringComparer.OrdinalIgnoreCase);

        var merged = fetched
            .Select(model => new ModelItemViewModel(model.Id, model.DisplayName)
            {
                MaxOutputTokens = model.MaxOutputTokens,
                // 服务端一般不报 temperature 支持情况，留空走模型名启发式（见 ModelCapabilities）。
                SupportsTools = model.SupportsTools,
            })
            .ToList();

        foreach (var manual in Models.Where(model =>
                     !string.IsNullOrWhiteSpace(model.ModelName) &&
                     !fetchedIds.Contains(model.ModelName.Trim())))
        {
            merged.Add(manual);
        }

        Models.Clear();
        foreach (var model in merged)
        {
            Models.Add(model);
        }
    }

    public ModelProviderConfig ToConfig() => new()
    {
        Id = Id,
        Name = Name.Trim(),
        BaseUrl = BaseUrl.Trim(),
        Kind = ProviderKinds.Normalize(Kind),
        Models = Models
            .Where(model => !string.IsNullOrWhiteSpace(model.ModelName))
            .Select(model => model.ToConfig())
            .ToList(),
    };
}
