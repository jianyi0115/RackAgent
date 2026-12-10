using RackAgent.Models;
using Microsoft.Agents.AI;

namespace RackAgent.Services;

public interface IAgentFactory
{
    Task<(AIAgent Agent, AgentSession Session)> CreateAsync(
        AppSettings settings,
        CancellationToken cancellationToken = default);
}
