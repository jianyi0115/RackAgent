using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RackAgent.KnowledgeQa;
using RackAgent.Models;
using RackAgent.Services;

namespace RackAgent.ViewModels;

public sealed record KnowledgeStorageTypeOption(string Value, string Label);

public sealed record KnowledgeQaModeOption(string Value, string Label, string Description);

public partial class SettingsViewModel : ObservableObject
{
    private readonly ISettingsStore _settingsStore;
    private readonly ICredentialStore _credentialStore;
    private readonly IToolSetRegistry _toolSetRegistry;
    private readonly IAgentService _agentService;
    private readonly IModelCatalogService _modelCatalogService;
    private readonly IKnowledgeQaLibrary? _knowledgeQaLibrary;
    private readonly IDialogService? _dialogService;
    private readonly HashSet<string> _loadedProviderIds = new(StringComparer.OrdinalIgnoreCase);
    private KnowledgeQaOptions _knowledgeQa = new();
    private AgentDebugOptions _debug = new();
    private ModelReference? _unresolvedCaptionReference;

    public SettingsViewModel(
        ISettingsStore settingsStore,
        ICredentialStore credentialStore,
        IToolSetRegistry toolSetRegistry,
        IAgentService agentService,
        IModelCatalogService modelCatalogService,
        IKnowledgeQaLibrary? knowledgeQaLibrary = null,
        IDialogService? dialogService = null)
    {
        _settingsStore = settingsStore;
        _credentialStore = credentialStore;
        _toolSetRegistry = toolSetRegistry;
        _agentService = agentService;
        _modelCatalogService = modelCatalogService;
        _knowledgeQaLibrary = knowledgeQaLibrary;
        _dialogService = dialogService;
    }

    public ObservableCollection<ToolSetItemViewModel> ToolSets { get; } = new();

    public ObservableCollection<ProviderItemViewModel> Providers { get; } = new();

    [ObservableProperty]
    private ProviderItemViewModel? selectedDefaultProvider;

    [ObservableProperty]
    private ModelItemViewModel? selectedDefaultModel;

    [ObservableProperty]
    private string systemPrompt = string.Empty;

    [ObservableProperty]
    private double temperature;

    [ObservableProperty]
    private int maxOutputTokens;

    [ObservableProperty]
    private bool enableThinking;

    [ObservableProperty]
    private string statusMessage = string.Empty;

    [ObservableProperty]
    private bool debugEnabled;

    [ObservableProperty]
    private int maxTracesInMemory;

    [ObservableProperty]
    private int maxCapturedTextChars;

    [ObservableProperty]
    private bool knowledgeQaEnabled;

    [ObservableProperty]
    private string knowledgeQaPath = string.Empty;

    public IReadOnlyList<KnowledgeStorageTypeOption> StorageTypeOptions { get; } = new[]
    {
        new KnowledgeStorageTypeOption(KnowledgeQaOptions.StorageJson, "json（仅 JSON 基础层）"),
        new KnowledgeStorageTypeOption(KnowledgeQaOptions.StorageSqlite, "sqlite（JSON + SQLite 索引）"),
        new KnowledgeStorageTypeOption(KnowledgeQaOptions.StorageSqliteBm25, "sqlite_bm25（JSON + SQLite + FTS5 BM25）"),
    };

    public IReadOnlyList<KnowledgeQaModeOption> ApplicationModeOptions { get; } = new[]
    {
        new KnowledgeQaModeOption(
            KnowledgeQaOptions.ModeFixedPipeline,
            "固定流水线（当前）",
            "单次检索并注入证据；零命中固定拒答，不挂载通用工具，证据约束严格。"),
        new KnowledgeQaModeOption(
            KnowledgeQaOptions.ModeConversational,
            "多轮编排",
            "支持多轮查询理解、证据复用、有界补充检索和澄清；不挂载通用工具，证据约束严格。"),
        new KnowledgeQaModeOption(
            KnowledgeQaOptions.ModeToolCalling,
            "通用工具调用",
            "挂载已启用通用工具，知识库查询作为一个只读工具；允许模型使用通用工具与模型知识，证据约束较弱。"),
    };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KnowledgeQaModeDescription))]
    private string knowledgeQaApplicationMode = KnowledgeQaOptions.ModeFixedPipeline;

    public string KnowledgeQaModeDescription =>
        ApplicationModeOptions.FirstOrDefault(option =>
            string.Equals(option.Value, KnowledgeQaApplicationMode, StringComparison.OrdinalIgnoreCase))?.Description
        ?? string.Empty;

    [ObservableProperty]
    private string knowledgeQaStorageType = KnowledgeQaOptions.StorageJson;

    [ObservableProperty]
    private string knowledgeQaStatusSummary = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRetrievalModelSelectionEnabled))]
    private bool useDefaultRetrievalModel = true;

    [ObservableProperty]
    private ProviderItemViewModel? selectedRetrievalProvider;

    [ObservableProperty]
    private ModelItemViewModel? selectedRetrievalModel;

    [ObservableProperty]
    private bool retrievalModelEnableThinking;

    public bool IsRetrievalModelSelectionEnabled => !UseDefaultRetrievalModel;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCaptionModelSelectionEnabled))]
    private bool imageCaptionEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCaptionModelSelectionEnabled))]
    private bool useDefaultCaptionModel = true;

    [ObservableProperty]
    private ProviderItemViewModel? selectedCaptionProvider;

    [ObservableProperty]
    private ModelItemViewModel? selectedCaptionModel;

    public bool IsCaptionModelSelectionEnabled => ImageCaptionEnabled && !UseDefaultCaptionModel;

    [ObservableProperty]
    private int knowledgeQaTopKChapters = 3;

    [ObservableProperty]
    private int knowledgeQaMaxCandidateDocs = 3;

    [ObservableProperty]
    private int knowledgeQaMaxNavigationDepth = 4;

    [ObservableProperty]
    private int knowledgeQaMaxNodesPerLevel = 24;

    [ObservableProperty]
    private int knowledgeQaRecentTurns;

    [ObservableProperty]
    private int knowledgeQaMinImageSide = 80;

    [ObservableProperty]
    private bool knowledgeQaRenderPageImages;

    [ObservableProperty]
    private string knowledgeQaModuleFilter = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ReindexKnowledgeQaCommand))]
    private bool isReindexing;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(FetchModelsCommand))]
    private bool isFetchingModels;

    public event Action<bool>? RequestClose;

    public void Load()
    {
        var settings = _settingsStore.Load();
        SystemPrompt = settings.SystemPrompt;
        Temperature = settings.Temperature;
        MaxOutputTokens = settings.MaxOutputTokens;
        EnableThinking = settings.EnableThinking;
        StatusMessage = string.Empty;
        _debug = settings.Debug.Clone();
        DebugEnabled = _debug.Enabled;
        MaxTracesInMemory = _debug.MaxTracesInMemory;
        MaxCapturedTextChars = _debug.MaxCapturedTextChars;
        _knowledgeQa = settings.KnowledgeQa.Clone();
        KnowledgeQaEnabled = _knowledgeQa.Enabled;
        KnowledgeQaApplicationMode = string.IsNullOrWhiteSpace(_knowledgeQa.ApplicationMode)
            ? KnowledgeQaOptions.ModeFixedPipeline
            : _knowledgeQa.ApplicationMode;
        KnowledgeQaStorageType = _knowledgeQa.StorageType;
        KnowledgeQaTopKChapters = _knowledgeQa.TopKChapters;
        KnowledgeQaMaxCandidateDocs = _knowledgeQa.MaxCandidateDocs;
        KnowledgeQaMaxNavigationDepth = _knowledgeQa.MaxNavigationDepth;
        KnowledgeQaMaxNodesPerLevel = _knowledgeQa.MaxNodesPerLevel;
        KnowledgeQaRecentTurns = _knowledgeQa.RecentTurns;
        KnowledgeQaMinImageSide = _knowledgeQa.MinImageSide;
        KnowledgeQaRenderPageImages = _knowledgeQa.RenderPageImages;
        KnowledgeQaModuleFilter = _knowledgeQa.ModuleFilter ?? string.Empty;
        RefreshKnowledgeQaStatus();

        _loadedProviderIds.Clear();
        Providers.Clear();
        foreach (var provider in settings.Providers)
        {
            _loadedProviderIds.Add(provider.Id);
            Providers.Add(new ProviderItemViewModel(provider, _credentialStore.HasApiKey(provider.Id)));
        }

        var defaultReference = settings.DefaultModel;
        SelectedDefaultProvider = defaultReference is null
            ? Providers.FirstOrDefault()
            : Providers.FirstOrDefault(
                p => string.Equals(p.Id, defaultReference.ProviderId, StringComparison.OrdinalIgnoreCase));

        SelectedDefaultModel = SelectedDefaultProvider is null
            ? null
            : defaultReference is null
                ? SelectedDefaultProvider.Models.FirstOrDefault()
                : SelectedDefaultProvider.Models.FirstOrDefault(
                    m => string.Equals(m.ModelName, defaultReference.ModelId, StringComparison.OrdinalIgnoreCase))
                  ?? SelectedDefaultProvider.Models.FirstOrDefault();

        RetrievalModelEnableThinking = _knowledgeQa.RetrievalModelEnableThinking;
        var retrievalReference = _knowledgeQa.RetrievalModel;
        var retrievalProvider = retrievalReference is null || retrievalReference.IsEmpty
            ? null
            : Providers.FirstOrDefault(
                p => string.Equals(p.Id, retrievalReference.ProviderId, StringComparison.OrdinalIgnoreCase));
        var retrievalModel = retrievalProvider?.Models.FirstOrDefault(
            m => string.Equals(m.ModelName, retrievalReference!.ModelId, StringComparison.OrdinalIgnoreCase));
        if (retrievalProvider is not null && retrievalModel is not null)
        {
            UseDefaultRetrievalModel = false;
            SelectedRetrievalProvider = retrievalProvider;
            SelectedRetrievalModel = retrievalModel;
        }
        else
        {
            UseDefaultRetrievalModel = true;
            SelectedRetrievalProvider = null;
            SelectedRetrievalModel = null;
        }

        ImageCaptionEnabled = _knowledgeQa.EnableImageCaption ||
                              _knowledgeQa.CaptionModel is { IsEmpty: false };
        var captionReference = _knowledgeQa.CaptionModel;
        var captionProvider = captionReference is null || captionReference.IsEmpty
            ? null
            : Providers.FirstOrDefault(
                p => string.Equals(p.Id, captionReference.ProviderId, StringComparison.OrdinalIgnoreCase));
        var captionModel = captionProvider?.Models.FirstOrDefault(
            m => string.Equals(m.ModelName, captionReference!.ModelId, StringComparison.OrdinalIgnoreCase));
        _unresolvedCaptionReference = null;
        if (captionProvider is not null && captionModel is not null)
        {
            UseDefaultCaptionModel = false;
            SelectedCaptionProvider = captionProvider;
            SelectedCaptionModel = captionModel;
        }
        else if (captionReference is { IsEmpty: false })
        {
            // 手工配置的模型引用当前不在提供商列表中：保留原值，避免仅修改其他设置时被清空。
            UseDefaultCaptionModel = false;
            SelectedCaptionProvider = captionProvider;
            SelectedCaptionModel = null;
            _unresolvedCaptionReference = captionReference.Clone();
        }
        else
        {
            UseDefaultCaptionModel = true;
            SelectedCaptionProvider = null;
            SelectedCaptionModel = null;
        }

        ToolSets.Clear();
        foreach (var descriptor in _toolSetRegistry.ToolSets)
        {
            ToolSets.Add(new ToolSetItemViewModel(descriptor));
        }
    }

    partial void OnSelectedDefaultProviderChanged(ProviderItemViewModel? value)
    {
        if (value is null)
        {
            SelectedDefaultModel = null;
            return;
        }

        if (SelectedDefaultModel is null || !value.Models.Contains(SelectedDefaultModel))
        {
            SelectedDefaultModel = value.Models.FirstOrDefault();
        }
    }

    partial void OnUseDefaultRetrievalModelChanged(bool value)
    {
        if (value)
        {
            return;
        }

        if (SelectedRetrievalProvider is null)
        {
            SelectedRetrievalProvider = Providers.FirstOrDefault();
        }
        else if (SelectedRetrievalModel is null || !SelectedRetrievalProvider.Models.Contains(SelectedRetrievalModel))
        {
            SelectedRetrievalModel = SelectedRetrievalProvider.Models.FirstOrDefault();
        }
    }

    partial void OnSelectedRetrievalProviderChanged(ProviderItemViewModel? value)
    {
        if (value is null)
        {
            SelectedRetrievalModel = null;
            return;
        }

        if (SelectedRetrievalModel is null || !value.Models.Contains(SelectedRetrievalModel))
        {
            SelectedRetrievalModel = value.Models.FirstOrDefault();
        }
    }

    partial void OnUseDefaultCaptionModelChanged(bool value)
    {
        if (value || !ImageCaptionEnabled)
        {
            return;
        }

        if (SelectedCaptionProvider is null)
        {
            SelectedCaptionProvider = Providers.FirstOrDefault();
        }
        else if (SelectedCaptionModel is null || !SelectedCaptionProvider.Models.Contains(SelectedCaptionModel))
        {
            SelectedCaptionModel = SelectedCaptionProvider.Models.FirstOrDefault();
        }
    }

    partial void OnSelectedCaptionProviderChanged(ProviderItemViewModel? value)
    {
        if (value is null)
        {
            SelectedCaptionModel = null;
            return;
        }

        if (SelectedCaptionModel is null || !value.Models.Contains(SelectedCaptionModel))
        {
            SelectedCaptionModel = value.Models.FirstOrDefault();
        }
    }

    partial void OnImageCaptionEnabledChanged(bool value)
    {
        if (value && !UseDefaultCaptionModel && SelectedCaptionProvider is null)
        {
            SelectedCaptionProvider = Providers.FirstOrDefault();
            SelectedCaptionModel ??= SelectedCaptionProvider?.Models.FirstOrDefault();
        }
    }

    partial void OnSelectedCaptionModelChanged(ModelItemViewModel? value)
    {
        if (value is not null)
        {
            _unresolvedCaptionReference = null;
        }
    }

    [RelayCommand]
    private void AddProvider()
    {
        var provider = new ProviderItemViewModel();
        provider.AddModel();
        Providers.Add(provider);

        if (SelectedDefaultProvider is null)
        {
            SelectedDefaultProvider = provider;
        }
    }

    [RelayCommand]
    private void RemoveProvider(ProviderItemViewModel? provider)
    {
        if (provider is null)
        {
            return;
        }

        if (ReferenceEquals(SelectedDefaultProvider, provider))
        {
            SelectedDefaultProvider = null;
        }

        if (ReferenceEquals(SelectedRetrievalProvider, provider))
        {
            SelectedRetrievalProvider = null;
        }

        if (ReferenceEquals(SelectedCaptionProvider, provider))
        {
            SelectedCaptionProvider = null;
        }

        Providers.Remove(provider);
    }

    [RelayCommand]
    private void ClearApiKey(ProviderItemViewModel? provider)
    {
        if (provider is null)
        {
            return;
        }

        _credentialStore.ClearApiKey(provider.Id);
        provider.HasExistingKey = false;
        provider.ApiKey = string.Empty;
        StatusMessage = $"已清除「{provider.Name}」的已保存密钥。";
    }

    private bool CanFetchModels(ProviderItemViewModel? provider) => !IsFetchingModels && provider is not null;

    /// <summary>
    /// 从提供商拉取模型清单（<c>GET {base}/models</c>，OpenAI / Ollama / vLLM / Foundry 等均支持）。
    /// 仅填充界面，不写入凭证——凭证仍由「保存」统一落盘。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanFetchModels))]
    private async Task FetchModelsAsync(ProviderItemViewModel? provider)
    {
        if (provider is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(provider.BaseUrl))
        {
            StatusMessage = "请先填写 Base URL（例如 https://api.openai.com/v1），再获取模型。";
            return;
        }

        var apiKey = !string.IsNullOrWhiteSpace(provider.ApiKey)
            ? provider.ApiKey.Trim()
            : _credentialStore.GetApiKey(provider.Id) ?? string.Empty;

        IsFetchingModels = true;
        StatusMessage = "正在获取模型列表…";
        try
        {
            var models = await _modelCatalogService.ListModelsAsync(apiKey, provider.BaseUrl.Trim());
            if (models.Count == 0)
            {
                StatusMessage = "该地址没有返回任何模型，请确认 Base URL 与凭证权限。";
                return;
            }

            provider.ApplyFetchedModels(models);
            StatusMessage = $"已获取 {models.Count} 个模型，记得点击「保存」生效。";
        }
        catch (ModelCatalogException ex)
        {
            StatusMessage = ex.Message;
        }
        catch (Exception ex)
        {
            StatusMessage = $"获取模型列表失败：{ex.Message}";
        }
        finally
        {
            IsFetchingModels = false;
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        StatusMessage = string.Empty;

        if (Providers.Count == 0)
        {
            StatusMessage = "请至少添加一个模型提供商。";
            return;
        }

        var providerIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in Providers)
        {
            if (string.IsNullOrWhiteSpace(provider.Name))
            {
                StatusMessage = "提供商名称不能为空。";
                return;
            }

            if (!Uri.TryCreate(provider.BaseUrl.Trim(), UriKind.Absolute, out _))
            {
                StatusMessage = $"提供商「{provider.Name}」的 Base URL 不是有效的地址。";
                return;
            }

            var models = provider.Models
                .Where(model => !string.IsNullOrWhiteSpace(model.ModelName))
                .Select(model => model.ModelName.Trim())
                .ToList();

            if (models.Count == 0)
            {
                StatusMessage = $"提供商「{provider.Name}」至少需要一个模型。";
                return;
            }

            if (models.Distinct(StringComparer.OrdinalIgnoreCase).Count() != models.Count)
            {
                StatusMessage = $"提供商「{provider.Name}」的模型名称存在重复。";
                return;
            }

            providerIds.Add(provider.Id);
        }

        if (SelectedDefaultProvider is null || SelectedDefaultModel is null ||
            string.IsNullOrWhiteSpace(SelectedDefaultModel.ModelName) ||
            !SelectedDefaultProvider.Models.Contains(SelectedDefaultModel))
        {
            StatusMessage = "请选择默认模型。";
            return;
        }

        if (MaxOutputTokens <= 0)
        {
            StatusMessage = "最大输出 token 必须大于 0。";
            return;
        }

        var debug = _debug.Clone();
        debug.Enabled = DebugEnabled;
        debug.MaxTracesInMemory = MaxTracesInMemory;
        debug.MaxCapturedTextChars = MaxCapturedTextChars;
        var debugError = debug.Validate();
        if (debugError is not null)
        {
            StatusMessage = debugError;
            return;
        }

        foreach (var provider in Providers)
        {
            if (!string.IsNullOrWhiteSpace(provider.ApiKey))
            {
                _credentialStore.SetApiKey(provider.Id, provider.ApiKey.Trim());
                provider.HasExistingKey = true;
                provider.ApiKey = string.Empty;
            }
        }

        foreach (var removedId in _loadedProviderIds.Where(id => !providerIds.Contains(id)).ToList())
        {
            _credentialStore.ClearApiKey(removedId);
        }

        if (!UseDefaultRetrievalModel)
        {
            if (SelectedRetrievalProvider is null || SelectedRetrievalModel is null ||
                string.IsNullOrWhiteSpace(SelectedRetrievalModel.ModelName) ||
                !SelectedRetrievalProvider.Models.Contains(SelectedRetrievalModel))
            {
                StatusMessage = "请选择知识库读取模型，或勾选“使用全局默认模型”。";
                return;
            }
        }

        ModelReference? captionReferenceToSave = null;
        if (ImageCaptionEnabled && !UseDefaultCaptionModel)
        {
            if (SelectedCaptionProvider is null || SelectedCaptionModel is null ||
                string.IsNullOrWhiteSpace(SelectedCaptionModel.ModelName) ||
                !SelectedCaptionProvider.Models.Contains(SelectedCaptionModel))
            {
                if (_unresolvedCaptionReference is null)
                {
                    StatusMessage = "请选择图片描述模型，或勾选“使用全局默认模型”。";
                    return;
                }

                captionReferenceToSave = _unresolvedCaptionReference.Clone();
            }
            else
            {
                captionReferenceToSave = new ModelReference
                {
                    ProviderId = SelectedCaptionProvider.Id,
                    ModelId = SelectedCaptionModel.ModelName.Trim(),
                };
            }
        }

        var knowledgeQa = _knowledgeQa.Clone();
        knowledgeQa.Enabled = KnowledgeQaEnabled;
        knowledgeQa.ApplicationMode = KnowledgeQaApplicationMode;
        knowledgeQa.StorageType = KnowledgeQaStorageType;
        knowledgeQa.RetrievalModel = UseDefaultRetrievalModel
            ? null
            : new ModelReference
            {
                ProviderId = SelectedRetrievalProvider!.Id,
                ModelId = SelectedRetrievalModel!.ModelName.Trim(),
            };
        knowledgeQa.RetrievalModelEnableThinking = RetrievalModelEnableThinking;
        knowledgeQa.EnableImageCaption = ImageCaptionEnabled;
        knowledgeQa.CaptionModel = captionReferenceToSave;
        knowledgeQa.TopKChapters = KnowledgeQaTopKChapters;
        knowledgeQa.MaxCandidateDocs = KnowledgeQaMaxCandidateDocs;
        knowledgeQa.MaxNavigationDepth = KnowledgeQaMaxNavigationDepth;
        knowledgeQa.MaxNodesPerLevel = KnowledgeQaMaxNodesPerLevel;
        knowledgeQa.RecentTurns = KnowledgeQaRecentTurns;
        knowledgeQa.MinImageSide = KnowledgeQaMinImageSide;
        knowledgeQa.RenderPageImages = KnowledgeQaRenderPageImages;
        knowledgeQa.ModuleFilter = string.IsNullOrWhiteSpace(KnowledgeQaModuleFilter)
            ? null
            : KnowledgeQaModuleFilter.Trim();
        knowledgeQa.Normalize();
        var knowledgeQaError = knowledgeQa.Validate();
        if (knowledgeQaError is not null)
        {
            StatusMessage = knowledgeQaError;
            return;
        }

        var settings = new AppSettings
        {
            DefaultModel = new ModelReference
            {
                ProviderId = SelectedDefaultProvider.Id,
                ModelId = SelectedDefaultModel.ModelName.Trim(),
            },
            Providers = Providers.Select(provider => provider.ToConfig()).ToList(),
            SystemPrompt = SystemPrompt,
            Temperature = (float)Temperature,
            MaxOutputTokens = MaxOutputTokens,
            EnableThinking = EnableThinking,
            ToolSets = ToolSets
                .Select(item => new ToolSetConfig
                {
                    Id = item.Id,
                    Enabled = item.Enabled,
                    RequireConfirmation = item.RequireConfirmation,
                })
                .ToList(),
            KnowledgeQa = knowledgeQa,
            Debug = debug,
        };

        _settingsStore.Save(settings);
        _knowledgeQa = knowledgeQa;
        _debug = debug.Clone();
        KnowledgeQaApplicationMode = knowledgeQa.ApplicationMode;
        KnowledgeQaStorageType = knowledgeQa.StorageType;
        KnowledgeQaModuleFilter = knowledgeQa.ModuleFilter ?? string.Empty;

        foreach (var item in ToolSets)
        {
            _toolSetRegistry.SetEnabled(item.Id, item.Enabled);
            _toolSetRegistry.SetRequireConfirmation(item.Id, item.RequireConfirmation);
        }

        await _agentService.ApplySettingsAsync(settings);
        if (!_agentService.IsAgentReady)
        {
            StatusMessage = _agentService.LastError ?? "Agent 构建失败，请检查配置。";
            return;
        }

        RefreshKnowledgeQaStatus();
        RequestClose?.Invoke(true);
    }

    [RelayCommand]
    private async Task OpenDebugWindowAsync()
    {
        if (_dialogService is not null)
        {
            await _dialogService.ShowAgentDebugAsync();
        }
    }

    [RelayCommand]
    private async Task OpenKnowledgeLibraryAsync()
    {
        if (_dialogService is not null)
        {
            await _dialogService.ShowKnowledgeLibraryAsync();
        }

        RefreshKnowledgeQaStatus();
    }

    private bool CanReindexKnowledgeQa() => !IsReindexing && _knowledgeQaLibrary is not null;

    [RelayCommand(CanExecute = nameof(CanReindexKnowledgeQa))]
    private async Task ReindexKnowledgeQaAsync()
    {
        if (_knowledgeQaLibrary is null)
        {
            return;
        }

        IsReindexing = true;
        StatusMessage = "正在重建索引…";
        try
        {
            var applyError = await ApplySelectedStorageTypeBeforeReindexAsync();
            if (applyError is not null)
            {
                StatusMessage = applyError;
                return;
            }

            var progress = new Progress<KnowledgeQaIngestProgress>(p => StatusMessage = p.Message);
            await _knowledgeQaLibrary.ReindexAsync(progress, CancellationToken.None);
            StatusMessage = "索引重建完成。";
            RefreshKnowledgeQaStatus();
        }
        catch (Exception ex)
        {
            StatusMessage = $"索引重建失败：{ex.Message}";
        }
        finally
        {
            IsReindexing = false;
        }
    }

    /// <summary>
    /// 在设置页修改“存储类型”后直接点击“重建索引”时，先校验并保存 KnowledgeQa 存储类型，
    /// 再让 AgentService 应用设置以更新引擎选项，避免仍按旧存储类型（例如 json）重建。
    /// </summary>
    private async Task<string?> ApplySelectedStorageTypeBeforeReindexAsync()
    {
        var knowledgeQa = _knowledgeQa.Clone();
        knowledgeQa.Enabled = _knowledgeQa.Enabled;
        knowledgeQa.StorageType = KnowledgeQaStorageType;
        knowledgeQa.RetrievalModel = UseDefaultRetrievalModel
            ? null
            : SelectedRetrievalProvider is not null && SelectedRetrievalModel is not null &&
              !string.IsNullOrWhiteSpace(SelectedRetrievalModel.ModelName)
                ? new ModelReference
                {
                    ProviderId = SelectedRetrievalProvider.Id,
                    ModelId = SelectedRetrievalModel.ModelName.Trim(),
                }
                : _knowledgeQa.RetrievalModel?.Clone();
        knowledgeQa.RetrievalModelEnableThinking = RetrievalModelEnableThinking;
        knowledgeQa.Normalize();
        var validationError = knowledgeQa.Validate();
        if (validationError is not null)
        {
            return validationError;
        }

        KnowledgeQaStorageType = knowledgeQa.StorageType;
        if (string.Equals(knowledgeQa.StorageType, _knowledgeQa.StorageType, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var settings = _settingsStore.Load();
        settings.KnowledgeQa = knowledgeQa.Clone();
        _settingsStore.Save(settings);
        _knowledgeQa = knowledgeQa;
        await _agentService.ApplySettingsAsync(settings);
        if (!_agentService.IsAgentReady)
        {
            return _agentService.LastError ?? "应用存储类型失败，请检查配置。";
        }

        return null;
    }

    private void RefreshKnowledgeQaStatus()
    {
        KnowledgeQaPath = KnowledgeQaPaths.Root;
        var documentText = "0 活动 · 0 全部";
        try
        {
            if (_knowledgeQaLibrary is not null)
            {
                var docs = _knowledgeQaLibrary.List();
                var active = docs.Count(doc =>
                    doc.IsActive && doc.IsEnabled && string.Equals(doc.Status, KnowledgeQaConstants.StatusReady, StringComparison.OrdinalIgnoreCase));
                var disabled = docs.Count(doc => !doc.IsEnabled);
                documentText = disabled > 0
                    ? $"{active} 活动 · {docs.Count} 全部 · 已禁用 {disabled}"
                    : $"{active} 活动 · {docs.Count} 全部";
            }
        }
        catch (Exception ex)
        {
            documentText = $"读取失败：{ex.Message}";
        }

        KnowledgeQaStatusSummary = $"存储模式：{(string.IsNullOrWhiteSpace(KnowledgeQaStorageType) ? _knowledgeQa.StorageType : KnowledgeQaStorageType)}　文档：{documentText}　索引状态：就绪";
    }

    [RelayCommand]
    private void Cancel() => RequestClose?.Invoke(false);
}
