using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using RackAgent.KnowledgeQa;
using RackAgent.KnowledgeQa.Prompts;
using RackAgent.KnowledgeQa.Retrieval;
using RackAgent.Models;

namespace RackAgent.Services;

public enum QaPlanIntent
{
    NewQuestion,
    FollowUp,
    Compare,
    DocumentLookup,
    Meta,
    Clarify,
    OutOfScope,
}

public sealed class QaQueryPlan
{
    public string ResolvedQuery { get; init; } = string.Empty;
    public QaPlanIntent Intent { get; init; } = QaPlanIntent.NewQuestion;
    public bool NeedsRetrieval { get; init; } = true;
    public bool ReusePreviousEvidence { get; init; }
    public bool TopicShift { get; init; }
    public List<string> DocIds { get; init; } = new();
    public string? Module { get; init; }
    public string? Version { get; init; }
    public string? SectionPath { get; init; }
    public string? ClarificationQuestion { get; init; }
}

public sealed record EvidenceEvaluation(
    bool Sufficient,
    string? Missing,
    IReadOnlyList<string> SupplementaryQueries,
    string? TargetDocId)
{
    public static readonly EvidenceEvaluation SufficientResult = new(true, null, Array.Empty<string>(), null);
}

public sealed class QaQueryPlanner
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly IChatClient _chatClient;
    private readonly ILogger? _logger;

    public QaQueryPlanner(IChatClient chatClient, ILogger? logger = null)
    {
        _chatClient = chatClient;
        _logger = logger;
    }

    public async Task<QaQueryPlan> PlanAsync(
        string input,
        ConversationQaState state,
        IReadOnlyList<string> recentInputs,
        int historyTurns,
        CancellationToken ct)
    {
        try
        {
            var prompt = BuildPlanPrompt(input, state, recentInputs, historyTurns);
            var messages = new List<ChatMessage>
            {
                new(ChatRole.System, KnowledgeQaPrompts.QueryPlannerSystemPrompt),
                new(ChatRole.User, prompt),
            };
            var response = await _chatClient.GetResponseAsync(messages, null, ct).ConfigureAwait(false);
            var parsed = ParsePlan(response.Text ?? string.Empty, input);
            if (parsed is not null)
            {
                return parsed;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "知识库查询理解失败，使用确定性回退查询");
        }

        return BuildFallbackPlan(input, state, recentInputs, historyTurns);
    }

    public async Task<EvidenceEvaluation> EvaluateSufficiencyAsync(
        string query,
        string input,
        ConversationQaState state,
        IReadOnlyList<QaSource> evidence,
        CancellationToken ct)
    {
        try
        {
            var prompt = BuildEvaluationPrompt(query, input, state, evidence);
            var messages = new List<ChatMessage>
            {
                new(ChatRole.System, KnowledgeQaPrompts.EvidenceEvaluatorSystemPrompt),
                new(ChatRole.User, prompt),
            };
            var response = await _chatClient.GetResponseAsync(messages, null, ct).ConfigureAwait(false);
            var text = response.Text ?? string.Empty;
            var json = ExtractJsonObject(text);
            if (json is null)
            {
                return EvidenceEvaluation.SufficientResult;
            }

            var dto = JsonSerializer.Deserialize<EvaluationDto>(json, JsonOptions);
            if (dto is null)
            {
                return EvidenceEvaluation.SufficientResult;
            }

            var queries = (dto.SupplementaryQueries ?? new List<string>())
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .Select(item => item.Trim())
                .Distinct(StringComparer.Ordinal)
                .Take(3)
                .ToList();
            return new EvidenceEvaluation(
                dto.Sufficient ?? true,
                string.IsNullOrWhiteSpace(dto.Missing) ? null : dto.Missing.Trim(),
                queries,
                string.IsNullOrWhiteSpace(dto.TargetDocId) ? null : dto.TargetDocId.Trim());
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "知识库证据充分性评估失败，按已有证据继续");
            return EvidenceEvaluation.SufficientResult;
        }
    }

    private static string BuildPlanPrompt(
        string input,
        ConversationQaState state,
        IReadOnlyList<string> recentInputs,
        int historyTurns)
    {
        var builder = new StringBuilder();
        builder.AppendLine("任务：根据对话和状态理解当前用户问题。");
        builder.AppendLine("只输出严格 JSON，结构如下：");
        builder.AppendLine("""
            {
              "resolvedQuery": "可独立用于知识库检索的问题",
              "intent": "new_question|follow_up|compare|document_lookup|meta|clarify|out_of_scope",
              "needsRetrieval": true,
              "reusePreviousEvidence": false,
              "topicShift": false,
              "constraints": { "docId": null, "docIds": [], "module": null, "version": null, "sectionPath": null },
              "clarificationQuestion": null
            }
            """);
        builder.AppendLine("规则：");
        builder.AppendLine("1. resolvedQuery 必须补全“它/这个/第二步/刚才”等指代，但不得添加对话中没有的事实。");
        builder.AppendLine("2. 追问且当前问题指向上一轮内容时可把 reusePreviousEvidence 设为 true；明显切换主题时 topicShift=true。");
        builder.AppendLine("3. 只有用户明确指定文档/版本/模块时才填 constraints；否则填 null。");
        builder.AppendLine("4. 只有确实缺少必要消歧信息且需要用户补充时才使用 intent=clarify 并给出 clarificationQuestion。");
        builder.AppendLine($"当前用户输入：{input}");
        if (!string.IsNullOrWhiteSpace(state.ActiveTopic))
        {
            builder.AppendLine($"当前主题：{state.ActiveTopic}");
        }

        if (state.ActiveDocIds.Count > 0)
        {
            builder.AppendLine("活动文档 ID：" + string.Join(", ", state.ActiveDocIds));
        }

        if (!string.IsNullOrWhiteSpace(state.PendingClarification))
        {
            builder.AppendLine($"待澄清问题：{state.PendingClarification}");
        }

        var dialogue = state.RecentDialogue
            .TakeLast(Math.Max(1, historyTurns) * 2)
            .ToList();
        if (dialogue.Count > 0)
        {
            builder.AppendLine("最近对话：");
            foreach (var entry in dialogue)
            {
                builder.AppendLine($"{entry.Role}: {entry.Text}");
            }
        }
        else if (recentInputs.Count > 0 && historyTurns > 0)
        {
            builder.AppendLine("最近用户问题：");
            foreach (var item in recentInputs.TakeLast(Math.Min(historyTurns, recentInputs.Count)))
            {
                builder.AppendLine($"user: {item}");
            }
        }

        return builder.ToString();
    }

    private static string BuildEvaluationPrompt(
        string query,
        string input,
        ConversationQaState state,
        IReadOnlyList<QaSource> evidence)
    {
        var builder = new StringBuilder();
        builder.AppendLine("任务：判断当前证据是否足以回答当前问题。");
        builder.AppendLine("只输出严格 JSON，结构如下：");
        builder.AppendLine("""{"sufficient":true,"missing":null,"supplementaryQueries":[],"targetDocId":null}""");
        builder.AppendLine("规则：");
        builder.AppendLine("1. 只判断现有证据是否覆盖问题所需信息；不要自己回答问题。");
        builder.AppendLine("2. 不充分时给出 1-3 条补充检索查询，可附带需要优先检索的 targetDocId。");
        builder.AppendLine($"当前问题：{input}");
        if (!string.Equals(query, input, StringComparison.Ordinal))
        {
            builder.AppendLine($"检索查询：{query}");
        }

        var dialogue = state.RecentDialogue.TakeLast(4).ToList();
        if (dialogue.Count > 0)
        {
            builder.AppendLine("最近对话：");
            foreach (var entry in dialogue)
            {
                builder.AppendLine($"{entry.Role}: {entry.Text}");
            }
        }

        builder.AppendLine("当前证据：");
        foreach (var source in evidence)
        {
            var snippet = source.Text.Length > 240 ? source.Text[..240].ReplaceLineEndings(" ") : source.Text.ReplaceLineEndings(" ");
            builder.AppendLine($"[{source.Rank}] 《{source.DocTitle}》｜{source.SectionPath}｜{source.LocatorKind} {source.LocatorStart}-{source.LocatorEnd}｜{source.Text.Length} 字｜{snippet}");
        }

        return builder.ToString();
    }

    private static QaQueryPlan? ParsePlan(string rawText, string input)
    {
        var json = ExtractJsonObject(rawText);
        if (json is null)
        {
            return null;
        }

        try
        {
            var dto = JsonSerializer.Deserialize<PlanDto>(json, JsonOptions);
            if (dto is null)
            {
                return null;
            }

            var resolved = string.IsNullOrWhiteSpace(dto.ResolvedQuery) ? input : dto.ResolvedQuery.Trim();
            var docIds = new List<string>();
            if (dto.Constraints?.DocId is { Length: > 0 } single)
            {
                docIds.Add(single.Trim());
            }

            if (dto.Constraints?.DocIds is { Count: > 0 })
            {
                docIds.AddRange(dto.Constraints.DocIds
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Select(id => id.Trim()));
            }

            return new QaQueryPlan
            {
                ResolvedQuery = resolved,
                Intent = ParseIntent(dto.Intent),
                NeedsRetrieval = dto.NeedsRetrieval ?? true,
                ReusePreviousEvidence = dto.ReusePreviousEvidence ?? false,
                TopicShift = dto.TopicShift ?? false,
                DocIds = docIds.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                Module = NullIfWhiteSpace(dto.Constraints?.Module),
                Version = NullIfWhiteSpace(dto.Constraints?.Version),
                SectionPath = NullIfWhiteSpace(dto.Constraints?.SectionPath),
                ClarificationQuestion = NullIfWhiteSpace(dto.ClarificationQuestion),
            };
        }
        catch
        {
            return null;
        }
    }

    private static QaPlanIntent ParseIntent(string? value) =>
        (value ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "follow_up" or "followup" => QaPlanIntent.FollowUp,
            "compare" => QaPlanIntent.Compare,
            "document_lookup" or "list_docs" => QaPlanIntent.DocumentLookup,
            "meta" => QaPlanIntent.Meta,
            "clarify" => QaPlanIntent.Clarify,
            "out_of_scope" => QaPlanIntent.OutOfScope,
            _ => QaPlanIntent.NewQuestion,
        };

    private static QaQueryPlan BuildFallbackPlan(
        string input,
        ConversationQaState state,
        IReadOnlyList<string> recentInputs,
        int historyTurns)
    {
        var historyExists = state.RecentDialogue.Count > 0 || (historyTurns > 0 && recentInputs.Count > 0);
        var query = input.Trim();
        if (historyExists)
        {
            var recentUsers = state.RecentDialogue
                .Where(item => string.Equals(item.Role, "user", StringComparison.OrdinalIgnoreCase))
                .Select(item => item.Text)
                .Where(text => !string.IsNullOrWhiteSpace(text))
                .ToList();
            if (recentUsers.Count == 0)
            {
                recentUsers = recentInputs.ToList();
            }

            var recent = recentUsers.TakeLast(Math.Max(1, historyTurns)).ToList();
            if (recent.Count > 0)
            {
                query = QaQueryBuilder.Build(input, recent, recent.Count);
            }
        }

        return new QaQueryPlan
        {
            ResolvedQuery = query,
            Intent = historyExists ? QaPlanIntent.FollowUp : QaPlanIntent.NewQuestion,
            NeedsRetrieval = true,
            ReusePreviousEvidence = historyExists && state.RecentEvidenceRefs.Count > 0,
            TopicShift = false,
            DocIds = state.ActiveDocIds.ToList(),
        };
    }

    private static string? ExtractJsonObject(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            var newline = trimmed.IndexOf('\n');
            if (newline >= 0)
            {
                trimmed = trimmed[(newline + 1)..];
            }

            if (trimmed.EndsWith("```", StringComparison.Ordinal))
            {
                trimmed = trimmed[..^3];
            }
        }

        var start = trimmed.IndexOf('{');
        var end = trimmed.LastIndexOf('}');
        return start >= 0 && end > start ? trimmed[start..(end + 1)] : null;
    }

    private static string? NullIfWhiteSpace(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed class PlanDto
    {
        public string? ResolvedQuery { get; set; }
        public string? Intent { get; set; }
        public bool? NeedsRetrieval { get; set; }
        public bool? ReusePreviousEvidence { get; set; }
        public bool? TopicShift { get; set; }
        public PlanConstraintsDto? Constraints { get; set; }
        public string? ClarificationQuestion { get; set; }
    }

    private sealed class PlanConstraintsDto
    {
        public string? DocId { get; set; }
        public List<string>? DocIds { get; set; }
        public string? Module { get; set; }
        public string? Version { get; set; }
        public string? SectionPath { get; set; }
    }

    private sealed class EvaluationDto
    {
        public bool? Sufficient { get; set; }
        public string? Missing { get; set; }
        public List<string>? SupplementaryQueries { get; set; }
        public string? TargetDocId { get; set; }
    }
}
