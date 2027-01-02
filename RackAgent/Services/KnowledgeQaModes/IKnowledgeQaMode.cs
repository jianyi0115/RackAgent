using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using RackAgent.KnowledgeQa;
using RackAgent.Models;

namespace RackAgent.Services;

public enum KnowledgeQaTurnOutcome
{
    Answered,
    NoEvidence,
    Clarified,
    Cancelled,
    Error,
}

public sealed record KnowledgeQaTurnResult(
    KnowledgeQaTurnOutcome Outcome,
    IReadOnlyList<QaSource> Sources,
    bool Degraded = false);

public sealed class KnowledgeQaModeBuildContext
{
    public required AppSettings Settings { get; init; }
    public required KnowledgeQaOptions Options { get; init; }
    public required IChatClient GenerationClient { get; init; }
    public required KnowledgeQaRuntime QaRuntime { get; init; }
    public required IToolSetRegistry ToolRegistry { get; init; }
    public required IToolConfirmationService Confirmation { get; init; }
    public required ILoggerFactory LoggerFactory { get; init; }
}

public sealed class KnowledgeQaTurnContext
{
    public required AgentRuntime Runtime { get; init; }
    public required KnowledgeQaRuntime Qa { get; init; }
    public required AppSettings Settings { get; init; }
    public required KnowledgeQaOptions Options { get; init; }
    public required string Input { get; init; }
    public required IProgress<AgentStreamEvent> Progress { get; init; }
    public required ChatClientAgentRunOptions RunOptions { get; init; }
    public required List<string> RecentUserInputs { get; init; }
    public required ConversationQaState QaState { get; init; }
}

public interface IKnowledgeQaMode
{
    string Id { get; }

    Task<AgentRuntime> CreateRuntimeAsync(
        KnowledgeQaModeBuildContext context,
        CancellationToken cancellationToken);

    Task<KnowledgeQaTurnResult> ExecuteTurnAsync(
        KnowledgeQaTurnContext context,
        CancellationToken cancellationToken);
}

public sealed class KnowledgeQaModeRegistry
{
    private readonly Dictionary<string, IKnowledgeQaMode> _modes = new(StringComparer.OrdinalIgnoreCase);

    public KnowledgeQaModeRegistry(IEnumerable<IKnowledgeQaMode> modes)
    {
        foreach (var mode in modes)
        {
            _modes[mode.Id] = mode;
        }
    }

    public IReadOnlyCollection<string> RegisteredModes => _modes.Keys;

    public IKnowledgeQaMode Resolve(string? modeId)
    {
        var normalized = (modeId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalized) ||
            !_modes.TryGetValue(normalized, out var mode))
        {
            throw new InvalidOperationException($"知识库应用模式未实现或非法：{modeId}。");
        }

        return mode;
    }

    public static KnowledgeQaModeRegistry CreateDefault(ILoggerFactory loggerFactory) =>
        new(new IKnowledgeQaMode[]
        {
            new FixedPipelineQaMode(),
            new ConversationalQaMode(),
            new ToolCallingQaMode(),
        });
}
