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
    private const string ImageSchemePrefix = "knowledgeqa-image://";

    private readonly KnowledgeQaEngine _engine;
    private readonly IKnowledgeQaRetriever _retriever;
    private readonly ILogger<KnowledgeQaRuntime> _logger;
    private readonly Dictionary<string, Dictionary<string, ImageMetadata>> _imageMetadataCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _sourceFileCache = new(StringComparer.Ordinal);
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

    public async Task<KnowledgeQaRetrieval> RetrieveAsync(KnowledgeQaRetrievalRequest request, CancellationToken ct = default)
    {
        ClearEvidence();
        return await _retriever.RetrieveAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>按证据引用从当前知识库恢复父块；文档删除/禁用/归档或节点缺失时跳过。</summary>
    public IReadOnlyList<QaSource> RehydrateEvidence(IReadOnlyList<EvidenceRef> refs)
    {
        if (refs.Count == 0)
        {
            return Array.Empty<QaSource>();
        }

        var catalog = _engine.CatalogStore.Read();
        var docs = catalog.Documents
            .Where(doc => string.Equals(doc.Status, KnowledgeQaConstants.StatusReady, StringComparison.OrdinalIgnoreCase) &&
                          doc.IsActive &&
                          doc.IsEnabled)
            .ToDictionary(doc => doc.DocId, StringComparer.Ordinal);
        var repository = _engine.CreateReadRepository();
        var results = new List<QaSource>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reference in refs)
        {
            if (string.IsNullOrWhiteSpace(reference.DocId) || string.IsNullOrWhiteSpace(reference.NodeId) ||
                !seen.Add(reference.DocId + "\u001f" + reference.NodeId) ||
                !docs.TryGetValue(reference.DocId, out var doc))
            {
                continue;
            }

            Chunk? chunk;
            try
            {
                chunk = repository.GetParentChunk(doc.DocId, reference.NodeId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "恢复旧证据失败：{DocId}/{NodeId}", doc.DocId, reference.NodeId);
                continue;
            }

            if (chunk is null || string.IsNullOrWhiteSpace(chunk.Text))
            {
                continue;
            }

            results.Add(new QaSource(
                Rank: 0,
                DocId: doc.DocId,
                NodeId: reference.NodeId,
                DocTitle: doc.Title,
                DocVersion: doc.Version,
                ModuleName: doc.ModuleName,
                SectionPath: string.IsNullOrWhiteSpace(chunk.SectionPath) ? doc.Title : chunk.SectionPath,
                LocatorKind: doc.LocatorKind,
                LocatorStart: chunk.LocatorStart,
                LocatorEnd: chunk.LocatorEnd,
                Text: chunk.Text,
                ImageIds: chunk.ImageIds.ToList(),
                Reason: "复用上一轮证据"));
        }

        return results;
    }

    /// <summary>列出当前可参与问答的文档（用于模式二的文档列表类元请求）。</summary>
    public IReadOnlyList<KnowledgeQaDocumentInfo> GetReadyDocuments()
    {
        try
        {
            return _engine.CatalogStore.Read().Documents
                .Where(doc => string.Equals(doc.Status, KnowledgeQaConstants.StatusReady, StringComparison.OrdinalIgnoreCase) &&
                              doc.IsActive &&
                              doc.IsEnabled)
                .ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取知识库文档列表失败");
            return Array.Empty<KnowledgeQaDocumentInfo>();
        }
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
            Text = FormatInjectedText(source, GetImageMetadataMap(source.DocId)),
            RawRepresentation = source,
        }).ToList();
    }

    public string FormatSourceForTool(QaSource source) =>
        FormatInjectedText(source, GetImageMetadataMap(source.DocId));

    public static string FormatInjectedText(
        QaSource source,
        IReadOnlyDictionary<string, ImageMetadata>? imageMetadata = null)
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

        if (source.ImageIds.Count > 0 && imageMetadata is not null)
        {
            var pageOrder = BuildPageOrderMap(source.ImageIds, imageMetadata);
            var imageLines = new List<string>();
            foreach (var imageId in source.ImageIds)
            {
                if (!imageMetadata.TryGetValue(imageId, out var metadata))
                {
                    continue;
                }

                var locator = metadata.PageNo is int pageNo ? $"第 {pageNo} 页" : "段落定位";
                var orderSuffix = pageOrder.TryGetValue(imageId, out var order)
                    ? $"｜页内第 {order.Position}/{order.Count} 张"
                    : string.Empty;
                var description = string.IsNullOrWhiteSpace(metadata.Caption)
                    ? "未生成描述"
                    : metadata.Caption!.Trim().ReplaceLineEndings(" ");
                imageLines.Add($"- 图片ID: {imageId}｜定位: {locator}{orderSuffix}｜描述: {description}");
            }

            if (imageLines.Count > 0)
            {
                builder.Append("\n可引用图片（正文中的【图片ID：...】标记即图片在原文档中的位置；仅可使用以下图片ID，Markdown 语法：![图片描述](")
                    .Append(ImageSchemePrefix)
                    .Append("<图片ID>)）：\n");
                builder.Append(string.Join('\n', imageLines));
            }
        }

        return builder.ToString();
    }

    private static Dictionary<string, (int Position, int Count)> BuildPageOrderMap(
        IReadOnlyList<string> imageIds,
        IReadOnlyDictionary<string, ImageMetadata> imageMetadata)
    {
        var result = new Dictionary<string, (int Position, int Count)>(StringComparer.Ordinal);
        foreach (var pageGroup in imageIds
                     .Where(id => imageMetadata.TryGetValue(id, out var metadata) && metadata.PageNo is not null)
                     .GroupBy(id => imageMetadata[id].PageNo!.Value))
        {
            var ordered = pageGroup
                .OrderByDescending(id => BboxTop(imageMetadata[id]))
                .ThenBy(id => BboxLeft(imageMetadata[id]))
                .ThenBy(id => id, StringComparer.Ordinal)
                .ToList();
            if (ordered.Count <= 1)
            {
                continue;
            }

            for (var i = 0; i < ordered.Count; i++)
            {
                result[ordered[i]] = (i + 1, ordered.Count);
            }
        }

        return result;
    }

    private static double BboxTop(ImageMetadata metadata) =>
        metadata.Bbox is { Length: >= 4 } bbox ? bbox[1] + bbox[3] : double.NegativeInfinity;

    private static double BboxLeft(ImageMetadata metadata) =>
        metadata.Bbox is { Length: >= 4 } bbox ? bbox[0] : double.PositiveInfinity;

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
        var images = new List<KnowledgeQaSourceImage>();
        if (source.ImageIds.Count > 0)
        {
            try
            {
                var metadataMap = GetImageMetadataMap(source.DocId);
                foreach (var id in source.ImageIds)
                {
                    if (!metadataMap.TryGetValue(id, out var metadata))
                    {
                        continue;
                    }

                    images.Add(new KnowledgeQaSourceImage
                    {
                        ImageId = metadata.ImageId,
                        Path = metadata.StoragePath,
                        Caption = metadata.Caption,
                        PageNo = metadata.PageNo,
                    });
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
            Images = images,
            SourceFile = GetSourceFile(source.DocId),
        };
    }

    private string? GetSourceFile(string docId)
    {
        if (_sourceFileCache.TryGetValue(docId, out var cached))
        {
            return cached;
        }

        string? sourceFile = null;
        try
        {
            sourceFile = _engine.CatalogStore.Read().Documents
                .FirstOrDefault(doc => string.Equals(doc.DocId, docId, StringComparison.Ordinal))
                ?.SourceFile;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取来源原文档路径失败：{DocId}", docId);
        }

        _sourceFileCache[docId] = sourceFile;
        return sourceFile;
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

    private Dictionary<string, ImageMetadata> GetImageMetadataMap(string docId)
    {
        if (_imageMetadataCache.TryGetValue(docId, out var cached))
        {
            return cached;
        }

        var map = new Dictionary<string, ImageMetadata>(StringComparer.Ordinal);
        var images = _engine.CreateReadRepository().GetImages(docId);
        if (images is not null)
        {
            foreach (var image in images.Images)
            {
                map[image.ImageId] = image;
            }
        }

        _imageMetadataCache[docId] = map;
        return map;
    }
}
