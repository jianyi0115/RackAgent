using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using RackAgent.KnowledgeQa;
using RackAgent.KnowledgeQa.Prompts;
using RackAgent.Models;

namespace RackAgent.Services;

public sealed class ToolCallingTurnSession
{
    public ToolCallingTurnSession(
        KnowledgeQaTurnContext context,
        EvidenceLedger ledger,
        ILogger? logger)
    {
        Context = context;
        Ledger = ledger;
        Logger = logger;
    }

    public KnowledgeQaTurnContext Context { get; }

    public EvidenceLedger Ledger { get; }

    public ILogger? Logger { get; }

    public int CallCount;
}

public sealed class KnowledgeQueryTool
{
    public const string Name = "knowledge_query";

    private readonly KnowledgeQaRuntime _qa;
    private readonly Func<ToolCallingTurnSession?> _getSession;
    private readonly ILogger? _logger;

    public KnowledgeQueryTool(
        KnowledgeQaRuntime qa,
        Func<ToolCallingTurnSession?> getSession,
        ILogger? logger = null)
    {
        _qa = qa;
        _getSession = getSession;
        _logger = logger;
    }

    public AIFunction CreateFunction()
    {
        return AIFunctionFactory.Create(
            QueryAsync,
            Name,
            "查询本地知识库文档，返回带引用编号的原文证据、来源元数据（文档/章节/页码或段落）与可引用图片。");
    }

    private async Task<string> QueryAsync(
        string query,
        string? docId = null,
        string? module = null,
        int? topK = null,
        CancellationToken cancellationToken = default)
    {
        var session = _getSession();
        if (session is null)
        {
            return "当前没有进行中的知识库问答会话。";
        }

        var options = session.Context.Options;
        var callNumber = Interlocked.Increment(ref session.CallCount);
        if (callNumber > options.MaxKnowledgeToolCalls)
        {
            return $"已达到本轮知识库查询次数上限（{options.MaxKnowledgeToolCalls} 次），请基于现有结果回答或说明不足。";
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            return "知识库查询参数 query 不能为空。";
        }

        var request = new KnowledgeQaRetrievalRequest(
            query.Trim(),
            DocIds: string.IsNullOrWhiteSpace(docId) ? null : new[] { docId.Trim() },
            ModuleFilter: string.IsNullOrWhiteSpace(module) ? null : module.Trim(),
            TopK: Math.Clamp(topK ?? options.TopKChapters, 1, 5));

        KnowledgeQaRetrieval retrieval;
        try
        {
            retrieval = await _qa.RetrieveAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "知识库工具查询失败");
            return $"知识库查询失败：{ex.Message}";
        }

        if (retrieval.Sources.Count == 0)
        {
            return $"{KnowledgeQaPrompts.ToolResultMarker}知识库未检索到相关依据。请尝试改写查询或说明依据不足。";
        }

        var added = session.Ledger.Add(retrieval.Sources);
        if (added.Count == 0)
        {
            return $"{KnowledgeQaPrompts.ToolResultMarker}本轮证据预算已满或没有新增可引用资料，请基于已有资料回答或说明不足。";
        }

        EmitSourceSnapshot(session);

        var builder = new StringBuilder();
        builder.AppendLine(KnowledgeQaPrompts.ToolResultMarker);
        builder.AppendLine($"查询：{query.Trim()}");
        foreach (var (source, _) in added)
        {
            builder.AppendLine("----");
            builder.AppendLine(_qa.FormatSourceForTool(source));
        }

        return builder.ToString();
    }

    private static void EmitSourceSnapshot(ToolCallingTurnSession session)
    {
        if (session.Ledger.Sources.Count == 0)
        {
            return;
        }

        var display = session.Ledger.Sources
            .Select(session.Context.Qa.ToDisplaySource)
            .ToList();
        session.Context.Progress.Report(new AgentStreamEvent(
            AgentStreamEventKind.QaSources,
            string.Empty,
            null,
            display));
    }
}
