using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using RackAgent.KnowledgeQa;
using RackAgent.KnowledgeQa.Prompts;
using RackAgent.KnowledgeQa.Retrieval;
using RackAgent.Models;

namespace RackAgent.Services;

/// <summary>当前已实现的固定流水线模式：单次预检 → 零命中固定拒答 → 注入证据 → 生成。</summary>
public sealed class FixedPipelineQaMode : KnowledgeQaModeBase
{
    public override string Id => KnowledgeQaOptions.ModeFixedPipeline;

    public override async Task<AgentRuntime> CreateRuntimeAsync(
        KnowledgeQaModeBuildContext context,
        CancellationToken cancellationToken)
    {
        var (agent, session, history) = await CreateStrictQaAgentAsync(
            context,
            KnowledgeQaPrompts.Instructions,
            cancellationToken).ConfigureAwait(false);
        return new AgentRuntime(agent, session, context.QaRuntime, this, history);
    }

    public override async Task<KnowledgeQaTurnResult> ExecuteTurnAsync(
        KnowledgeQaTurnContext context,
        CancellationToken cancellationToken)
    {
        var qa = context.Qa;
        context.Progress.Report(new AgentStreamEvent(AgentStreamEventKind.Status, "正在检索知识库…"));

        var query = QaQueryBuilder.Build(context.Input, context.RecentUserInputs, qa.RecentTurns);
        context.RecentUserInputs.Add(context.Input);
        if (context.RecentUserInputs.Count > 2)
        {
            context.RecentUserInputs.RemoveAt(0);
        }

        KnowledgeQaRetrieval retrieval;
        try
        {
            retrieval = await qa.RetrieveAsync(query, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var message = ex is KnowledgeQaRetrievalException
                ? ex.Message
                : $"知识库检索失败：{ex.Message}";
            context.Progress.Report(new AgentStreamEvent(AgentStreamEventKind.Error, message));
            return new KnowledgeQaTurnResult(KnowledgeQaTurnOutcome.Error, Array.Empty<QaSource>());
        }

        if (retrieval.Sources.Count == 0)
        {
            // 零命中确定性拒答：不调用生成模型、不调用任何工具
            AgentDebugContext.Current?.MarkZeroHit();
            var libraryEmpty = !qa.HasAnyReadyDocument();
            context.Progress.Report(new AgentStreamEvent(
                AgentStreamEventKind.AssistantText,
                KnowledgeQaPrompts.BuildNoEvidence(libraryEmpty)));
            return new KnowledgeQaTurnResult(KnowledgeQaTurnOutcome.NoEvidence, Array.Empty<QaSource>(), retrieval.Degraded);
        }

        context.Progress.Report(new AgentStreamEvent(AgentStreamEventKind.Status, "正在生成回答…"));

        // 来源（含图片元数据）在正文开始输出前就发给 UI，
        // 这样流式渲染 Markdown 图片引用时能立即解析并显示图片，而不是等回答全部结束。
        EmitSources(context, retrieval.Sources);

        qa.SetEvidence(retrieval.Sources);
        try
        {
            await AgentStreamingHelper.StreamUpdatesAsync(
                context.Runtime.Agent,
                context.Runtime.Session,
                context.Input,
                context.RunOptions,
                context.Progress,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            qa.ClearEvidence();
        }

        return new KnowledgeQaTurnResult(KnowledgeQaTurnOutcome.Answered, retrieval.Sources, retrieval.Degraded);
    }
}
