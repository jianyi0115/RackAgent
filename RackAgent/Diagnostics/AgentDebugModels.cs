using System.Text.Json.Serialization;

namespace RackAgent.Diagnostics;

[JsonConverter(typeof(JsonStringEnumConverter<AgentDebugMode>))]
public enum AgentDebugMode
{
    Normal,
    KnowledgeQa,
}

[JsonConverter(typeof(JsonStringEnumConverter<AgentDebugTraceStatus>))]
public enum AgentDebugTraceStatus
{
    Running,
    Completed,
    ZeroHit,
    Error,
    Cancelled,
}

public sealed class AgentDebugTrace
{
    public string TraceId { get; set; } = Guid.NewGuid().ToString("N");
    public AgentDebugMode Mode { get; set; } = AgentDebugMode.Normal;
    public AgentDebugTraceStatus Status { get; set; } = AgentDebugTraceStatus.Running;
    public string Input { get; set; } = string.Empty;
    public string? FinalOutput { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset FinishedAt { get; set; }
    public long DurationMs { get; set; }
    public bool Truncated { get; set; }

    public AgentConfigSnapshot Config { get; set; } = new();
    public List<ModelCallTrace> ModelCalls { get; set; } = new();
    public List<AgentEventTrace> Events { get; set; } = new();

    [JsonIgnore]
    public string ModeText => Mode == AgentDebugMode.KnowledgeQa ? "知识库问答" : "普通";

    [JsonIgnore]
    public string StatusText => Status switch
    {
        AgentDebugTraceStatus.Running => "运行中",
        AgentDebugTraceStatus.Completed => "完成",
        AgentDebugTraceStatus.ZeroHit => "零命中",
        AgentDebugTraceStatus.Error => "错误",
        AgentDebugTraceStatus.Cancelled => "已取消",
        _ => Status.ToString(),
    };

    [JsonIgnore]
    public string DurationText => FormatDuration(DurationMs);

    [JsonIgnore]
    public string StartedAtText => StartedAt.ToLocalTime().ToString("HH:mm:ss");

    [JsonIgnore]
    public string FinishedAtText => FinishedAt == default
        ? string.Empty
        : FinishedAt.ToLocalTime().ToString("HH:mm:ss");

    [JsonIgnore]
    public int ToolEventCount => Events.Count(e => e.Kind is "ToolCall" or "ToolResult");

    [JsonIgnore]
    public int ErrorEventCount => Events.Count(e => e.Kind == "Error");

    public static string FormatDuration(long durationMs) =>
        durationMs < 1000 ? $"{durationMs}ms" : $"{durationMs / 1000.0:0.0}s";
}

public sealed class AgentConfigSnapshot
{
    public AgentDebugMode Mode { get; set; }
    public bool KnowledgeQaEnabled { get; set; }
    public string? KnowledgeQaMode { get; set; }
    public string? ModelDisplay { get; set; }
    public string? SystemPrompt { get; set; }
    public float RequestedTemperature { get; set; }
    public float? EffectiveTemperature { get; set; }
    public int RequestedMaxOutputTokens { get; set; }
    public int? EffectiveMaxOutputTokens { get; set; }
    public List<ConfiguredToolSetTrace> ConfiguredToolSets { get; set; } = new();

    [JsonIgnore]
    public string TemperatureText => $"{RequestedTemperature:0.##} / {EffectiveTemperature?.ToString("0.##") ?? "不适用"}";

    [JsonIgnore]
    public string MaxOutputTokensText => $"{RequestedMaxOutputTokens} / {EffectiveMaxOutputTokens?.ToString() ?? "不适用"}";
}

public sealed class ConfiguredToolSetTrace
{
    public string Id { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public bool Enabled { get; set; }
    public bool RequireConfirmation { get; set; }
    public string Status { get; set; } = string.Empty; // Loaded / Failed / Empty
    public List<string> ToolNames { get; set; } = new();

    [JsonIgnore]
    public string DisplayNameOrId => string.IsNullOrWhiteSpace(DisplayName) ? Id : DisplayName;

    [JsonIgnore]
    public string ToolNamesText => ToolNames.Count == 0 ? "（无工具）" : string.Join(", ", ToolNames);

    [JsonIgnore]
    public string FlagsText =>
        $"{(Enabled ? "已启用" : "未启用")} · {(RequireConfirmation ? "需确认" : "无需确认")} · {Status}";
}

public sealed class ModelCallTrace
{
    public int Index { get; set; } // 从 1 开始，包含导航/工具循环/生成所有调用
    public bool Streaming { get; set; } // false=GetResponseAsync（如 QA 导航），true=流式生成
    public DateTimeOffset StartedAt { get; set; }
    public long DurationMs { get; set; }
    public long? FirstTokenMs { get; set; }

    public List<DebugMessageTrace> Messages { get; set; } = new();
    public DebugChatOptionsTrace Options { get; set; } = new();

    public string ResponseText { get; set; } = string.Empty;
    public string? ReasoningText { get; set; }
    public List<DebugContentTrace> ResponseContents { get; set; } = new();

    public DebugUsageTrace? Usage { get; set; }
    public string? Error { get; set; }
    public bool Cancelled { get; set; }

    [JsonIgnore]
    public string KindText => Streaming ? "流式" : "非流式";

    [JsonIgnore]
    public string Title => $"#{Index} · {KindText} · {AgentDebugTrace.FormatDuration(DurationMs)}";

    [JsonIgnore]
    public string StatsText
    {
        get
        {
            var parts = new List<string> { $"{Messages.Count} 条消息" };
            if (FirstTokenMs is long firstTokenMs)
            {
                parts.Add($"首字 {firstTokenMs}ms");
            }

            if (Cancelled)
            {
                parts.Add("已取消");
            }
            else if (!string.IsNullOrEmpty(Error))
            {
                parts.Add("错误");
            }

            return string.Join(" · ", parts);
        }
    }

    [JsonIgnore]
    public bool HasError => !string.IsNullOrEmpty(Error);

    [JsonIgnore]
    public bool HasReasoning => !string.IsNullOrEmpty(ReasoningText);

    [JsonIgnore]
    public bool HasResponseContents => ResponseContents.Count > 0;

    [JsonIgnore]
    public bool HasUsage => Usage is not null;

    [JsonIgnore]
    public bool HasOptionsInstructions => !string.IsNullOrEmpty(Options.Instructions);

    [JsonIgnore]
    public bool HasOptionsTools => Options.Tools.Count > 0;

    [JsonIgnore]
    public bool HasResponseText => !string.IsNullOrEmpty(ResponseText);
}

public sealed class DebugMessageTrace
{
    public string Role { get; set; } = string.Empty;
    public string? AuthorName { get; set; }
    public string? MessageSource { get; set; } // AIContextProvider / ChatHistory / External（可取得时）
    public string? MessageSourceId { get; set; }
    public string? Text { get; set; }
    public List<DebugContentTrace> Contents { get; set; } = new();

    [JsonIgnore]
    public string HeaderText
    {
        get
        {
            var parts = new List<string> { Role };
            if (!string.IsNullOrWhiteSpace(AuthorName))
            {
                parts.Add(AuthorName);
            }

            if (!string.IsNullOrWhiteSpace(MessageSource))
            {
                var source = string.IsNullOrWhiteSpace(MessageSourceId)
                    ? MessageSource
                    : $"{MessageSource}:{MessageSourceId}";
                parts.Add(source);
            }

            return string.Join(" · ", parts);
        }
    }

    [JsonIgnore]
    public bool HasText => !string.IsNullOrEmpty(Text);

    [JsonIgnore]
    public bool HasContents => Contents.Count > 0;

    /// <summary>消息正文已由 Text 聚合展示，界面不重复渲染普通文本 content。</summary>
    [JsonIgnore]
    public List<DebugContentTrace> NonTextContents =>
        Contents.Where(content => !string.Equals(content.Type, "text", StringComparison.Ordinal)).ToList();

    [JsonIgnore]
    public bool HasNonTextContents => Contents.Any(content =>
        !string.Equals(content.Type, "text", StringComparison.Ordinal));
}

public sealed class DebugContentTrace
{
    public string Type { get; set; } = "text"; // text | reasoning | functionCall | functionResult | data | ...
    public string? Text { get; set; }
    public string? Name { get; set; }
    public string? CallId { get; set; }
    public string? ArgumentsJson { get; set; }
    public string? ResultText { get; set; }
    public string? MediaType { get; set; }
    public int? DataLength { get; set; }

    [JsonIgnore]
    public string Summary
    {
        get
        {
            var parts = new List<string> { Type };
            if (!string.IsNullOrWhiteSpace(Name))
            {
                parts.Add(Name);
            }

            if (!string.IsNullOrWhiteSpace(CallId))
            {
                parts.Add("#" + CallId);
            }

            return string.Join(" · ", parts);
        }
    }

    [JsonIgnore]
    public bool IsFunctionCall => Type == "functionCall";

    [JsonIgnore]
    public bool IsFunctionResult => Type == "functionResult";

    [JsonIgnore]
    public bool IsReasoning => Type == "reasoning";

    [JsonIgnore]
    public bool IsData => Type == "data";

    [JsonIgnore]
    public bool HasText => !string.IsNullOrEmpty(Text);

    [JsonIgnore]
    public bool HasArguments => !string.IsNullOrEmpty(ArgumentsJson);

    [JsonIgnore]
    public bool HasResult => !string.IsNullOrEmpty(ResultText);

    [JsonIgnore]
    public bool HasMedia => !string.IsNullOrWhiteSpace(MediaType) || DataLength is not null;

    [JsonIgnore]
    public string MediaText => $"{MediaType ?? "未知类型"} · {DataLength?.ToString() ?? "?"} bytes";
}

public sealed class DebugChatOptionsTrace
{
    public string? Instructions { get; set; }
    public float? Temperature { get; set; }
    public int? MaxOutputTokens { get; set; }
    public string? ResponseFormatType { get; set; }
    public List<DebugToolDescriptorTrace> Tools { get; set; } = new();

    [JsonIgnore]
    public bool HasTools => Tools.Count > 0;

    [JsonIgnore]
    public bool HasInstructions => !string.IsNullOrEmpty(Instructions);
}

public sealed class DebugToolDescriptorTrace
{
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
}

public sealed class DebugUsageTrace
{
    public long? InputTokenCount { get; set; }
    public long? OutputTokenCount { get; set; }
    public long? TotalTokenCount { get; set; }

    [JsonIgnore]
    public string Summary =>
        $"输入 {InputTokenCount?.ToString() ?? "-"} · 输出 {OutputTokenCount?.ToString() ?? "-"} · 总计 {TotalTokenCount?.ToString() ?? "-"}";
}

public sealed class AgentEventTrace
{
    public DateTimeOffset Timestamp { get; set; }
    public string Kind { get; set; } = string.Empty; // AssistantText | ToolCall | ToolResult | Status | Error | QaSources
    public string Text { get; set; } = string.Empty;
    public string? ToolName { get; set; }
    public List<string>? SourceSummaries { get; set; } // QaSources 时记录 "[n] 文档标题 · 章节路径"

    [JsonIgnore]
    public string TimeText => Timestamp.ToLocalTime().ToString("HH:mm:ss.fff");

    [JsonIgnore]
    public bool IsToolEvent => Kind is "ToolCall" or "ToolResult";

    [JsonIgnore]
    public bool HasText => !string.IsNullOrEmpty(Text);

    [JsonIgnore]
    public bool HasToolName => !string.IsNullOrWhiteSpace(ToolName);

    [JsonIgnore]
    public bool HasSources => SourceSummaries is { Count: > 0 };

    [JsonIgnore]
    public bool HasSourceSummaries => SourceSummaries is { Count: > 0 };

    [JsonIgnore]
    public string Summary
    {
        get
        {
            var head = string.IsNullOrWhiteSpace(ToolName) ? Kind : $"{Kind} · {ToolName}";
            if (!string.IsNullOrEmpty(Text))
            {
                var preview = Text.Length <= 200 ? Text : Text[..200] + "…";
                return $"{head}: {preview}";
            }

            return head;
        }
    }
}

public sealed class AgentDebugTraceSummary
{
    public string TraceId { get; set; } = string.Empty;
    public DateTimeOffset StartedAt { get; set; }
    public AgentDebugMode Mode { get; set; }
    public AgentDebugTraceStatus Status { get; set; }
    public string InputSummary { get; set; } = string.Empty;
    public long DurationMs { get; set; }
    public int ModelCallCount { get; set; }

    [JsonIgnore]
    public string ModeText => Mode == AgentDebugMode.KnowledgeQa ? "知识库" : "普通";

    [JsonIgnore]
    public string StatusText => Status switch
    {
        AgentDebugTraceStatus.Running => "运行中",
        AgentDebugTraceStatus.Completed => "完成",
        AgentDebugTraceStatus.ZeroHit => "零命中",
        AgentDebugTraceStatus.Error => "错误",
        AgentDebugTraceStatus.Cancelled => "已取消",
        _ => Status.ToString(),
    };

    [JsonIgnore]
    public string DurationText => AgentDebugTrace.FormatDuration(DurationMs);

    [JsonIgnore]
    public string Title => $"{StartedAt.ToLocalTime():HH:mm:ss} {ModeText} {StatusText} {DurationText}";

    [JsonIgnore]
    public string Subtitle => $"{InputSummary} · {ModelCallCount} 次调用";
}
