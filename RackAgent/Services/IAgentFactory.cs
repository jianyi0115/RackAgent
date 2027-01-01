using RackAgent.Models;

namespace RackAgent.Services;

public interface IAgentFactory
{
    Task<AgentRuntime> CreateAsync(
        AppSettings settings,
        CancellationToken cancellationToken = default);
}
