using Microsoft.Agents.AI;

namespace RackAgent.Services;

public sealed class AgentRuntime
{
    public AgentRuntime(AIAgent agent, AgentSession session, KnowledgeQaRuntime? knowledgeQa = null)
    {
        Agent = agent;
        Session = session;
        KnowledgeQa = knowledgeQa;
    }

    public AIAgent Agent { get; }

    public AgentSession Session { get; set; }

    public KnowledgeQaRuntime? KnowledgeQa { get; }
}
