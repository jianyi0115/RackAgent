using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using RackAgent.KnowledgeQa;
using RackAgent.KnowledgeQa.Prompts;
using RackAgent.KnowledgeQa.Retrieval;
using RackAgent.Models;

namespace RackAgent.Services;

/// <summary>模式二：多轮对话编排（查询理解、证据复用、有界补充检索和澄清）。</summary>
public sealed class ConversationalQaMode : KnowledgeQaModeBase
{
    private const int MaxDialogueEntries = 12;
    private const int MaxDialogueTextChars = 800;

    public override string Id => KnowledgeQaOptions.ModeConversational;

    public override async Task<AgentRuntime> CreateRuntimeAsync(
        KnowledgeQaModeBuildContext context,
        CancellationToken cancellationToken)
    {
        var (agent, session, history) = await CreateStrictQaAgentAsync(
            context,
            KnowledgeQaPrompts.ConversationalInstructions,
            cancellationToken).ConfigureAwait(false);
        return new AgentRuntime(agent, session, context.QaRuntime, this, history);
    }

    public override async Task<KnowledgeQaTurnResult> ExecuteTurnAsync(
        KnowledgeQaTurnContext context,
        CancellationToken cancellationToken)
    {
        var qa = context.Qa;
        var options = context.Options;
        var state = context.QaState;
        var logger = qa.Engine.Logger;

        var hasHistory = state.RecentDialogue.Count > 0 || context.RecentUserInputs.Count > 0;
        QaQueryPlan plan;
        try
        {
            if (options.EnableQueryRewrite && hasHistory)
            {
                context.Progress.Report(new AgentStreamEvent(AgentStreamEventKind.Status, "正在理解问题…"));
                var planner = new QaQueryPlanner(GetRetrievalClient(qa), logger);
                plan = await planner.PlanAsync(
                    context.Input,
                    state,
                    context.RecentUserInputs,
                    options.ConversationHistoryTurns,
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                plan = new QaQueryPlan
                {
                    ResolvedQuery = context.Input.Trim(),
                    Intent = QaPlanIntent.NewQuestion,
                    NeedsRetrieval = true,
                    ReusePreviousEvidence = options.ReusePreviousEvidence && state.RecentEvidenceRefs.Count > 0,
                };
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            RememberInput(context);
            context.Progress.Report(new AgentStreamEvent(AgentStreamEventKind.Error, $"知识库检索失败：{ex.Message}"));
            return new KnowledgeQaTurnResult(KnowledgeQaTurnOutcome.Error, Array.Empty<QaSource>());
        }

        if (plan.TopicShift)
        {
            state.ActiveTopic = null;
            state.ActiveDocIds.Clear();
            state.RecentEvidenceRefs.Clear();
            state.PendingClarification = null;
        }

        if (options.EnableClarification &&
            plan.Intent == QaPlanIntent.Clarify &&
            !string.IsNullOrWhiteSpace(plan.ClarificationQuestion))
        {
            return EmitClarification(context, plan.ClarificationQuestion);
        }

        if (plan.Intent == QaPlanIntent.OutOfScope && !plan.NeedsRetrieval)
        {
            return EmitNoEvidence(context);
        }

        if (plan.Intent == QaPlanIntent.DocumentLookup)
        {
            return EmitDocumentLookup(context);
        }

        var primary = new List<QaSource>();
        var reused = new List<QaSource>();
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        var degraded = false;

        void AddSources(List<QaSource> target, IEnumerable<QaSource> sources)
        {
            foreach (var source in sources)
            {
                var key = source.DocId + "\u001f" + source.NodeId;
                if (seenKeys.Add(key))
                {
                    target.Add(source);
                }
            }
        }

        if (plan.NeedsRetrieval)
        {
            context.Progress.Report(new AgentStreamEvent(AgentStreamEventKind.Status, "正在检索知识库…"));
            try
            {
                var request = new KnowledgeQaRetrievalRequest(
                    string.IsNullOrWhiteSpace(plan.ResolvedQuery) ? context.Input : plan.ResolvedQuery,
                    DocIds: plan.DocIds.Count > 0 ? plan.DocIds : null,
                    ModuleFilter: plan.Module,
                    TopK: options.TopKChapters);
                var retrieval = await qa.RetrieveAsync(request, cancellationToken).ConfigureAwait(false);
                degraded |= retrieval.Degraded;
                AddSources(primary, retrieval.Sources);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                RememberInput(context);
                var message = ex is KnowledgeQaRetrievalException
                    ? ex.Message
                    : $"知识库检索失败：{ex.Message}";
                context.Progress.Report(new AgentStreamEvent(AgentStreamEventKind.Error, message));
                return new KnowledgeQaTurnResult(KnowledgeQaTurnOutcome.Error, Array.Empty<QaSource>());
            }
        }

        if (options.ReusePreviousEvidence &&
            plan.ReusePreviousEvidence &&
            state.RecentEvidenceRefs.Count > 0)
        {
            var restored = qa.RehydrateEvidence(state.RecentEvidenceRefs);
            AddSources(reused, restored);
        }

        if (primary.Count > 0 || reused.Count > 0)
        {
            if (options.MaxSupplementalRetrievalRounds > 0)
            {
                var planner = new QaQueryPlanner(GetRetrievalClient(qa), logger);
                for (var round = 0; round < options.MaxSupplementalRetrievalRounds; round++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var currentEvidence = primary.Concat(reused).ToList();
                    var evaluation = await planner.EvaluateSufficiencyAsync(
                        plan.ResolvedQuery,
                        context.Input,
                        state,
                        currentEvidence,
                        cancellationToken).ConfigureAwait(false);
                    if (evaluation.Sufficient)
                    {
                        break;
                    }

                    var queries = evaluation.SupplementaryQueries.ToList();
                    if (queries.Count == 0 && string.IsNullOrWhiteSpace(evaluation.TargetDocId))
                    {
                        break;
                    }

                    if (queries.Count == 0)
                    {
                        queries.Add(string.IsNullOrWhiteSpace(plan.ResolvedQuery) ? context.Input : plan.ResolvedQuery);
                    }

                    context.Progress.Report(new AgentStreamEvent(AgentStreamEventKind.Status, "正在补充检索…"));
                    var added = false;
                    foreach (var query in queries.Take(2))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        IReadOnlyList<string>? docIds = null;
                        if (!string.IsNullOrWhiteSpace(evaluation.TargetDocId))
                        {
                            docIds = new[] { evaluation.TargetDocId };
                        }

                        try
                        {
                            var request = new KnowledgeQaRetrievalRequest(
                                query,
                                DocIds: docIds,
                                ModuleFilter: plan.Module,
                                ExcludeNodeKeys: seenKeys.ToList(),
                                TopK: options.TopKChapters);
                            var supplemental = await qa.RetrieveAsync(request, cancellationToken).ConfigureAwait(false);
                            degraded |= supplemental.Degraded;
                            var before = primary.Count;
                            AddSources(primary, supplemental.Sources);
                            if (primary.Count > before)
                            {
                                added = true;
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            logger?.LogWarning(ex, "补充检索失败，继续使用已有证据");
                        }
                    }

                    if (!added)
                    {
                        break;
                    }
                }
            }
        }

        var sources = SelectEvidence(primary.Concat(reused), options.TopKChapters);
        if (sources.Count == 0)
        {
            return EmitNoEvidence(context);
        }

        context.Progress.Report(new AgentStreamEvent(AgentStreamEventKind.Status, "正在生成回答…"));
        EmitSources(context, sources);

        qa.SetEvidence(sources);
        string answer;
        try
        {
            answer = await AgentStreamingHelper.StreamUpdatesAsync(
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

        UpdateStateAfterAnswer(state, context.Input, answer, sources, options);
        RememberInput(context);
        return new KnowledgeQaTurnResult(KnowledgeQaTurnOutcome.Answered, sources, degraded);
    }

    private KnowledgeQaTurnResult EmitNoEvidence(KnowledgeQaTurnContext context)
    {
        var qa = context.Qa;
        var state = context.QaState;
        AgentDebugContext.Current?.MarkZeroHit();
        var libraryEmpty = !qa.HasAnyReadyDocument();
        var refusal = KnowledgeQaPrompts.BuildNoEvidence(libraryEmpty);
        context.Progress.Report(new AgentStreamEvent(AgentStreamEventKind.AssistantText, refusal));
        state.PendingClarification = null;
        state.LastOutcome = KnowledgeQaTurnOutcome.NoEvidence.ToString();
        AddDialogue(state, "user", context.Input);
        AddDialogue(state, "assistant", refusal);
        AppendHistoryTurn(context.Runtime, context.Input, refusal);
        RememberInput(context);
        return new KnowledgeQaTurnResult(KnowledgeQaTurnOutcome.NoEvidence, Array.Empty<QaSource>());
    }

    private KnowledgeQaTurnResult EmitClarification(KnowledgeQaTurnContext context, string question)
    {
        var state = context.QaState;
        context.Progress.Report(new AgentStreamEvent(AgentStreamEventKind.Status, "需要补充信息"));
        context.Progress.Report(new AgentStreamEvent(AgentStreamEventKind.AssistantText, question));
        state.PendingClarification = question;
        state.LastOutcome = KnowledgeQaTurnOutcome.Clarified.ToString();
        AddDialogue(state, "user", context.Input);
        AddDialogue(state, "assistant", question);
        AppendHistoryTurn(context.Runtime, context.Input, question);
        RememberInput(context);
        return new KnowledgeQaTurnResult(KnowledgeQaTurnOutcome.Clarified, Array.Empty<QaSource>());
    }

    private KnowledgeQaTurnResult EmitDocumentLookup(KnowledgeQaTurnContext context)
    {
        var state = context.QaState;
        var docs = context.Qa.GetReadyDocuments();
        string text;
        if (docs.Count == 0)
        {
            text = KnowledgeQaPrompts.BuildNoEvidence(libraryEmpty: true);
        }
        else
        {
            var lines = new List<string> { "当前知识库可用的文档：" };
            for (var i = 0; i < docs.Count; i++)
            {
                var doc = docs[i];
                var version = string.IsNullOrWhiteSpace(doc.Version) ? string.Empty : $" v{doc.Version}";
                var module = string.IsNullOrWhiteSpace(doc.ModuleName) ? string.Empty : $"（{doc.ModuleName}）";
                lines.Add($"{i + 1}. 《{doc.Title}》{version}{module}");
            }

            text = string.Join('\n', lines);
        }

        context.Progress.Report(new AgentStreamEvent(AgentStreamEventKind.AssistantText, text));
        state.LastOutcome = docs.Count == 0 ? KnowledgeQaTurnOutcome.NoEvidence.ToString() : KnowledgeQaTurnOutcome.Answered.ToString();
        state.PendingClarification = null;
        AddDialogue(state, "user", context.Input);
        AddDialogue(state, "assistant", text);
        AppendHistoryTurn(context.Runtime, context.Input, text);
        RememberInput(context);
        return new KnowledgeQaTurnResult(
            docs.Count == 0 ? KnowledgeQaTurnOutcome.NoEvidence : KnowledgeQaTurnOutcome.Answered,
            Array.Empty<QaSource>());
    }

    private static void UpdateStateAfterAnswer(
        ConversationQaState state,
        string input,
        string answer,
        IReadOnlyList<QaSource> sources,
        KnowledgeQaOptions options)
    {
        state.ActiveTopic = input.Trim();
        state.ActiveDocIds = sources
            .Select(source => source.DocId)
            .Distinct(StringComparer.Ordinal)
            .Take(Math.Max(1, options.MaxCandidateDocs))
            .ToList();
        var turn = state.RecentEvidenceRefs.Count == 0
            ? 1
            : state.RecentEvidenceRefs.Max(item => item.LastUsedTurn) + 1;
        state.RecentEvidenceRefs = sources
            .Select(source => new EvidenceRef
            {
                DocId = source.DocId,
                NodeId = source.NodeId,
                LastUsedTurn = turn,
            })
            .ToList();
        state.PendingClarification = null;
        state.LastOutcome = KnowledgeQaTurnOutcome.Answered.ToString();
        AddDialogue(state, "user", input);
        AddDialogue(state, "assistant", answer);
    }

    private static List<QaSource> SelectEvidence(IEnumerable<QaSource> candidates, int topK)
    {
        var selected = new List<QaSource>();
        var totalChars = 0;
        foreach (var candidate in candidates)
        {
            if (selected.Count >= topK)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(candidate.Text) || candidate.Text.Length > KnowledgeQaConstants.MaxEvidenceChars)
            {
                continue;
            }

            if (selected.Count > 0 && totalChars + candidate.Text.Length > KnowledgeQaConstants.MaxEvidenceChars)
            {
                continue;
            }

            selected.Add(candidate with { Rank = selected.Count + 1 });
            totalChars += candidate.Text.Length;
        }

        return selected;
    }

    private static IChatClient GetRetrievalClient(KnowledgeQaRuntime qa) =>
        qa.Engine.NavigationChatClient ?? qa.Engine.ChatClient
        ?? throw new KnowledgeQaRetrievalException("知识库检索失败：尚未配置默认模型，请先在设置中选择。");

    private static void RememberInput(KnowledgeQaTurnContext context)
    {
        if (string.IsNullOrWhiteSpace(context.Input))
        {
            return;
        }

        context.RecentUserInputs.Add(context.Input);
        while (context.RecentUserInputs.Count > 2)
        {
            context.RecentUserInputs.RemoveAt(0);
        }
    }

    private static void AddDialogue(ConversationQaState state, string role, string? text)
    {
        var trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length > MaxDialogueTextChars)
        {
            trimmed = trimmed[..MaxDialogueTextChars];
        }

        state.RecentDialogue.Add(new QaDialogueEntry { Role = role, Text = trimmed });
        while (state.RecentDialogue.Count > MaxDialogueEntries)
        {
            state.RecentDialogue.RemoveAt(0);
        }
    }
}
