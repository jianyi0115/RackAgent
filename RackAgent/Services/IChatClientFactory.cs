using RackAgent.Models;
using Microsoft.Extensions.AI;

namespace RackAgent.Services;

/// <summary>
/// 按提供商类型构造 <see cref="IChatClient"/>。新增接入方式时只加实现，不改 <see cref="AgentFactory"/>。
/// </summary>
public interface IChatClientFactory
{
    ProviderKind Kind { get; }

    Task<IChatClient> CreateAsync(
        ModelProviderConfig provider,
        ModelConfig model,
        CancellationToken cancellationToken = default);
}
