using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using RackAgent.Diagnostics;
using RackAgent.KnowledgeQa;
using RackAgent.KnowledgeQa.Prompts;
using RackAgent.KnowledgeQa.Retrieval;
using RackAgent.Models;

namespace RackAgent.Services;

public sealed class AgentService : IAgentService
{
    private readonly IAgentFactory _factory;
    private readonly ILogger<AgentService> _logger;
    private readonly AgentDebugStore _debugStore;
    private readonly IToolSetRegistry? _toolRegistry;

    private AgentRuntime? _runtime;
    private AppSettings _settings = new();
    private ChatOptions _runOptions = new();
    private bool _isRunning;
    private string? _lastError;
    private string? _lastSessionJson;
    private string? _lastDebugTraceId;
    private readonly List<string> _recentUserInputs = new();

    public AgentService(
        IAgentFactory factory,
        ILogger<AgentService> logger,
        AgentDebugStore? debugStore = null,
        IToolSetRegistry? toolRegistry = null)
    {
        _factory = factory;
        _logger = logger;
        _debugStore = debugStore ?? new AgentDebugStore();
        _toolRegistry = toolRegistry;
    }

    public event EventHandler? Changed;

    public string? CurrentModel
    {
        get
        {
            var reference = _settings.DefaultModel;
            if (reference is null || reference.IsEmpty)
            {
                return null;
            }

            var provider = _settings.Providers.FirstOrDefault(
                p => string.Equals(p.Id, reference.ProviderId, StringComparison.OrdinalIgnoreCase));
            var providerName = string.IsNullOrWhiteSpace(provider?.Name) ? reference.ProviderId : provider!.Name;
            return $"{providerName} · {reference.ModelId}";
        }
    }

    public string? CurrentProviderId
    {
        get
        {
            var reference = _settings.DefaultModel;
            return reference is null || reference.IsEmpty ? null : reference.ProviderId;
        }
    }

    public string? CurrentModelId
    {
        get
        {
            var reference = _settings.DefaultModel;
            return reference is null || reference.IsEmpty ? null : reference.ModelId;
        }
    }

    public bool IsAgentReady => _runtime is not null;

    public bool IsKnowledgeQaEnabled => _settings.KnowledgeQa.Enabled;

    public bool IsDebugEnabled => AgentDebugModeHelper.IsEnabled(_settings.Debug);

    public string? LastDebugTraceId => _lastDebugTraceId;

    public string? LastError => _lastError;

    public bool IsRunning => _isRunning;

    public async Task ApplySettingsAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        if (_runtime is not null)
        {
            try
            {
                var previous = await _runtime.Agent.SerializeSessionAsync(
                    _runtime.Session,
                    AgentAbstractionsJsonUtilities.DefaultOptions,
                    cancellationToken);
                _lastSessionJson = previous.GetRawText();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "保存旧会话状态失败");
            }
        }

        _settings = settings.Clone();
        _debugStore.Configure(_settings.Debug);
        _runOptions = ModelCapabilities.Build(
            new ChatOptions
            {
                Temperature = _settings.Temperature,
                MaxOutputTokens = _settings.MaxOutputTokens,
            },
            ResolveSelectedModel(_settings));

        try
        {
            var runtime = await _factory.CreateAsync(_settings, cancellationToken);

            if (!string.IsNullOrWhiteSpace(_lastSessionJson))
            {
                try
                {
                    var element = JsonDocument.Parse(_lastSessionJson).RootElement.Clone();
                    runtime.Session = await runtime.Agent.DeserializeSessionAsync(
                        element,
                        AgentAbstractionsJsonUtilities.DefaultOptions,
                        cancellationToken);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "恢复会话状态失败，使用新会话");
                }
            }

            _runtime = runtime;
            _lastError = null;
        }
        catch (Exception ex)
        {
            _runtime = null;
            _lastError = ex.Message;
            _logger.LogWarning(ex, "Agent 构建失败");
        }

        RaiseChanged();
    }

    public async Task ResetSessionAsync(CancellationToken cancellationToken = default)
    {
        _recentUserInputs.Clear();
        _lastSessionJson = null;
        if (_runtime is not null)
        {
            _runtime.Session = await _runtime.Agent.CreateSessionAsync(cancellationToken);
        }

        RaiseChanged();
    }

    public async Task<string?> ExportSessionAsync(CancellationToken cancellationToken = default)
    {
        if (_runtime is null)
        {
            return _lastSessionJson;
        }

        try
        {
            var json = await _runtime.Agent.SerializeSessionAsync(
                _runtime.Session,
                AgentAbstractionsJsonUtilities.DefaultOptions,
                cancellationToken);
            _lastSessionJson = json.GetRawText();
            return _lastSessionJson;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "导出会话失败");
            return _lastSessionJson;
        }
    }

    public async Task RestoreSessionAsync(string? sessionJson, CancellationToken cancellationToken = default)
    {
        _recentUserInputs.Clear();
        if (string.IsNullOrWhiteSpace(sessionJson) || _runtime is null)
        {
            _lastSessionJson = sessionJson;
            RaiseChanged();
            return;
        }

        try
        {
            var element = JsonDocument.Parse(sessionJson).RootElement.Clone();
            _runtime.Session = await _runtime.Agent.DeserializeSessionAsync(
                element,
                AgentAbstractionsJsonUtilities.DefaultOptions,
                cancellationToken);
            _lastSessionJson = sessionJson;
            _lastError = null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "恢复会话失败");
        }

        RaiseChanged();
    }

    public Task SwitchConversationAsync(string? sessionJson, CancellationToken cancellationToken = default)
    {
        _recentUserInputs.Clear();
        return string.IsNullOrWhiteSpace(sessionJson)
            ? ResetSessionAsync(cancellationToken)
            : RestoreSessionAsync(sessionJson, cancellationToken);
    }

    public async Task SendAsync(string input, IProgress<AgentStreamEvent> progress, CancellationToken cancellationToken)
    {
        var debugEnabled = AgentDebugModeHelper.IsEnabled(_settings.Debug);
        _lastDebugTraceId = null;
        AgentDebugRecorder? recorder = null;

        var runtime = _runtime;
        if (runtime is null)
        {
            var error = string.IsNullOrWhiteSpace(_lastError)
                ? "Agent 尚未就绪，请在设置中配置 API Key 与模型。"
                : _lastError!;
            if (debugEnabled)
            {
                recorder = StartDebugTrace(input, AgentDebugMode.Normal);
                recorder.AddEvent(new AgentEventTrace
                {
                    Kind = "Error",
                    Text = error,
                });
                recorder.Finish(AgentDebugTraceStatus.Error, null, error);
                _debugStore.Complete(recorder.Trace);
                AgentDebugContext.Current = null;
            }

            progress.Report(new AgentStreamEvent(AgentStreamEventKind.Error, error));
            return;
        }

        var debugMode = runtime.KnowledgeQa is not null ? AgentDebugMode.KnowledgeQa : AgentDebugMode.Normal;
        if (debugEnabled)
        {
            recorder = StartDebugTrace(input, debugMode);
            AgentDebugContext.Current = recorder;
        }

        var effectiveProgress = recorder is null
            ? progress
            : new DebugRecordingProgress(progress, recorder);

        _isRunning = true;
        RaiseChanged();

        var runOptions = new ChatClientAgentRunOptions(_runOptions.Clone());
        var qa = runtime.KnowledgeQa;

        try
        {
            if (qa is not null)
            {
                await SendKnowledgeQaAsync(runtime, qa, input, effectiveProgress, runOptions, cancellationToken);
                return;
            }

            await StreamAgentUpdatesAsync(runtime.Agent, runtime.Session, input, runOptions, effectiveProgress, cancellationToken);
        }
        catch (OperationCanceledException ex)
        {
            if (recorder is not null)
            {
                recorder.Finish(AgentDebugTraceStatus.Cancelled, recorder.CurrentAssistantText, ex.Message);
            }

            throw;
        }
        catch (Exception ex)
        {
            if (qa is not null)
            {
                qa.ClearEvidence();
            }

            _logger.LogError(ex, "运行失败");
            effectiveProgress.Report(new AgentStreamEvent(AgentStreamEventKind.Error, ex.Message));
        }
        finally
        {
            if (qa is not null)
            {
                qa.ClearEvidence();
            }

            if (recorder is not null)
            {
                if (recorder.Trace.Status == AgentDebugTraceStatus.Running)
                {
                    if (recorder.IsZeroHit)
                    {
                        recorder.Finish(
                            AgentDebugTraceStatus.ZeroHit,
                            recorder.CurrentAssistantText,
                            error: null);
                    }
                    else if (recorder.HasErrorEvent)
                    {
                        recorder.Finish(
                            AgentDebugTraceStatus.Error,
                            recorder.CurrentAssistantText,
                            recorder.ErrorEventText);
                    }
                    else
                    {
                        recorder.Finish(
                            AgentDebugTraceStatus.Completed,
                            recorder.CurrentAssistantText,
                            error: null);
                    }
                }

                _debugStore.Complete(recorder.Trace);
                AgentDebugContext.Current = null;
            }

            _isRunning = false;
            RaiseChanged();
        }
    }

    private AgentDebugRecorder StartDebugTrace(string input, AgentDebugMode mode)
    {
        _debugStore.Configure(_settings.Debug);
        var recorder = _debugStore.BeginTraceRecorder(
            input,
            mode,
            BuildConfigSnapshot(mode),
            _settings.Debug);
        _lastDebugTraceId = recorder.TraceId;
        return recorder;
    }

    private AgentConfigSnapshot BuildConfigSnapshot(AgentDebugMode mode)
    {
        var snapshot = new AgentConfigSnapshot
        {
            Mode = mode,
            KnowledgeQaEnabled = _settings.KnowledgeQa.Enabled,
            ModelDisplay = CurrentModel,
            SystemPrompt = _settings.SystemPrompt,
            RequestedTemperature = _settings.Temperature,
            EffectiveTemperature = _runOptions.Temperature,
            RequestedMaxOutputTokens = _settings.MaxOutputTokens,
            EffectiveMaxOutputTokens = _runOptions.MaxOutputTokens,
        };

        if (_toolRegistry is not null)
        {
            foreach (var set in _toolRegistry.ToolSets)
            {
                snapshot.ConfiguredToolSets.Add(new ConfiguredToolSetTrace
                {
                    Id = set.Id,
                    DisplayName = set.DisplayName,
                    Enabled = set.Enabled,
                    RequireConfirmation = set.RequireConfirmation,
                    Status = set.Status.ToString(),
                    ToolNames = set.Tools.Select(tool => tool.Name).ToList(),
                });
            }
        }

        return snapshot;
    }

    private async Task SendKnowledgeQaAsync(
        AgentRuntime runtime,
        KnowledgeQaRuntime qa,
        string input,
        IProgress<AgentStreamEvent> progress,
        ChatClientAgentRunOptions runOptions,
        CancellationToken cancellationToken)
    {
        progress.Report(new AgentStreamEvent(AgentStreamEventKind.Status, "正在检索知识库…"));

        var query = QaQueryBuilder.Build(input, _recentUserInputs, qa.RecentTurns);
        _recentUserInputs.Add(input);
        if (_recentUserInputs.Count > 2)
        {
            _recentUserInputs.RemoveAt(0);
        }

        KnowledgeQaRetrieval retrieval;
        try
        {
            retrieval = await qa.RetrieveAsync(query, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "知识库检索失败");
            var message = ex is KnowledgeQaRetrievalException
                ? ex.Message
                : $"知识库检索失败：{ex.Message}";
            progress.Report(new AgentStreamEvent(AgentStreamEventKind.Error, message));
            return;
        }

        if (retrieval.Sources.Count == 0)
        {
            // 零命中确定性拒答：不调用生成模型、不调用任何工具
            AgentDebugContext.Current?.MarkZeroHit();
            var libraryEmpty = !qa.HasAnyReadyDocument();
            progress.Report(new AgentStreamEvent(
                AgentStreamEventKind.AssistantText,
                KnowledgeQaPrompts.BuildNoEvidence(libraryEmpty)));
            return;
        }

        progress.Report(new AgentStreamEvent(AgentStreamEventKind.Status, "正在生成回答…"));

        // 来源（含图片元数据）在正文开始输出前就发给 UI，
        // 这样流式渲染 Markdown 图片引用时能立即解析并显示图片，而不是等回答全部结束。
        var displaySources = retrieval.Sources.Select(qa.ToDisplaySource).ToList();
        progress.Report(new AgentStreamEvent(
            AgentStreamEventKind.QaSources,
            string.Empty,
            null,
            displaySources));

        qa.SetEvidence(retrieval.Sources);
        try
        {
            await StreamAgentUpdatesAsync(
                runtime.Agent,
                runtime.Session,
                input,
                runOptions,
                progress,
                cancellationToken);
        }
        finally
        {
            qa.ClearEvidence();
        }
    }

    private static async Task StreamAgentUpdatesAsync(
        AIAgent agent,
        AgentSession session,
        string input,
        ChatClientAgentRunOptions runOptions,
        IProgress<AgentStreamEvent> progress,
        CancellationToken cancellationToken)
    {
        await foreach (var update in agent.RunStreamingAsync(input, session, runOptions, cancellationToken))
        {
            if (!string.IsNullOrEmpty(update.Text))
            {
                progress.Report(new AgentStreamEvent(AgentStreamEventKind.AssistantText, update.Text));
            }

            foreach (var content in update.Contents)
            {
                if (content is FunctionCallContent functionCall)
                {
                    progress.Report(new AgentStreamEvent(AgentStreamEventKind.ToolCall, string.Empty, functionCall.Name));
                }
                else if (content is FunctionResultContent functionResult)
                {
                    progress.Report(new AgentStreamEvent(
                        AgentStreamEventKind.ToolResult,
                        functionResult.Result?.ToString() ?? string.Empty,
                        null));
                }
            }
        }
    }

    private void RaiseChanged()
    {
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>旁路记录 Agent 事件后再原样转发给 UI 进度回调。</summary>
    private sealed class DebugRecordingProgress : IProgress<AgentStreamEvent>
    {
        private readonly IProgress<AgentStreamEvent> _inner;
        private readonly AgentDebugRecorder _recorder;

        public DebugRecordingProgress(IProgress<AgentStreamEvent> inner, AgentDebugRecorder recorder)
        {
            _inner = inner;
            _recorder = recorder;
        }

        public void Report(AgentStreamEvent value)
        {
            try
            {
                var evt = new AgentEventTrace
                {
                    Timestamp = DateTimeOffset.Now,
                    Kind = value.Kind.ToString(),
                    Text = value.Text ?? string.Empty,
                    ToolName = value.ToolName,
                };

                if (value.Kind == AgentStreamEventKind.QaSources && value.Sources is not null)
                {
                    evt.SourceSummaries = value.Sources
                        .Select(source => $"[{source.Rank}] {source.DocTitle} · {source.SectionPath}")
                        .ToList();
                    evt.Text = $"{value.Sources.Count} 条来源";
                }

                _recorder.AddEvent(evt);
            }
            catch
            {
                // 调试记录失败不影响正常输出。
            }

            _inner.Report(value);
        }
    }

    private static ModelConfig? ResolveSelectedModel(AppSettings settings)
    {
        var reference = settings.DefaultModel;
        if (reference is null || reference.IsEmpty)
        {
            return null;
        }

        var provider = settings.Providers.FirstOrDefault(
            p => string.Equals(p.Id, reference.ProviderId, StringComparison.OrdinalIgnoreCase));
        return provider?.Models.FirstOrDefault(
            m => string.Equals(m.Id, reference.ModelId, StringComparison.OrdinalIgnoreCase));
    }
}
