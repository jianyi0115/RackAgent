using Microsoft.Agents.AI;

namespace RackAgent.Services;

public sealed class AgentRuntime
{
    public AgentRuntime(
        AIAgent agent,
        AgentSession session,
        KnowledgeQaRuntime? knowledgeQa = null,
        IKnowledgeQaMode? qaMode = null,
        InMemoryChatHistoryProvider? qaHistoryProvider = null)
    {
        Agent = agent;
        Session = session;
        KnowledgeQa = knowledgeQa;
        QaMode = qaMode;
        QaHistoryProvider = qaHistoryProvider;
    }

    public AIAgent Agent { get; }

    public AgentSession Session { get; set; }

    public KnowledgeQaRuntime? KnowledgeQa { get; }

    public IKnowledgeQaMode? QaMode { get; }

    public InMemoryChatHistoryProvider? QaHistoryProvider { get; }
}
