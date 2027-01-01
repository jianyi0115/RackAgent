using System.Text;
using Microsoft.Agents.AI;
using Microsoft.Extensions.Logging;
using RackAgent.KnowledgeQa;
using RackAgent.KnowledgeQa.Retrieval;
using RackAgent.KnowledgeQa.Storage;
using RackAgent.Models;

namespace RackAgent.Services;

/// <summary>每次 Agent 构建时创建，绑定同一个 IChatClient 与共享的 KnowledgeQaEngine。</summary>
public sealed class KnowledgeQaRuntime
{
    private readonly KnowledgeQaEngine _engine;
    private readonly IKnowledgeQaRetriever _retriever;
    private readonly ILogger<KnowledgeQaRuntime> _logger;
    private readonly Dictionary<string, Dictionary<string, string>> _imagePathCache = new(StringComparer.Ordinal);
    private IReadOnlyList<QaSource> _evidence = Array.Empty<QaSource>();

    public KnowledgeQaRuntime(
        KnowledgeQaEngine engine,
        IKnowledgeQaRetriever retriever,
        ILogger<KnowledgeQaRuntime> logger)
    {
        _engine = engine;
        _retriever = retriever;
        _logger = logger;
        RecentTurns = engine.Options.RecentTurns;
    }

    public int RecentTurns { get; }

    public IReadOnlyList<QaSource> Evidence => _evidence;

    public KnowledgeQaEngine Engine => _engine;

    public async Task<KnowledgeQaRetrieval> RetrieveAsync(string query, CancellationToken ct = default)
    {
        ClearEvidence();
        return await _retriever.RetrieveAsync(query, ct).ConfigureAwait(false);
    }

    public void SetEvidence(IReadOnlyList<QaSource> sources)
    {
        _evidence = sources.ToList();
    }

    public void ClearEvidence()
    {
        _evidence = Array.Empty<QaSource>();
    }

    /// <summary>TextSearchProvider 的搜索委托：只返回本轮预检缓存，不二次检索。</summary>
    public IEnumerable<TextSearchProvider.TextSearchResult> GetInjectedResults()
    {
        return _evidence.Select(source => new TextSearchProvider.TextSearchResult
        {
            SourceName = $"{source.DocTitle} · {source.SectionPath}",
            SourceLink = $"knowledgeqa://{source.DocId}/{source.NodeId}",
            Text = FormatInjectedText(source),
            RawRepresentation = source,
        }).ToList();
    }

    public static string FormatInjectedText(QaSource source)
    {
        var builder = new StringBuilder();
        builder.Append("[资料 ").Append(source.Rank).Append("] 《").Append(source.DocTitle).Append('》');
        if (!string.IsNullOrWhiteSpace(source.DocVersion))
        {
            builder.Append(source.DocVersion.StartsWith('v') || source.DocVersion.StartsWith('V')
                ? source.DocVersion
                : "v" + source.DocVersion);
        }

        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(source.ModuleName))
        {
            parts.Add(source.ModuleName);
        }

        parts.Add(source.SectionPath);
        parts.Add(FormatLocator(source.LocatorKind, source.LocatorStart, source.LocatorEnd));
        builder.Append('｜').Append(string.Join("｜", parts));
        builder.Append('\n').Append(source.Text);
        return builder.ToString();
    }

    public static string FormatLocator(string locatorKind, int start, int end)
    {
        if (string.Equals(locatorKind, KnowledgeQaConstants.LocatorParagraph, StringComparison.OrdinalIgnoreCase))
        {
            return start == end ? $"段落 {start}" : $"段落 {start}–{end}";
        }

        return start == end ? $"第 {start} 页" : $"第 {start}–{end} 页";
    }

    public KnowledgeQaSource ToDisplaySource(QaSource source)
    {
        var imagePaths = new List<string>();
        if (source.ImageIds.Count > 0)
        {
            try
            {
                var map = GetImagePathMap(source.DocId);
                foreach (var id in source.ImageIds)
                {
                    if (map.TryGetValue(id, out var path))
                    {
                        imagePaths.Add(path);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "解析来源图片路径失败：{DocId}", source.DocId);
            }
        }

        return new KnowledgeQaSource
        {
            Rank = source.Rank,
            DocId = source.DocId,
            NodeId = source.NodeId,
            DocTitle = source.DocTitle,
            DocVersion = source.DocVersion,
            ModuleName = source.ModuleName,
            SectionPath = source.SectionPath,
            LocatorKind = source.LocatorKind,
            LocatorStart = source.LocatorStart,
            LocatorEnd = source.LocatorEnd,
            ImagePaths = imagePaths,
        };
    }

    public bool HasAnyReadyDocument()
    {
        try
        {
            return _engine.CatalogStore.Read().Documents.Any(doc =>
                string.Equals(doc.Status, KnowledgeQaConstants.StatusReady, StringComparison.OrdinalIgnoreCase) &&
                doc.IsActive);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取知识库 catalog 失败");
            return false;
        }
    }

    private Dictionary<string, string> GetImagePathMap(string docId)
    {
        if (_imagePathCache.TryGetValue(docId, out var cached))
        {
            return cached;
        }

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var images = _engine.CreateReadRepository().GetImages(docId);
        if (images is not null)
        {
            foreach (var image in images.Images)
            {
                map[image.ImageId] = image.StoragePath;
            }
        }

        _imagePathCache[docId] = map;
        return map;
    }
}
