using System.Text.Json.Serialization;

namespace RackAgent.Models;

public sealed class AppSettings
{
    public ModelReference? DefaultModel { get; set; }

    public List<ModelProviderConfig> Providers { get; set; } = new();

    public string SystemPrompt { get; set; } = "你是一个乐于助人的中文 AI 助手。";

    public float Temperature { get; set; } = 0.7f;

    public int MaxOutputTokens { get; set; } = 1024;

    /// <summary>默认模型是否启用思考（推理）；默认关闭。</summary>
    public bool EnableThinking { get; set; } = false;

    public List<ToolSetConfig> ToolSets { get; set; } = new();

    public KnowledgeQaOptions KnowledgeQa { get; set; } = new();

    public AgentDebugOptions Debug { get; set; } = new();

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Provider { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BaseUrl { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Model { get; set; }

    public AppSettings Clone() => new()
    {
        DefaultModel = DefaultModel?.Clone(),
        Providers = Providers.Select(provider => provider.Clone()).ToList(),
        SystemPrompt = SystemPrompt,
        Temperature = Temperature,
        MaxOutputTokens = MaxOutputTokens,
        EnableThinking = EnableThinking,
        ToolSets = ToolSets
            .Select(set => new ToolSetConfig
            {
                Id = set.Id,
                Assembly = set.Assembly,
                DisplayName = set.DisplayName,
                Description = set.Description,
                Enabled = set.Enabled,
                RequireConfirmation = set.RequireConfirmation,
            })
            .ToList(),
        KnowledgeQa = KnowledgeQa.Clone(),
        Debug = Debug.Clone(),
        Provider = Provider,
        BaseUrl = BaseUrl,
        Model = Model,
    };
}
