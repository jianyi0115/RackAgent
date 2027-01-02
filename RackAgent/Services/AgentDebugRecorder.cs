using System.Text;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using RackAgent.Diagnostics;
using RackAgent.Models;

namespace RackAgent.Services;

/// <summary>单轮可变的调试记录器；所有写入与快照都经锁保护。</summary>
public sealed class AgentDebugRecorder
{
    private readonly object _gate = new();
    private readonly AgentDebugTrace _trace;
    private readonly int _maxTextChars;
    private readonly bool _captureReasoning;
    private readonly StringBuilder _assistantText = new();
    private int _nextModelCallIndex;
    private bool _zeroHit;
    private bool _hasErrorEvent;
    private string? _errorEventText;

    public AgentDebugRecorder(
        AgentDebugTrace trace,
        int maxCapturedTextChars,
        bool captureReasoning)
    {
        _trace = trace;
        _maxTextChars = Math.Max(100, maxCapturedTextChars);
        _captureReasoning = captureReasoning;
        _trace.Input = TruncateLocked(trace.Input ?? string.Empty) ?? string.Empty;
    }

    public string TraceId => _trace.TraceId;

    public AgentDebugTrace Trace => _trace;

    public bool IsZeroHit
    {
        get
        {
            lock (_gate)
            {
                return _zeroHit;
            }
        }
    }

    public bool HasErrorEvent
    {
        get
        {
            lock (_gate)
            {
                return _hasErrorEvent;
            }
        }
    }

    public string? ErrorEventText
    {
        get
        {
            lock (_gate)
            {
                return _errorEventText;
            }
        }
    }

    public string CurrentAssistantText
    {
        get
        {
            lock (_gate)
            {
                return _assistantText.ToString();
            }
        }
    }

    public string? CaptureText(string? text)
    {
        if (text is null)
        {
            return null;
        }

        lock (_gate)
        {
            return TruncateLocked(text);
        }
    }

    public ModelCallTrace BeginModelCall(
        bool streaming,
        IReadOnlyList<ChatMessage> messages,
        ChatOptions? options)
    {
        lock (_gate)
        {
            var now = DateTimeOffset.Now;
            var call = new ModelCallTrace
            {
                Index = ++_nextModelCallIndex,
                Streaming = streaming,
                StartedAt = now,
                Messages = BuildMessagesLocked(messages),
                Options = BuildOptionsLocked(options),
            };
            _trace.ModelCalls.Add(call);
            return call;
        }
    }

    public void CompleteModelCall(
        ModelCallTrace call,
        string responseText,
        string? reasoningText,
        IReadOnlyList<AIContent> responseContents,
        DebugUsageTrace? usage,
        long durationMs,
        long? firstTokenMs,
        string? error,
        bool cancelled)
    {
        lock (_gate)
        {
            call.DurationMs = Math.Max(0, durationMs);
            call.FirstTokenMs = firstTokenMs;
            call.ResponseText = TruncateLocked(responseText ?? string.Empty) ?? string.Empty;
            call.ReasoningText = _captureReasoning && !string.IsNullOrEmpty(reasoningText)
                ? TruncateLocked(reasoningText)
                : null;

            var contents = new List<DebugContentTrace>();
            foreach (var content in responseContents)
            {
                if (content is TextContent or TextReasoningContent)
                {
                    continue;
                }

                var described = DescribeContentLocked(content);
                if (described is not null)
                {
                    contents.Add(described);
                }
            }

            call.ResponseContents = contents;
            call.Usage = usage;
            call.Error = error is null ? null : TruncateLocked(error);
            call.Cancelled = cancelled;
        }
    }

    public void AddEvent(AgentEventTrace evt)
    {
        lock (_gate)
        {
            if (evt.Timestamp == default)
            {
                evt.Timestamp = DateTimeOffset.Now;
            }

            evt.Text = TruncateLocked(evt.Text ?? string.Empty) ?? string.Empty;
            if (evt.ToolName is not null)
            {
                evt.ToolName = TruncateLocked(evt.ToolName);
            }

            if (evt.SourceSummaries is not null)
            {
                evt.SourceSummaries = evt.SourceSummaries
                    .Select(item => TruncateLocked(item) ?? string.Empty)
                    .ToList();
            }

            if (string.Equals(evt.Kind, "AssistantText", StringComparison.Ordinal))
            {
                // 流式输出会把普通文本拆成多个增量；按连续段合并为一条事件，工具调用/状态等事件仍保持独立。
                var last = _trace.Events.Count > 0 ? _trace.Events[^1] : null;
                if (last is not null && string.Equals(last.Kind, "AssistantText", StringComparison.Ordinal))
                {
                    last.Text = TruncateLocked(last.Text + evt.Text) ?? string.Empty;
                }
                else
                {
                    _trace.Events.Add(evt);
                }

                _assistantText.Append(evt.Text);
                return;
            }

            _trace.Events.Add(evt);

            if (string.Equals(evt.Kind, "Error", StringComparison.Ordinal))
            {
                _hasErrorEvent = true;
                _errorEventText = evt.Text;
            }
        }
    }

    public void MarkZeroHit()
    {
        lock (_gate)
        {
            _zeroHit = true;
        }
    }

    public void Finish(AgentDebugTraceStatus status, string? finalOutput, string? error)
    {
        lock (_gate)
        {
            if (_trace.Status != AgentDebugTraceStatus.Running)
            {
                return;
            }

            _trace.Status = status;
            _trace.FinalOutput = string.IsNullOrEmpty(finalOutput)
                ? null
                : TruncateLocked(finalOutput);
            _trace.Error = string.IsNullOrEmpty(error) ? null : TruncateLocked(error);
            _trace.FinishedAt = DateTimeOffset.Now;
            _trace.DurationMs = Math.Max(0, (long)(_trace.FinishedAt - _trace.StartedAt).TotalMilliseconds);
        }
    }

    public AgentDebugTraceSummary GetSummary()
    {
        lock (_gate)
        {
            var input = _trace.Input ?? string.Empty;
            var oneLine = input.ReplaceLineEndings(" ").Trim();
            var summary = oneLine.Length <= 60 ? oneLine : oneLine[..60] + "…";
            return new AgentDebugTraceSummary
            {
                TraceId = _trace.TraceId,
                StartedAt = _trace.StartedAt,
                Mode = _trace.Mode,
                Status = _trace.Status,
                InputSummary = summary,
                DurationMs = _trace.DurationMs,
                ModelCallCount = _trace.ModelCalls.Count,
            };
        }
    }

    public AgentDebugTrace Snapshot()
    {
        lock (_gate)
        {
            var json = JsonSerializer.Serialize(_trace, AgentDebugJson.Options);
            return JsonSerializer.Deserialize<AgentDebugTrace>(json, AgentDebugJson.Options)
                ?? new AgentDebugTrace();
        }
    }

    private string? TruncateLocked(string? text)
    {
        if (text is null)
        {
            return null;
        }

        if (text.Length <= _maxTextChars)
        {
            return text;
        }

        _trace.Truncated = true;
        return text[.._maxTextChars];
    }

    private List<DebugMessageTrace> BuildMessagesLocked(IReadOnlyList<ChatMessage> messages)
    {
        var result = new List<DebugMessageTrace>(messages.Count);
        foreach (var message in messages)
        {
            var snapshot = new DebugMessageTrace
            {
                Role = message.Role.Value,
                AuthorName = message.AuthorName,
                Text = TruncateLocked(message.Text),
            };

            try
            {
                var sourceType = message.GetAgentRequestMessageSourceType();
                if (!string.IsNullOrWhiteSpace(sourceType.Value))
                {
                    snapshot.MessageSource = sourceType.Value;
                }

                var sourceId = message.GetAgentRequestMessageSourceId();
                if (!string.IsNullOrWhiteSpace(sourceId))
                {
                    snapshot.MessageSourceId = TruncateLocked(sourceId);
                }
            }
            catch
            {
                // 消息来源只是展示辅助，旧版 MAF 或异常不影响采集。
            }

            foreach (var content in message.Contents)
            {
                var described = DescribeContentLocked(content);
                if (described is not null)
                {
                    snapshot.Contents.Add(described);
                }
            }

            result.Add(snapshot);
        }

        return result;
    }

    private DebugChatOptionsTrace BuildOptionsLocked(ChatOptions? options)
    {
        if (options is null)
        {
            return new DebugChatOptionsTrace();
        }

        var snapshot = new DebugChatOptionsTrace
        {
            Instructions = TruncateLocked(options.Instructions),
            Temperature = options.Temperature,
            MaxOutputTokens = options.MaxOutputTokens,
            ResponseFormatType = options.ResponseFormat switch
            {
                null => null,
                ChatResponseFormatText => "text",
                ChatResponseFormatJson => "json",
                var format => format.GetType().Name,
            },
        };

        if (options.Tools is not null)
        {
            foreach (var tool in options.Tools)
            {
                snapshot.Tools.Add(new DebugToolDescriptorTrace
                {
                    Name = tool.Name ?? string.Empty,
                    Description = TruncateLocked(tool.Description),
                });
            }
        }

        return snapshot;
    }

    private DebugContentTrace? DescribeContentLocked(AIContent content)
    {
        try
        {
            switch (content)
            {
                case TextContent text:
                    return new DebugContentTrace
                    {
                        Type = "text",
                        Text = TruncateLocked(text.Text),
                    };

                case TextReasoningContent reasoning:
                    if (!_captureReasoning)
                    {
                        return null;
                    }

                    return new DebugContentTrace
                    {
                        Type = "reasoning",
                        Text = TruncateLocked(reasoning.Text),
                    };

                case FunctionCallContent functionCall:
                    return new DebugContentTrace
                    {
                        Type = "functionCall",
                        Name = TruncateLocked(functionCall.Name),
                        CallId = TruncateLocked(functionCall.CallId),
                        ArgumentsJson = TruncateLocked(SerializeArguments(functionCall.Arguments)),
                    };

                case FunctionResultContent functionResult:
                    return new DebugContentTrace
                    {
                        Type = "functionResult",
                        CallId = TruncateLocked(functionResult.CallId),
                        ResultText = TruncateLocked(FormatResult(functionResult.Result)),
                    };

                case DataContent data:
                    return new DebugContentTrace
                    {
                        Type = "data",
                        MediaType = data.MediaType,
                        DataLength = GetDataLength(data),
                    };

                case UsageContent:
                    return new DebugContentTrace { Type = "usage" };

                default:
                    var typeName = content.GetType().Name;
                    if (typeName.EndsWith("Content", StringComparison.Ordinal) && typeName.Length > "Content".Length)
                    {
                        typeName = typeName[..^"Content".Length];
                    }

                    if (typeName.Length > 0)
                    {
                        typeName = char.ToLowerInvariant(typeName[0]) + typeName[1..];
                    }

                    return new DebugContentTrace
                    {
                        Type = string.IsNullOrEmpty(typeName) ? "other" : typeName,
                    };
            }
        }
        catch
        {
            return new DebugContentTrace { Type = "unknown" };
        }
    }

    private static int? GetDataLength(DataContent data)
    {
        try
        {
            return data.Data.Length;
        }
        catch
        {
            return null;
        }
    }

    private static string? SerializeArguments(IDictionary<string, object?>? arguments)
    {
        if (arguments is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Serialize(arguments, AgentDebugJson.CompactOptions);
        }
        catch
        {
            return arguments.ToString();
        }
    }

    private static string? FormatResult(object? result)
    {
        if (result is null)
        {
            return null;
        }

        return result switch
        {
            string text => text,
            JsonElement element => element.GetRawText(),
            _ => result.ToString(),
        };
    }
}

internal static class AgentDebugJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static readonly JsonSerializerOptions CompactOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static DebugUsageTrace? BuildUsage(UsageDetails? usage)
    {
        if (usage is null)
        {
            return null;
        }

        return new DebugUsageTrace
        {
            InputTokenCount = usage.InputTokenCount,
            OutputTokenCount = usage.OutputTokenCount,
            TotalTokenCount = usage.TotalTokenCount,
        };
    }

    public static void MergeUsage(ref DebugUsageTrace? target, UsageDetails? usage)
    {
        if (usage is null)
        {
            return;
        }

        target ??= new DebugUsageTrace();
        target.InputTokenCount = (target.InputTokenCount ?? 0) + (usage.InputTokenCount ?? 0);
        target.OutputTokenCount = (target.OutputTokenCount ?? 0) + (usage.OutputTokenCount ?? 0);
        target.TotalTokenCount = (target.TotalTokenCount ?? 0) + (usage.TotalTokenCount ?? 0);

        if (target.InputTokenCount == 0 && usage.InputTokenCount is null)
        {
            target.InputTokenCount = null;
        }

        if (target.OutputTokenCount == 0 && usage.OutputTokenCount is null)
        {
            target.OutputTokenCount = null;
        }

        if (target.TotalTokenCount == 0 && usage.TotalTokenCount is null)
        {
            target.TotalTokenCount = null;
        }
    }
}
