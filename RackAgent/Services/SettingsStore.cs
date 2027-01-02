using System.Text.Json;
using RackAgent.Models;
using Microsoft.Extensions.Configuration;

namespace RackAgent.Services;

public sealed class SettingsStore : ISettingsStore
{
    private readonly IConfiguration _configuration;
    private readonly ICredentialStore _credentialStore;

    public SettingsStore(IConfiguration configuration, ICredentialStore credentialStore)
    {
        _configuration = configuration;
        _credentialStore = credentialStore;
        SettingsFilePath = Path.Combine(AppDataPaths.Root, "settings.json");
    }

    public string SettingsFilePath { get; }

    public AppSettings Load()
    {
        var defaults = _configuration.GetSection("RackAgent").Get<AppSettings>() ?? new AppSettings();
        defaults.KnowledgeQa ??= new KnowledgeQaOptions();
        defaults.KnowledgeQa.Normalize();
        defaults.Debug ??= new AgentDebugOptions();
        defaults.Debug.Normalize();

        AppSettings settings;
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                var json = File.ReadAllText(SettingsFilePath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(
                    json,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (loaded is not null)
                {
                    loaded.ToolSets = NormalizeLegacyIds(loaded.ToolSets);
                    loaded.ToolSets = MergeToolSets(defaults.ToolSets, loaded.ToolSets);
                    EnsureKnowledgeQa(loaded, defaults, json);
                    EnsureDebug(loaded, defaults, json);
                    if (!HasJsonProperty(json, "EnableThinking"))
                    {
                        loaded.EnableThinking = defaults.EnableThinking;
                    }

                    settings = loaded;
                    EnsureModels(settings, defaults);
                    return settings;
                }
            }
        }
        catch
        {
        }

        settings = defaults;
        settings.ToolSets = defaults.ToolSets;
        settings.KnowledgeQa = defaults.KnowledgeQa.Clone();
        settings.Debug = defaults.Debug.Clone();
        EnsureModels(settings, defaults);
        return settings;
    }

    /// <summary>
    /// 用户设置文件没有 KnowledgeQa 节时继承 appsettings 的默认节（避免属性初始化器覆盖管理默认值），
    /// 存在时做归一化。
    /// </summary>
    private static void EnsureKnowledgeQa(AppSettings loaded, AppSettings defaults, string rawJson)
    {
        var hasSection = HasJsonProperty(rawJson, "KnowledgeQa");

        loaded.KnowledgeQa = hasSection && loaded.KnowledgeQa is not null
            ? loaded.KnowledgeQa
            : defaults.KnowledgeQa.Clone();
        loaded.KnowledgeQa.Normalize();
    }

    /// <summary>
    /// 用户设置文件没有 Debug 节时继承 appsettings 的默认节（避免属性初始化器覆盖管理默认值），
    /// 存在时做归一化容错。
    /// </summary>
    private static void EnsureDebug(AppSettings loaded, AppSettings defaults, string rawJson)
    {
        var hasSection = HasJsonProperty(rawJson, "Debug");

        loaded.Debug = hasSection && loaded.Debug is not null
            ? loaded.Debug
            : defaults.Debug.Clone();
        loaded.Debug.Normalize();
    }

    private static bool HasJsonProperty(string rawJson, string propertyName)
    {
        try
        {
            using var document = JsonDocument.Parse(rawJson);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                return document.RootElement.EnumerateObject()
                    .Any(property => string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase));
            }
        }
        catch
        {
        }

        return false;
    }

    private void EnsureModels(AppSettings settings, AppSettings defaults)
    {
        if (settings.Providers.Count == 0)
        {
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl) && !string.IsNullOrWhiteSpace(settings.Model))
            {
                const string legacyProviderId = "legacy";
                var modelId = settings.Model.Trim();
                settings.Providers.Add(new ModelProviderConfig
                {
                    Id = legacyProviderId,
                    Name = "默认",
                    BaseUrl = settings.BaseUrl.Trim(),
                    Models = { new ModelConfig { Id = modelId } },
                });
                settings.DefaultModel = new ModelReference
                {
                    ProviderId = legacyProviderId,
                    ModelId = modelId,
                };
            }
            else if (defaults.Providers.Count > 0)
            {
                settings.Providers = defaults.Providers.Select(provider => provider.Clone()).ToList();
                settings.DefaultModel = defaults.DefaultModel?.Clone();
            }
        }

        foreach (var provider in settings.Providers)
        {
            if (string.IsNullOrWhiteSpace(provider.Id))
            {
                provider.Id = Guid.NewGuid().ToString("N");
            }

            provider.Id = provider.Id.Trim();
            provider.Kind = ProviderKinds.Normalize(provider.Kind);
            provider.Models.RemoveAll(model => string.IsNullOrWhiteSpace(model.Id));
            foreach (var model in provider.Models)
            {
                model.Id = model.Id.Trim();
            }
        }

        if (settings.DefaultModel is null || !IsValidReference(settings, settings.DefaultModel))
        {
            var provider = settings.Providers.FirstOrDefault(p => p.Models.Count > 0);
            settings.DefaultModel = provider is null
                ? null
                : new ModelReference { ProviderId = provider.Id, ModelId = provider.Models[0].Id };
        }

        settings.KnowledgeQa ??= new KnowledgeQaOptions();
        if (settings.KnowledgeQa.CaptionModel is { IsEmpty: false })
        {
            // 兼容旧配置：以前以 CaptionModel 非空表示启用图片描述。
            settings.KnowledgeQa.EnableImageCaption = true;
        }
        settings.KnowledgeQa.Normalize();
        settings.Debug ??= new AgentDebugOptions();
        settings.Debug.Normalize();

        settings.Provider = null;
        settings.BaseUrl = null;
        settings.Model = null;

        if (settings.DefaultModel is not null && !settings.DefaultModel.IsEmpty)
        {
            _credentialStore.MigrateLegacyApiKey(settings.DefaultModel.ProviderId);
        }
    }

    private static bool IsValidReference(AppSettings settings, ModelReference reference)
    {
        if (reference.IsEmpty)
        {
            return false;
        }

        var provider = settings.Providers.FirstOrDefault(
            p => string.Equals(p.Id, reference.ProviderId, StringComparison.OrdinalIgnoreCase));
        return provider is not null &&
               provider.Models.Any(m => string.Equals(m.Id, reference.ModelId, StringComparison.OrdinalIgnoreCase));
    }

    private static List<ToolSetConfig> NormalizeLegacyIds(List<ToolSetConfig> sets)
    {
        const string legacyPrefix = "GcAgent.";
        const string newPrefix = "RackAgent.";

        foreach (var set in sets)
        {
            if (set.Id.StartsWith(legacyPrefix, StringComparison.OrdinalIgnoreCase))
            {
                set.Id = newPrefix + set.Id[legacyPrefix.Length..];
            }

            if (!string.IsNullOrWhiteSpace(set.Assembly) &&
                set.Assembly.StartsWith(legacyPrefix, StringComparison.OrdinalIgnoreCase))
            {
                set.Assembly = newPrefix + set.Assembly[legacyPrefix.Length..];
            }
        }

        return sets;
    }

    private static List<ToolSetConfig> MergeToolSets(
        IEnumerable<ToolSetConfig> baseSets,
        IEnumerable<ToolSetConfig> overrides)
    {
        var ordered = new List<ToolSetConfig>();
        var lookup = new Dictionary<string, ToolSetConfig>(StringComparer.OrdinalIgnoreCase);

        foreach (var set in baseSets)
        {
            var copy = Clone(set);
            ordered.Add(copy);
            lookup[copy.Id] = copy;
        }

        foreach (var set in overrides)
        {
            if (string.IsNullOrWhiteSpace(set.Id))
            {
                continue;
            }

            if (lookup.TryGetValue(set.Id, out var existing))
            {
                if (!string.IsNullOrWhiteSpace(set.Assembly))
                {
                    existing.Assembly = set.Assembly;
                }

                if (!string.IsNullOrWhiteSpace(set.DisplayName))
                {
                    existing.DisplayName = set.DisplayName;
                }

                if (!string.IsNullOrWhiteSpace(set.Description))
                {
                    existing.Description = set.Description;
                }

                if (set.Enabled.HasValue)
                {
                    existing.Enabled = set.Enabled;
                }

                if (set.RequireConfirmation.HasValue)
                {
                    existing.RequireConfirmation = set.RequireConfirmation;
                }
            }
            else
            {
                var copy = Clone(set);
                ordered.Add(copy);
                lookup[copy.Id] = copy;
            }
        }

        return ordered;
    }

    private static ToolSetConfig Clone(ToolSetConfig set) => new()
    {
        Id = set.Id,
        Assembly = set.Assembly,
        DisplayName = set.DisplayName,
        Description = set.Description,
        Enabled = set.Enabled,
        RequireConfirmation = set.RequireConfirmation,
    };

    public void Save(AppSettings settings)
    {
        var directory = Path.GetDirectoryName(SettingsFilePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
        var tempPath = SettingsFilePath + ".tmp";
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, SettingsFilePath, overwrite: true);
    }
}
