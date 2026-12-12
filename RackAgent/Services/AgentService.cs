using System.Text.Json;
using RackAgent.Models;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace RackAgent.Services;

public sealed class AgentService : IAgentService
{
    private readonly IAgentFactory _factory;
    private readonly ILogger<AgentService> _logger;

    private AIAgent? _agent;
    private AgentSession? _session;
    private AppSettings _settings = new();
    private ChatOptions _runOptions = new();
    private bool _isRunning;
    private string? _lastError;
    private string? _lastSessionJson;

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

    public bool IsAgentReady => _agent != null && _session != null;

    public bool IsRunning => _isRunning;

    public async Task ApplySettingsAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        if (_agent is not null && _session is not null)
        {
            try
            {
                var previous = await _agent.SerializeSessionAsync(
                    _session,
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
            var (agent, session) = await _factory.CreateAsync(_settings, cancellationToken);

            if (!string.IsNullOrWhiteSpace(_lastSessionJson))
            {
                try
                {
                    var element = JsonDocument.Parse(_lastSessionJson).RootElement.Clone();
                    session = await agent.DeserializeSessionAsync(
                        element,
                        AgentAbstractionsJsonUtilities.DefaultOptions,
                        cancellationToken);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "恢复会话状态失败，使用新会话");
                }
            }

            _agent = agent;
            _session = session;
            _lastError = null;
        }
        catch (Exception ex)
        {
            _agent = null;
            _session = null;
            _lastError = ex.Message;
            _logger.LogWarning(ex, "Agent 构建失败");
        }

        RaiseChanged();
    }

    public async Task ResetSessionAsync(CancellationToken cancellationToken = default)
    {
        _lastSessionJson = null;
        if (_agent is not null)
        {
            _session = await _agent.CreateSessionAsync(cancellationToken);
        }

        RaiseChanged();
    }

    public async Task<string?> ExportSessionAsync(CancellationToken cancellationToken = default)
    {
        if (_agent is null || _session is null)
        {
            return _lastSessionJson;
        }

        try
        {
            var json = await _agent.SerializeSessionAsync(
                _session,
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
        if (string.IsNullOrWhiteSpace(sessionJson) || _agent is null)
        {
            _lastSessionJson = sessionJson;
            RaiseChanged();
            return;
        }

        try
        {
            var element = JsonDocument.Parse(sessionJson).RootElement.Clone();
            _session = await _agent.DeserializeSessionAsync(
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
        return string.IsNullOrWhiteSpace(sessionJson)
            ? ResetSessionAsync(cancellationToken)
            : RestoreSessionAsync(sessionJson, cancellationToken);
    }

    public async Task SendAsync(string input, IProgress<AgentStreamEvent> progress, CancellationToken cancellationToken)
    {
        if (_agent is null || _session is null)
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

        try
        {
            await foreach (var update in _agent.RunStreamingAsync(input, _session, runOptions, cancellationToken))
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
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "运行失败");
            progress.Report(new AgentStreamEvent(AgentStreamEventKind.Error, ex.Message));
        }
        finally
        {
            _isRunning = false;
            RaiseChanged();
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
