using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using RackAgent.KnowledgeQa;
using RackAgent.KnowledgeQa.Prompts;
using RackAgent.KnowledgeQa.Retrieval;
using RackAgent.Models;

namespace RackAgent.Services;

public sealed class AgentService : IAgentService
{
    private readonly IAgentFactory _factory;
    private readonly ILogger<AgentService> _logger;

    private AgentRuntime? _runtime;
    private AppSettings _settings = new();
    private ChatOptions _runOptions = new();
    private bool _isRunning;
    private string? _lastError;
    private string? _lastSessionJson;
    private readonly List<string> _recentUserInputs = new();

    public AgentService(IAgentFactory factory, ILogger<AgentService> logger)
    {
        _factory = factory;
        _logger = logger;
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
        var runtime = _runtime;
        if (runtime is null)
        {
            progress.Report(new AgentStreamEvent(
                AgentStreamEventKind.Error,
                string.IsNullOrWhiteSpace(_lastError)
                    ? "Agent 尚未就绪，请在设置中配置 API Key 与模型。"
                    : _lastError));
            return;
        }

        _isRunning = true;
        RaiseChanged();

        var runOptions = new ChatClientAgentRunOptions(_runOptions.Clone());
        var qa = runtime.KnowledgeQa;

        try
        {
            if (qa is not null)
            {
                await SendKnowledgeQaAsync(runtime, qa, input, progress, runOptions, cancellationToken);
                return;
            }

            await StreamAgentUpdatesAsync(runtime.Agent, runtime.Session, input, runOptions, progress, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (qa is not null)
            {
                qa.ClearEvidence();
            }

            _logger.LogError(ex, "运行失败");
            progress.Report(new AgentStreamEvent(AgentStreamEventKind.Error, ex.Message));
        }
        finally
        {
            if (qa is not null)
            {
                qa.ClearEvidence();
            }

            _isRunning = false;
            RaiseChanged();
        }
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
            var libraryEmpty = !qa.HasAnyReadyDocument();
            progress.Report(new AgentStreamEvent(
                AgentStreamEventKind.AssistantText,
                KnowledgeQaPrompts.BuildNoEvidence(libraryEmpty)));
            return;
        }

        progress.Report(new AgentStreamEvent(AgentStreamEventKind.Status, "正在生成回答…"));
        qa.SetEvidence(retrieval.Sources);
        var streamCompleted = false;
        try
        {
            await StreamAgentUpdatesAsync(
                runtime.Agent,
                runtime.Session,
                input,
                runOptions,
                progress,
                cancellationToken);
            streamCompleted = true;
        }
        finally
        {
            qa.ClearEvidence();
        }

        if (streamCompleted)
        {
            var displaySources = retrieval.Sources.Select(qa.ToDisplaySource).ToList();
            progress.Report(new AgentStreamEvent(
                AgentStreamEventKind.QaSources,
                string.Empty,
                null,
                displaySources));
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
