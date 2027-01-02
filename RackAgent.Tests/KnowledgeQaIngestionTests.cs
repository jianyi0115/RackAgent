using System.IO;
using Microsoft.Extensions.AI;
using RackAgent.KnowledgeQa;
using RackAgent.KnowledgeQa.Ingestion;
using RackAgent.KnowledgeQa.Parsing;
using RackAgent.KnowledgeQa.Storage;
using Xunit;

namespace RackAgent.Tests;

public sealed class KnowledgeQaIngestionTests : IDisposable
{
    private const string KnowledgeEnv = "RackAGENT_KNOWLEDGE_DIR";
    private readonly string _root = TestPaths.CreateTempDirectory("ingest");
    private readonly string _fixtures;

    public KnowledgeQaIngestionTests()
    {
        Environment.SetEnvironmentVariable(KnowledgeEnv, _root);
        _fixtures = Path.Combine(_root, "sources");
        Directory.CreateDirectory(_fixtures);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(KnowledgeEnv, null);
        TestPaths.TryDelete(_root);
    }

    private static FakeChatClient TreeClient(
        Func<IReadOnlyList<ChatMessage>, CancellationToken, Task<string>> treeHandler,
        string? caption = null)
    {
        return new FakeChatClient((messages, _, ct) =>
        {
            var user = messages.LastOrDefault()?.Text ?? string.Empty;
            if (messages.Any(m => m.Contents.OfType<DataContent>().Any()))
            {
                return Task.FromResult(caption ?? "图片描述");
            }

            if (user.Contains("生成层级目录树", StringComparison.Ordinal))
            {
                return treeHandler(messages, ct);
            }

            return Task.FromResult("answer");
        });
    }

    private static string DocxTreeJson6 =
        """
        {"roots":[
          {"title":"第一章 概述","summary":"仪器基本组成与参数","locator":{"start":1,"end":3},
           "children":[{"title":"1.1 参数","summary":"参数 E102","locator":{"start":2,"end":3},"children":[]}]},
          {"title":"零点校准","summary":"零点校准步骤与图片","locator":{"start":4,"end":6},"children":[]}
        ]}
        """;

    private static string DocxTreeJson5 =
        """
        {"roots":[
          {"title":"第一章 概述","summary":"仪器基本组成与参数","locator":{"start":1,"end":3},
           "children":[{"title":"1.1 参数","summary":"参数 E102","locator":{"start":2,"end":3},"children":[]}]},
          {"title":"零点校准","summary":"零点校准步骤与图片","locator":{"start":4,"end":5},"children":[]}
        ]}
        """;

    private static string DocxTreeForPrompt(IReadOnlyList<ChatMessage> messages)
    {
        var prompt = messages.LastOrDefault()?.Text ?? string.Empty;
        return prompt.Contains("【段落 6】", StringComparison.Ordinal) ? DocxTreeJson6 : DocxTreeJson5;
    }

    private static string TwoPageTreeJson =
        """
        {"roots":[
          {"title":"全文","summary":"零点校准与维护","locator":{"start":1,"end":2},
           "children":[
             {"title":"第一章 零点校准","summary":"E102 零点校准","locator":{"start":1,"end":1},"children":[]},
             {"title":"第二章 日常维护","summary":"维护步骤","locator":{"start":2,"end":2},"children":[]}
           ]}
        ]}
        """;

    private KnowledgeQaEngine CreateEngine(
        FakeChatClient treeClient,
        FakeChatClient? captionClient = null,
        string storageType = "json",
        int minImageSide = 80)
    {
        return new KnowledgeQaEngine(
            new KnowledgeQaEngineOptions
            {
                StorageType = storageType,
                MinImageSide = minImageSide,
                CaptionModelLabel = captionClient is null ? null : "local-vlm/qwen-vl",
            },
            treeClient)
        {
            CaptionClient = captionClient,
        };
    }

    [Fact]
    public void Chunker_InsertsInlineImageMarkers_AndPageBoundaries_ForUncaptionedImages()
    {
        var parsed = new ParsedDocument
        {
            LocatorKind = KnowledgeQaConstants.LocatorPage,
            LocatorCount = 1,
            Blocks =
            {
                new ParsedBlock
                {
                    Index = 0,
                    LocatorStart = 1,
                    LocatorEnd = 1,
                    Text = "1. Step one\n2. Step two",
                },
            },
            Images =
            {
                new ParsedImage { PageNo = 1, BlockIndex = 0 },
                new ParsedImage { PageNo = 1, BlockIndex = 0 },
            },
        };
        var images = new List<ExtractedImage>
        {
            new()
            {
                Metadata = new ImageMetadata { ImageId = "img_doc_001", PageNo = 1 },
                Data = Array.Empty<byte>(),
                ContentRelativePath = "page_001/img_001.png",
                BlockIndex = 0,
                PageNo = 1,
            },
            new()
            {
                Metadata = new ImageMetadata { ImageId = "img_doc_002", PageNo = 1 },
                Data = Array.Empty<byte>(),
                ContentRelativePath = "page_001/img_002.png",
                BlockIndex = 0,
                PageNo = 1,
            },
        };
        var tree = new TreeDocument
        {
            DocId = "doc_demo",
            LocatorKind = KnowledgeQaConstants.LocatorPage,
            Roots =
            {
                new TreeNode
                {
                    NodeId = "n0001",
                    Title = "安装说明",
                    SectionPath = "安装说明",
                    Locator = new Locator { Start = 1, End = 1 },
                },
            },
        };

        var result = new Chunker().Process("doc_demo", parsed, images, tree);
        var parent = Assert.Single(result.Chunks.Chunks, chunk => chunk.ChunkKind == "parent");

        Assert.StartsWith("【第 1 页】", parent.Text);
        Assert.Contains("【图片ID：img_doc_001｜本处第 1/2 张】", parent.Text);
        Assert.Contains("【图片ID：img_doc_002｜本处第 2/2 张】", parent.Text);
        Assert.DoesNotContain("未生成描述", parent.Text);
        Assert.True(parent.Text.IndexOf("img_doc_001", StringComparison.Ordinal) <
                    parent.Text.IndexOf("img_doc_002", StringComparison.Ordinal));
    }

    [Fact]
    public void Chunker_AnchoredImages_AreInsertedBetweenOriginalTextLines()
    {
        const string body = "第一行步骤\n第二行步骤\n第三行步骤";
        var firstAnchor = "第一行步骤\n".Length;
        var secondAnchor = "第一行步骤\n第二行步骤\n".Length;
        var parsed = new ParsedDocument
        {
            LocatorKind = KnowledgeQaConstants.LocatorPage,
            LocatorCount = 1,
            Blocks =
            {
                new ParsedBlock
                {
                    Index = 0,
                    LocatorStart = 1,
                    LocatorEnd = 1,
                    Text = body,
                },
            },
        };
        var images = new List<ExtractedImage>
        {
            new()
            {
                Metadata = new ImageMetadata { ImageId = "img_doc_001", PageNo = 1 },
                Data = Array.Empty<byte>(),
                ContentRelativePath = "page_001/img_001.png",
                BlockIndex = 0,
                PageNo = 1,
                AnchorOffset = firstAnchor,
            },
            new()
            {
                Metadata = new ImageMetadata { ImageId = "img_doc_002", PageNo = 1 },
                Data = Array.Empty<byte>(),
                ContentRelativePath = "page_001/img_002.png",
                BlockIndex = 0,
                PageNo = 1,
                AnchorOffset = secondAnchor,
            },
        };
        var tree = new TreeDocument
        {
            DocId = "doc_demo",
            LocatorKind = KnowledgeQaConstants.LocatorPage,
            Roots =
            {
                new TreeNode
                {
                    NodeId = "n0001",
                    Title = "安装说明",
                    SectionPath = "安装说明",
                    Locator = new Locator { Start = 1, End = 1 },
                },
            },
        };

        var result = new Chunker().Process("doc_demo", parsed, images, tree);
        var parent = Assert.Single(result.Chunks.Chunks, chunk => chunk.ChunkKind == "parent");

        var firstLine = parent.Text.IndexOf("第一行步骤", StringComparison.Ordinal);
        var firstImage = parent.Text.IndexOf("img_doc_001", StringComparison.Ordinal);
        var secondLine = parent.Text.IndexOf("第二行步骤", StringComparison.Ordinal);
        var secondImage = parent.Text.IndexOf("img_doc_002", StringComparison.Ordinal);
        var thirdLine = parent.Text.IndexOf("第三行步骤", StringComparison.Ordinal);
        Assert.True(firstLine >= 0 && firstLine < firstImage);
        Assert.True(firstImage < secondLine);
        Assert.True(secondLine < secondImage);
        Assert.True(secondImage < thirdLine);
    }

    [Fact]
    public async Task Import_Docx_WithImageAndCaption_BecomesReadyAndSearchable()
    {
        var docxPath = Path.Combine(_fixtures, "manual.docx");
        TestFixtures.CreateDocx(docxPath, TestFixtures.CreatePng(120, 90));
        var captionClient = new FakeChatClient((_, _, _) => Task.FromResult("参数界面截图：显示零点校准参数 E102"));
        var client = TreeClient((messages, _) => Task.FromResult(DocxTreeForPrompt(messages)));
        var engine = CreateEngine(client, captionClient);
        var ingestor = new KnowledgeQaIngestor(engine);
        var progress = new List<KnowledgeQaIngestProgress>();

        var info = await ingestor.ImportAsync(
            new KnowledgeQaImportRequest(docxPath, "XX仪器操作手册", "校准模块", "manual", "1.0"),
            new SyncProgress<KnowledgeQaIngestProgress>(progress.Add));

        Assert.Equal("ready", info.Status);
        Assert.True(info.IsActive);
        Assert.Equal("paragraph", info.LocatorKind);
        Assert.Equal("校准模块", info.ModuleName);
        Assert.Equal("仪器基本组成与参数；零点校准步骤与图片", info.Summary);
        Assert.Contains(progress, p => p.Stage == IngestStage.Parsing);
        Assert.Contains(progress, p => p.Stage == IngestStage.Captioning);
        Assert.Contains(progress, p => p.Stage == IngestStage.Ready);
        Assert.DoesNotContain(progress, p => p.Stage == IngestStage.Failed);

        // JSON 文件与源文件落盘
        var jsonDir = KnowledgeQaPaths.JsonDocumentDirectory(info.DocId);
        Assert.True(File.Exists(Path.Combine(jsonDir, "doc.json")));
        Assert.True(File.Exists(Path.Combine(jsonDir, "tree.json")));
        Assert.True(File.Exists(Path.Combine(jsonDir, "chunks.json")));
        Assert.True(File.Exists(Path.Combine(jsonDir, "images.json")));
        Assert.True(File.Exists(KnowledgeQaPaths.ToAbsolute(info.SourceFile)));
        Assert.False(Directory.Exists(Path.Combine(KnowledgeQaPaths.StagingRoot, info.DocId)));

        var repository = new JsonKnowledgeQaRepository();
        var tree = repository.GetTree(info.DocId)!;
        Assert.Equal("paragraph", tree.LocatorKind);
        Assert.Equal("第一章 概述", tree.Roots[0].Title);
        Assert.Equal("第一章 概述 > 1.1 参数", tree.Roots[0].Children[0].SectionPath);
        Assert.NotEmpty(tree.Roots[0].Children[0].NodeId);

        var images = repository.GetImages(info.DocId)!;
        var image = Assert.Single(images.Images);
        Assert.Equal(120, image.Width);
        Assert.Equal("参数界面截图：显示零点校准参数 E102", image.Caption);
        Assert.Equal("local-vlm/qwen-vl", image.CaptionModel);
        Assert.StartsWith($"images/{info.DocId}/word/", image.StoragePath);
        Assert.True(File.Exists(KnowledgeQaPaths.ToAbsolute(image.StoragePath)));

        // 正文只保留图片位置锚点；caption 保存在 images.json，由注入时的可引用图片列表统一提供
        var leaf = tree.Roots[1];
        var parentChunk = repository.GetParentChunk(info.DocId, leaf.NodeId)!;
        Assert.Contains("结束段落", parentChunk.Text);
        Assert.Contains($"【图片ID：{image.ImageId}】", parentChunk.Text);
        Assert.DoesNotContain("参数界面截图：显示零点校准参数 E102", parentChunk.Text);
        Assert.Equal(image.ImageId, Assert.Single(parentChunk.ImageIds));

        // 子块是父块连续子串
        var chunks = KnowledgeQaJson.Read<ChunksDocument>(Path.Combine(jsonDir, "chunks.json"))!;
        foreach (var child in chunks.Chunks.Where(c => c.ChunkKind == "child"))
        {
            var parent = chunks.Chunks.Single(c => c.ChunkId == child.ParentId);
            Assert.Contains(child.Text, parent.Text);
        }

        // catalog 与 library 列表
        var library = new KnowledgeQaLibrary(engine);
        var listed = Assert.Single(library.List());
        Assert.Equal(info.DocId, listed.DocId);
        Assert.Equal("ready", listed.Status);

        // caption 客户端收到图片内容
        var captionRequest = Assert.Single(captionClient.Requests, request =>
            request.Any(m => m.Contents.OfType<DataContent>().Any()));
        Assert.Contains(captionRequest, m => m.Contents.OfType<TextContent>().Any(t => t.Text.Contains("不要推测操作后果")));
    }

    [Fact]
    public async Task Import_DuplicateSha_IsRejectedWithMessage()
    {
        var docxPath = Path.Combine(_fixtures, "manual.docx");
        TestFixtures.CreateDocx(docxPath);
        var engine = CreateEngine(TreeClient((messages, _) => Task.FromResult(DocxTreeForPrompt(messages))));
        var ingestor = new KnowledgeQaIngestor(engine);
        await ingestor.ImportAsync(new KnowledgeQaImportRequest(docxPath, "手册", null, null, "1.0"), null);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ingestor.ImportAsync(new KnowledgeQaImportRequest(docxPath, "手册副本", null, null, "2.0"), null));
        Assert.Contains("已导入", ex.Message);
        Assert.Single(new KnowledgeQaLibrary(engine).List());
    }

    [Fact]
    public async Task Import_VersionConflict_RequiresConfirmation_OldVersionArchived()
    {
        var firstPath = Path.Combine(_fixtures, "manual-v1.pdf");
        File.WriteAllText(firstPath, TestFixtures.CreateTextPdf(
            "Pump zero calibration E102 procedure page one version one.",
            "Daily maintenance steps page two version one."));
        var secondPath = Path.Combine(_fixtures, "manual-v2.pdf");
        File.WriteAllText(secondPath, TestFixtures.CreateTextPdf(
            "Pump zero calibration E102 procedure page one version two.",
            "Daily maintenance steps page two version two."));

        var client = TreeClient((_, _) => Task.FromResult(TwoPageTreeJson));
        var engine = CreateEngine(client);
        var ingestor = new KnowledgeQaIngestor(engine);
        var first = await ingestor.ImportAsync(
            new KnowledgeQaImportRequest(firstPath, "操作手册", null, null, "1.0"), null);

        var conflict = await Assert.ThrowsAsync<KnowledgeQaVersionConflictException>(() =>
            ingestor.ImportAsync(new KnowledgeQaImportRequest(secondPath, "操作手册", null, null, "2.0"), null));
        Assert.Equal(first.DocId, conflict.ExistingDocId);
        Assert.Single(new KnowledgeQaLibrary(engine).List());

        var second = await ingestor.ImportAsync(
            new KnowledgeQaImportRequest(secondPath, "操作手册", null, null, "2.0", ReplaceExistingVersion: true), null);
        Assert.NotEqual(first.DocId, second.DocId);
        Assert.True(second.IsActive);

        var docs = new KnowledgeQaLibrary(engine).List();
        Assert.Equal(2, docs.Count);
        Assert.False(docs.Single(d => d.DocId == first.DocId).IsActive);
        Assert.True(docs.Single(d => d.DocId == second.DocId).IsActive);
        Assert.Equal("ready", docs.Single(d => d.DocId == first.DocId).Status);
        // 旧版本文件仍保留用于审计
        Assert.True(File.Exists(KnowledgeQaPaths.ToAbsolute(first.SourceFile)));
    }

    [Fact]
    public async Task Reprocess_ReadyDocument_ReusesDocIdentityAndRefreshesTree_KeepsArchiveAndEnabledState()
    {
        var pdfPath = Path.Combine(_fixtures, "reprocess.pdf");
        File.WriteAllText(pdfPath, TestFixtures.CreateTextPdf(
            "Pump zero calibration E102 procedure page one.",
            "Daily maintenance steps page two."));
        var treeJson = TwoPageTreeJson;
        var failTree = false;
        var client = TreeClient((_, _) =>
        {
            if (failTree)
            {
                throw new InvalidOperationException("tree model down");
            }

            return Task.FromResult(treeJson);
        });
        var engine = CreateEngine(client);
        var ingestor = new KnowledgeQaIngestor(engine);
        var imported = await ingestor.ImportAsync(
            new KnowledgeQaImportRequest(pdfPath, "操作手册", "校准模块", "pdf", "1.0"), null);
        var library = new KnowledgeQaLibrary(engine);
        await library.SetEnabledAsync(imported.DocId, false);
        var before = library.List().Single(doc => doc.DocId == imported.DocId);
        var oldTree = engine.JsonRepository.GetTree(imported.DocId);

        treeJson = """
            {"roots":[{"title":"重新处理后的树","summary":"新摘要","locator":{"start":1,"end":2},"children":[]}]}
            """;
        var progress = new List<KnowledgeQaIngestProgress>();
        var updated = await ingestor.ReprocessAsync(
            imported.DocId,
            new SyncProgress<KnowledgeQaIngestProgress>(progress.Add));

        Assert.Equal(imported.DocId, updated.DocId);
        Assert.Equal(imported.DocKey, updated.DocKey);
        Assert.Equal("1.0", updated.Version);
        Assert.Equal("校准模块", updated.ModuleName);
        Assert.False(updated.IsEnabled);
        Assert.True(updated.IsActive);
        Assert.Equal(KnowledgeQaConstants.StatusReady, updated.Status);
        Assert.Null(updated.Error);
        Assert.Contains("新摘要", updated.Summary);
        Assert.True(updated.IndexedAt >= before.IndexedAt);
        Assert.Contains(progress, p => p.Stage == IngestStage.Ready && p.Percent == 100);

        var docs = library.List();
        var doc = Assert.Single(docs);
        Assert.Equal(imported.DocId, doc.DocId);
        Assert.False(doc.IsEnabled);
        Assert.True(doc.IsActive);
        Assert.Equal("重新处理后的树", engine.JsonRepository.GetTree(imported.DocId)!.Roots[0].Title);
        Assert.NotEqual(oldTree!.Roots[0].Title, engine.JsonRepository.GetTree(imported.DocId)!.Roots[0].Title);
        Assert.True(File.Exists(KnowledgeQaPaths.ToAbsolute(doc.SourceFile)));

        // 重新处理失败时保留旧可用索引，不把原 ready 文档标成 failed
        failTree = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => ingestor.ReprocessAsync(imported.DocId, null));
        var afterFailure = Assert.Single(library.List());
        Assert.Equal(KnowledgeQaConstants.StatusReady, afterFailure.Status);
        Assert.Null(afterFailure.Error);
        Assert.True(afterFailure.IsActive);
        Assert.Equal("重新处理后的树", engine.JsonRepository.GetTree(imported.DocId)!.Roots[0].Title);
        Assert.DoesNotContain(Directory.EnumerateDirectories(KnowledgeQaPaths.StagingRoot),
            dir => Path.GetFileName(dir).Contains("reprocess", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Reprocess_ArchivedVersion_RemainsArchived()
    {
        var firstPath = Path.Combine(_fixtures, "archive-v1.pdf");
        File.WriteAllText(firstPath, TestFixtures.CreateTextPdf(
            "Pump zero calibration E102 procedure page one version one.",
            "Daily maintenance steps page two version one."));
        var secondPath = Path.Combine(_fixtures, "archive-v2.pdf");
        File.WriteAllText(secondPath, TestFixtures.CreateTextPdf(
            "Pump zero calibration E102 procedure page one version two.",
            "Daily maintenance steps page two version two."));
        var client = TreeClient((_, _) => Task.FromResult(TwoPageTreeJson));
        var engine = CreateEngine(client);
        var ingestor = new KnowledgeQaIngestor(engine);
        var first = await ingestor.ImportAsync(
            new KnowledgeQaImportRequest(firstPath, "操作手册", null, null, "1.0"), null);
        var second = await ingestor.ImportAsync(
            new KnowledgeQaImportRequest(secondPath, "操作手册", null, null, "2.0", ReplaceExistingVersion: true), null);

        var reprocessed = await ingestor.ReprocessAsync(first.DocId, null);
        Assert.False(reprocessed.IsActive);
        Assert.Equal(KnowledgeQaConstants.StatusReady, reprocessed.Status);
        var docs = new KnowledgeQaLibrary(engine).List();
        Assert.False(docs.Single(d => d.DocId == first.DocId).IsActive);
        Assert.True(docs.Single(d => d.DocId == second.DocId).IsActive);
    }

    [Fact]
    public async Task Import_ScannedPdf_FailsWithPageNumbers_AndNoReadyOrIndexResidue()
    {
        var pdfPath = Path.Combine(_fixtures, "scanned.pdf");
        File.WriteAllText(pdfPath, TestFixtures.CreateScannedPdf());
        var engine = CreateEngine(TreeClient((_, _) => Task.FromResult(TwoPageTreeJson)));
        var ingestor = new KnowledgeQaIngestor(engine);
        var progress = new List<KnowledgeQaIngestProgress>();

        var ex = await Assert.ThrowsAsync<ScanNotSupportedException>(() =>
            ingestor.ImportAsync(
                new KnowledgeQaImportRequest(pdfPath, "扫描件", null, null, "1.0"),
                new SyncProgress<KnowledgeQaIngestProgress>(progress.Add)));

        Assert.Contains("第 1 页", ex.Message);
        Assert.Contains("OCR", ex.Message);
        Assert.Contains(progress, p => p.Stage == IngestStage.Failed);

        var docs = new KnowledgeQaLibrary(engine).List();
        var failed = Assert.Single(docs);
        Assert.Equal("failed", failed.Status);
        Assert.False(failed.IsActive);
        Assert.Contains("第 1 页", failed.Error);
        Assert.False(File.Exists(KnowledgeQaPaths.DatabaseFile));
        Assert.False(Directory.Exists(KnowledgeQaPaths.StagingRoot) &&
                     Directory.EnumerateFileSystemEntries(KnowledgeQaPaths.StagingRoot).Any());
        // 扫描件失败不留下正式索引
        Assert.False(Directory.Exists(KnowledgeQaPaths.JsonDocumentDirectory(failed.DocId)));
    }

    [Fact]
    public async Task Import_TreeFailure_MarksFailedAndKeepsExistingLibrary()
    {
        var goodPath = Path.Combine(_fixtures, "good.docx");
        TestFixtures.CreateDocx(goodPath);
        var badPath = Path.Combine(_fixtures, "bad.docx");
        TestFixtures.CreateDocx(badPath);
        // 让两个文件内容不同（SHA 不同）且不冲突 docKey
        var calls = 0;
        var client = TreeClient((messages, _) =>
        {
            calls++;
            return Task.FromResult(calls <= 1 ? DocxTreeForPrompt(messages) : "这不是 JSON");
        });

        var engine = CreateEngine(client);
        var ingestor = new KnowledgeQaIngestor(engine);
        var good = await ingestor.ImportAsync(
            new KnowledgeQaImportRequest(goodPath, "好文档", null, null, "1.0"), null);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ingestor.ImportAsync(new KnowledgeQaImportRequest(badPath, "坏文档", null, null, "1.0"), null));
        Assert.Contains("树生成失败", ex.Message);
        Assert.True(calls >= 3); // 首次 + 重试

        var docs = new KnowledgeQaLibrary(engine).List();
        Assert.Contains(docs, d => d.DocId == good.DocId && d.Status == "ready" && d.IsActive);
        var failed = docs.Single(d => d.Title == "坏文档");
        Assert.Equal("failed", failed.Status);
        Assert.False(failed.IsActive);
        Assert.Contains("树生成失败", failed.Error);
        Assert.True(File.Exists(KnowledgeQaPaths.ToAbsolute(good.SourceFile)));
        Assert.NotNull(new JsonKnowledgeQaRepository().GetTree(good.DocId));
    }

    [Fact]
    public async Task Import_Cancel_CleansStagingAndCatalogWithoutAffectingOldLibrary()
    {
        var firstPath = Path.Combine(_fixtures, "first.docx");
        TestFixtures.CreateDocx(firstPath);
        var secondPath = Path.Combine(_fixtures, "second.docx");
        TestFixtures.CreateDocx(secondPath);

        using var cts = new CancellationTokenSource();
        var calls = 0;
        var client = TreeClient((messages, ct) =>
        {
            calls++;
            if (calls <= 1)
            {
                return Task.FromResult(DocxTreeForPrompt(messages));
            }

            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(DocxTreeForPrompt(messages));
        });
        var engine = CreateEngine(client);
        var ingestor = new KnowledgeQaIngestor(engine);
        var first = await ingestor.ImportAsync(
            new KnowledgeQaImportRequest(firstPath, "第一份", null, null, "1.0"), null);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ingestor.ImportAsync(new KnowledgeQaImportRequest(secondPath, "第二份", null, null, "1.0"), null, cts.Token));

        var docs = new KnowledgeQaLibrary(engine).List();
        var only = Assert.Single(docs);
        Assert.Equal(first.DocId, only.DocId);
        Assert.Equal("ready", only.Status);
        Assert.False(Directory.Exists(KnowledgeQaPaths.StagingRoot) &&
                     Directory.EnumerateFileSystemEntries(KnowledgeQaPaths.StagingRoot).Any());
    }

    [Fact]
    public async Task Import_LongLeaf_IsSplitIntoSyntheticLeavesWithinLimit_AndChunksValid()
    {
        // 单页超长文本：超过 8000 字符，含错误码与数字（ASCII 便于 PDF 标准字体提取）
        var builder = new System.Text.StringBuilder();
        for (var i = 1; i <= 300; i++)
        {
            builder.Append($"Step {i:D3}: press calibration key and confirm parameter E102 value {i}.5 mmHg then wait for the indicator. ");
        }

        var longText = builder.ToString();
        Assert.True(longText.Length > KnowledgeQaConstants.MaxParentChunkChars);
        var pdfPath = Path.Combine(_fixtures, "long.pdf");
        File.WriteAllText(pdfPath, TestFixtures.CreateTextPdf(longText));

        var treeJson = """{"roots":[{"title":"长章节","summary":"超长章节","locator":{"start":1,"end":1},"children":[]}]}""";
        var engine = CreateEngine(TreeClient((_, _) => Task.FromResult(treeJson)));
        var ingestor = new KnowledgeQaIngestor(engine);
        var info = await ingestor.ImportAsync(
            new KnowledgeQaImportRequest(pdfPath, "超长手册", null, null, "1.0"), null);

        var repository = new JsonKnowledgeQaRepository();
        var tree = repository.GetTree(info.DocId)!;
        var root = Assert.Single(tree.Roots);
        Assert.NotEmpty(root.Children);
        Assert.Equal("长章节（续一）", root.Children[0].Title);
        Assert.StartsWith("长章节 > 长章节（续一）", root.Children[0].SectionPath);

        var chunks = KnowledgeQaJson.Read<ChunksDocument>(
            Path.Combine(KnowledgeQaPaths.JsonDocumentDirectory(info.DocId), "chunks.json"))!;
        var rootParent = chunks.Chunks.Single(c => c.NodeId == root.NodeId && c.ChunkKind == "parent");
        Assert.True(rootParent.Text.Length > KnowledgeQaConstants.MaxParentChunkChars);

        var leafChunks = chunks.Chunks
            .Where(c => c.ChunkKind == "parent" && root.Children.Any(child => child.NodeId == c.NodeId))
            .ToList();
        Assert.Equal(root.Children.Count, leafChunks.Count);
        Assert.All(leafChunks, chunk =>
        {
            Assert.True(chunk.Text.Length <= KnowledgeQaConstants.MaxParentChunkChars);
            Assert.False(string.IsNullOrWhiteSpace(chunk.Text));
            Assert.Contains(chunk.Text, rootParent.Text);
        });
        var leafText = string.Concat(leafChunks.Select(c => c.Text));
        Assert.Contains("E102", leafText);
        Assert.DoesNotContain("E10 ", leafText);
        Assert.Contains("Step 120", leafText);
        Assert.Contains("Step 300", leafText);

        // 所有子块都是父块连续子串，且每个子块有父块
        foreach (var child in chunks.Chunks.Where(c => c.ChunkKind == "child"))
        {
            var parent = chunks.Chunks.Single(c => c.ChunkId == child.ParentId);
            Assert.Equal("parent", parent.ChunkKind);
            Assert.Contains(child.Text, parent.Text);
        }

        // 原文没有被截断：合成叶子文本拼接后应包含所有步骤编号
        foreach (var i in new[] { 1, 30, 60, 90, 120, 300 })
        {
            Assert.Contains($"Step {i:D3}", leafText);
        }
    }

    [Fact]
    public async Task Import_SqliteBm25_WritesDerivedLayers_AndReplacementDeactivatesOld()
    {
        var firstPath = Path.Combine(_fixtures, "sqlite1.pdf");
        File.WriteAllText(firstPath, TestFixtures.CreateTextPdf(
            "Pump calibration E102 old version.", "Maintenance steps old version."));
        var secondPath = Path.Combine(_fixtures, "sqlite2.pdf");
        File.WriteAllText(secondPath, TestFixtures.CreateTextPdf(
            "Pump calibration E102 new version.", "Maintenance steps new version."));
        var engine = CreateEngine(TreeClient((_, _) => Task.FromResult(TwoPageTreeJson)), storageType: "sqlite_bm25");
        var ingestor = new KnowledgeQaIngestor(engine);

        var first = await ingestor.ImportAsync(
            new KnowledgeQaImportRequest(firstPath, "SQLite 手册", "测量模块", null, "1.0"), null);
        Assert.True(File.Exists(KnowledgeQaPaths.DatabaseFile));
        Assert.True(SqliteBm25StorageLayer.FtsTableExists());
        var sqlite = new SqliteStorageLayer();
        Assert.NotNull(sqlite.GetTree(first.DocId));
        Assert.Equal("ready", sqlite.ListDocuments().Single().Status);

        var second = await ingestor.ImportAsync(
            new KnowledgeQaImportRequest(secondPath, "SQLite 手册", "测量模块", null, "2.0", true), null);

        var bm25 = new SqliteBm25StorageLayer();
        var hits = bm25.SearchDocumentIds("零点校准", 10);
        Assert.Contains(second.DocId, hits);
        Assert.DoesNotContain(first.DocId, hits);
        Assert.True(sqlite.ListDocuments().Single(d => d.DocId == first.DocId).IsActive == false);

        // SQLite 与 JSON 语义一致
        var jsonRepo = new JsonKnowledgeQaRepository();
        foreach (var doc in new[] { first, second })
        {
            Assert.Equal(
                jsonRepo.GetParentChunk(doc.DocId, "n0002")!.Text,
                sqlite.GetParentChunk(doc.DocId, "n0002")!.Text);
        }
    }

    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
