using RackAgent.Models;

namespace RackAgent.Services;

public interface IAgentService
{
    bool IsRunning { get; }

    bool IsAgentReady { get; }

    string? CurrentModel { get; }

    Task ApplySettingsAsync(AppSettings settings, CancellationToken cancellationToken = default);

    Task ResetSessionAsync(CancellationToken cancellationToken = default);

    Task<string?> ExportSessionAsync(CancellationToken cancellationToken = default);

    Task RestoreSessionAsync(string? sessionJson, CancellationToken cancellationToken = default);

    Task SendAsync(string input, IProgress<AgentStreamEvent> progress, CancellationToken cancellationToken);

    event EventHandler? Changed;
}
