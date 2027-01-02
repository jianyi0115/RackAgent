using System.IO;
using RackAgent.KnowledgeQa;
using RackAgent.KnowledgeQa.Ingestion;
using RackAgent.KnowledgeQa.Retrieval;
using RackAgent.KnowledgeQa.Storage;
using Xunit;

namespace RackAgent.Tests;

public sealed class KnowledgeQaRetrievalTests : IDisposable
{
    private const string KnowledgeEnv = "RackAGENT_KNOWLEDGE_DIR";
    private const string ThreePageTreeJson =
        """
        {"roots":[{"title":"手册","summary":"整本手册","locator":{"start":1,"end":3},
          "children":[
            {"title":"第一章 零点校准","summary":"零点校准步骤","locator":{"start":1,"end":1},"children":[]},
            {"title":"第二章 日常维护","summary":"日常维护","locator":{"start":2,"end":2},"children":[]},
            {"title":"第三章 错误码","summary":"错误码 E102","locator":{"start":3,"end":3},"children":[]}
          ]}]}
        """;

    private readonly string _root = TestPaths.CreateTempDirectory("retrieval");
    private readonly string _fixtures;

    public KnowledgeQaRetrievalTests()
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

    private async Task<KnowledgeQaEngine> CreateEngineWithDoc(KnowledgeQaEngineOptions? options = null)
    {
        var pdfPath = Path.Combine(_fixtures, "manual.pdf");
        File.WriteAllText(pdfPath, TestFixtures.CreateTextPdf(
            "PAGE1 ZERO CALIBRATION SENTINEL-A complete steps.",
            "PAGE2 MAINTENANCE SENTINEL-B complete steps.",
            "PAGE3 ERROR CODE E102 SENTINEL-C complete steps."));

        var treeClient = new FakeChatClient((messages, _, _) =>
        {
            var user = messages.LastOrDefault()?.Text ?? string.Empty;
            if (user.Contains("生成层级目录树", StringComparison.Ordinal))
            {
                return Task.FromResult(ThreePageTreeJson);
            }

            return Task.FromResult("answer");
        });
        var engine = new KnowledgeQaEngine(options ?? new KnowledgeQaEngineOptions(), treeClient);
        var ingestor = new KnowledgeQaIngestor(engine);
        await ingestor.ImportAsync(
            new KnowledgeQaImportRequest(pdfPath, "操作手册", "校准模块", null, "1.0"),
            null);
        return engine;
    }

    [Fact]
    public async Task Retrieve_NavigatesToLeafSources_OnlyLeavesReturned_FullParentText()
    {
        var engine = await CreateEngineWithDoc(new KnowledgeQaEngineOptions
        {
            TopKChapters = 3,
            MaxNavigationDepth = 3,
        });
        var navigator = new FakeChatClient
        {
            ResponseHandler = (messages, _, _) =>
            {
                var prompt = messages.LastOrDefault()?.Text ?? string.Empty;
                if (prompt.Contains("\"nodeId\":\"n0001\"", StringComparison.Ordinal) &&
                    !prompt.Contains("\"nodeId\":\"n0002\"", StringComparison.Ordinal))
                {
                    return Task.FromResult("""{"drillDown":["n0001"],"answerNodes":[],"reason":"先看目录"}""");
                }

                return Task.FromResult("""{"drillDown":["n0004"],"answerNodes":["n0002","n0004"],"reason":"命中零点校准与错误码"}""");
            },
        };
        engine.ChatClient = navigator;
        var retriever = new KnowledgeQaRetriever(engine);

        var result = await retriever.RetrieveAsync("零点校准 E102");

        Assert.False(result.Degraded);
        Assert.Equal(2, result.Sources.Count);
        Assert.Equal(1, result.Sources[0].Rank);
        Assert.Equal("n0002", result.Sources[0].NodeId);
        Assert.Equal("手册 > 第一章 零点校准", result.Sources[0].SectionPath);
        Assert.Equal("page", result.Sources[0].LocatorKind);
        Assert.Equal(1, result.Sources[0].LocatorStart);
        Assert.Equal(1, result.Sources[0].LocatorEnd);
        Assert.Contains("SENTINEL-A", result.Sources[0].Text);
        Assert.Contains("complete steps", result.Sources[0].Text);
        Assert.Equal("命中零点校准与错误码", result.Sources[0].Reason);
        Assert.Equal(2, result.Sources[1].Rank);
        Assert.Equal("n0004", result.Sources[1].NodeId);
        Assert.Contains("SENTINEL-C", result.Sources[1].Text);
        Assert.DoesNotContain(result.Sources, s => s.NodeId == "n0001");

        // 导航提示只包含目录级信息，不包含父块正文
        Assert.NotEmpty(navigator.ResponseRequests);
        foreach (var request in navigator.ResponseRequests)
        {
            var prompt = request.Last().Text ?? string.Empty;
            Assert.DoesNotContain("SENTINEL-A", prompt);
            Assert.DoesNotContain("SENTINEL-C", prompt);
            Assert.Contains("charCount", prompt);
        }
    }

    [Fact]
    public async Task Retrieve_TopKLimit_TruncatesSources()
    {
        var engine = await CreateEngineWithDoc(new KnowledgeQaEngineOptions { TopKChapters = 1 });
        engine.ChatClient = new FakeChatClient
        {
            ResponseHandler = (_, _, _) =>
                Task.FromResult("""{"drillDown":["n0001"],"answerNodes":[],"reason":"目录"}"""),
        };
        // 先进入子层
        var navigatorClient = new FakeChatClient
        {
            ResponseHandler = (messages, _, _) =>
            {
                var prompt = messages.LastOrDefault()?.Text ?? string.Empty;
                if (prompt.Contains("\"nodeId\":\"n0001\"", StringComparison.Ordinal) &&
                    !prompt.Contains("\"nodeId\":\"n0002\"", StringComparison.Ordinal))
                {
                    return Task.FromResult("""{"drillDown":["n0001"],"answerNodes":[]}""");
                }

                return Task.FromResult("""{"drillDown":["n0002","n0003"],"answerNodes":["n0002","n0003","n0004"],"reason":"多个命中"}""");
            },
        };
        engine.ChatClient = navigatorClient;
        var retriever = new KnowledgeQaRetriever(engine);
        var result = await retriever.RetrieveAsync("校准");
        Assert.Single(result.Sources);
        Assert.Equal(1, result.Sources[0].Rank);
    }

    [Fact]
    public async Task Retrieve_MaxDepth_ReturnsDegradedLeafDescendant_NotInternalNode()
    {
        var engine = await CreateEngineWithDoc(new KnowledgeQaEngineOptions
        {
            MaxNavigationDepth = 1,
            TopKChapters = 3,
        });
        var navigator = new FakeChatClient
        {
            ResponseHandler = (_, _, _) =>
                Task.FromResult("""{"drillDown":["n0001"],"answerNodes":[],"reason":"需要下钻"}"""),
        };
        engine.ChatClient = navigator;
        var retriever = new KnowledgeQaRetriever(engine);

        var result = await retriever.RetrieveAsync("零点校准");

        Assert.True(result.Degraded);
        Assert.NotEmpty(result.Sources);
        Assert.DoesNotContain(result.Sources, s => s.NodeId == "n0001");
        var first = result.Sources[0];
        Assert.Equal("n0002", first.NodeId);
        Assert.Contains("降级", first.Reason);
    }

    [Fact]
    public async Task Retrieve_InternalOverviewNode_IsAcceptedWhenParentChunkWithinBudget()
    {
        var engine = await CreateEngineWithDoc(new KnowledgeQaEngineOptions { TopKChapters = 3 });
        var navigator = new FakeChatClient
        {
            ResponseHandler = (_, _, _) =>
                Task.FromResult("""{"drillDown":[],"answerNodes":["n0001"],"reason":"完整流程需要覆盖全文"}"""),
        };
        engine.ChatClient = navigator;
        var retriever = new KnowledgeQaRetriever(engine);

        var result = await retriever.RetrieveAsync("完整安装流程");

        var source = Assert.Single(result.Sources);
        Assert.Equal("n0001", source.NodeId);
        Assert.Contains("SENTINEL-A", source.Text);
        Assert.Contains("SENTINEL-B", source.Text);
        Assert.Contains("SENTINEL-C", source.Text);
    }

    [Fact]
    public async Task Retrieve_InternalOverviewNode_OverBudgetFallsBackToDrillDown()
    {
        // 内部父块超过单次证据预算时转下钻，由叶子提供完整证据
        var engine = await CreateEngineWithDoc(new KnowledgeQaEngineOptions { TopKChapters = 3 });
        var docId = Assert.Single(new KnowledgeQaCatalogStore().Read().Documents).DocId;
        var chunksPath = Path.Combine(KnowledgeQaPaths.JsonDocumentDirectory(docId), "chunks.json");
        var chunks = KnowledgeQaJson.Read<ChunksDocument>(chunksPath)!;
        var rootChunk = chunks.Chunks.Single(chunk => chunk.NodeId == "n0001" && chunk.ChunkKind == "parent");
        rootChunk.Text = new string('x', KnowledgeQaConstants.MaxEvidenceChars + 100);
        KnowledgeQaJson.Write(chunksPath, chunks);

        var calls = 0;
        var navigator = new FakeChatClient
        {
            ResponseHandler = (messages, _, _) =>
            {
                calls++;
                var prompt = messages.LastOrDefault()?.Text ?? string.Empty;
                if (prompt.Contains("\"nodeId\":\"n0002\"", StringComparison.Ordinal))
                {
                    return Task.FromResult("""{"drillDown":[],"answerNodes":["n0002"],"reason":"叶子"}""");
                }

                return Task.FromResult("""{"drillDown":[],"answerNodes":["n0001"],"reason":"尝试选父节点"}""");
            },
        };
        engine.ChatClient = navigator;
        var retriever = new KnowledgeQaRetriever(engine);

        var result = await retriever.RetrieveAsync("完整安装流程");

        Assert.Equal(2, calls); // 父节点超预算后转入下钻，再选叶子
        var source = Assert.Single(result.Sources);
        Assert.Equal("n0002", source.NodeId);
    }

    [Fact]
    public async Task Retrieve_MultipleDocuments_RanksRelevantDocumentFirstAndAvoidsBudgetStarvation()
    {
        var engine = await CreateEngineWithDoc(new KnowledgeQaEngineOptions { TopKChapters = 3 });

        // 第二份文档标题/摘要与查询高度相关；导入顺序晚于第一份，旧实现会因第一份先占预算而丢弃它。
        const string overviewTreeJson =
            """{"roots":[{"title":"总览","summary":"总览","locator":{"start":1,"end":2},"children":[{"title":"步骤","summary":"步骤","locator":{"start":1,"end":2},"children":[]}]}]}""";
        var secondPath = Path.Combine(_fixtures, "install.pdf");
        File.WriteAllText(secondPath, TestFixtures.CreateTextPdf(
            "PAGE1 TOTALCHROM INSTALL OVERVIEW complete steps.",
            "PAGE2 TOTALCHROM INSTALL DETAIL complete steps."));
        var treeClient = new FakeChatClient((messages, _, _) =>
        {
            var user = messages.LastOrDefault()?.Text ?? string.Empty;
            return Task.FromResult(user.Contains("生成层级目录树", StringComparison.Ordinal)
                ? overviewTreeJson
                : "answer");
        });
        var secondEngine = new KnowledgeQaEngine(
            new KnowledgeQaEngineOptions { TopKChapters = 3 },
            treeClient);
        var ingestor = new KnowledgeQaIngestor(secondEngine);
        var second = await ingestor.ImportAsync(
            new KnowledgeQaImportRequest(secondPath, "TotalChrom 安装说明", null, null, "1.0"),
            null);

        var docs = new KnowledgeQaCatalogStore().Read().Documents;
        var first = docs.Single(doc => doc.DocId != second.DocId);
        void SetRootChunkLength(string docId, int length)
        {
            var chunksPath = Path.Combine(KnowledgeQaPaths.JsonDocumentDirectory(docId), "chunks.json");
            var chunks = KnowledgeQaJson.Read<ChunksDocument>(chunksPath)!;
            var rootChunk = chunks.Chunks.Single(chunk => chunk.NodeId == "n0001" && chunk.ChunkKind == "parent");
            rootChunk.Text = new string('x', length);
            KnowledgeQaJson.Write(chunksPath, chunks);
        }

        SetRootChunkLength(first.DocId, 7000);
        SetRootChunkLength(second.DocId, 9000);

        var navigator = new FakeChatClient
        {
            ResponseHandler = (_, _, _) =>
                Task.FromResult("""{"drillDown":[],"answerNodes":["n0001"],"reason":"整体流程"}"""),
        };
        engine.ChatClient = navigator;
        var retriever = new KnowledgeQaRetriever(engine);

        var result = await retriever.RetrieveAsync("TotalChrom 如何安装");

        var source = Assert.Single(result.Sources);
        Assert.Equal("TotalChrom 安装说明", source.DocTitle);
        Assert.Equal(9000, source.Text.Length);
    }

    [Fact]
    public async Task Retrieve_InvalidJson_RetriesOnceThenLexicalFallbackDegraded()
    {
        var engine = await CreateEngineWithDoc(new KnowledgeQaEngineOptions { TopKChapters = 3 });
        var navigator = new FakeChatClient
        {
            ResponseHandler = (_, _, _) => Task.FromResult("这不是 JSON"),
        };
        engine.ChatClient = navigator;
        var retriever = new KnowledgeQaRetriever(engine);

        var result = await retriever.RetrieveAsync("零点校准");

        Assert.True(result.Degraded);
        Assert.Equal(2, navigator.ResponseRequests.Count);
        var source = Assert.Single(result.Sources);
        Assert.Equal("n0002", source.NodeId);
        Assert.Contains("词面回退", source.Reason);
        Assert.Contains("SENTINEL-A", source.Text);
    }

    [Fact]
    public async Task Retrieve_NetworkError_ThrowsRetrievalException()
    {
        var engine = await CreateEngineWithDoc();
        var navigator = new FakeChatClient
        {
            ResponseHandler = (_, _, _) => throw new InvalidOperationException("network down"),
        };
        engine.ChatClient = navigator;
        var retriever = new KnowledgeQaRetriever(engine);

        var ex = await Assert.ThrowsAsync<KnowledgeQaRetrievalException>(() => retriever.RetrieveAsync("零点校准"));
        Assert.Contains("知识库检索失败", ex.Message);
        Assert.Contains("network down", ex.Message);
    }

    [Fact]
    public async Task Retrieve_EmptySelection_ReturnsNoSources()
    {
        var engine = await CreateEngineWithDoc();
        var navigator = new FakeChatClient
        {
            ResponseHandler = (_, _, _) =>
                Task.FromResult("""{"drillDown":[],"answerNodes":[],"reason":"没有相关章节"}"""),
        };
        engine.ChatClient = navigator;
        var retriever = new KnowledgeQaRetriever(engine);

        var result = await retriever.RetrieveAsync("完全无关的问题");
        Assert.Empty(result.Sources);
        Assert.Single(navigator.ResponseRequests);
    }

    [Fact]
    public async Task Retrieve_NoDocuments_ReturnsEmptyWithoutCallingModel()
    {
        var chatClient = new FakeChatClient();
        var engine = new KnowledgeQaEngine(new KnowledgeQaEngineOptions(), chatClient);
        var retriever = new KnowledgeQaRetriever(engine);
        var result = await retriever.RetrieveAsync("任意问题");
        Assert.Empty(result.Sources);
        Assert.Empty(chatClient.Requests);
    }

    [Fact]
    public async Task Retrieve_ModuleFilter_ExcludesOtherModules()
    {
        var engine = await CreateEngineWithDoc(new KnowledgeQaEngineOptions
        {
            ModuleFilter = "测量模块",
        });
        var navigator = new FakeChatClient
        {
            ResponseHandler = (messages, _, _) =>
            {
                var prompt = messages.LastOrDefault()?.Text ?? string.Empty;
                return Task.FromResult(prompt.Contains("\"nodeId\":\"n0002\"", StringComparison.Ordinal)
                    ? """{"drillDown":[],"answerNodes":["n0002"]}"""
                    : """{"drillDown":["n0001"],"answerNodes":[]}""");
            },
        };
        engine.ChatClient = navigator;
        var retriever = new KnowledgeQaRetriever(engine);
        var result = await retriever.RetrieveAsync("零点校准");
        Assert.Empty(result.Sources);
        Assert.Empty(navigator.ResponseRequests);

        engine.Options = new KnowledgeQaEngineOptions { ModuleFilter = " 校准模块 " };
        var result2 = await retriever.RetrieveAsync("零点校准");
        Assert.Single(result2.Sources);
    }

    [Fact]
    public async Task Retrieve_DisabledDocument_IsExcludedUntilEnabled()
    {
        var engine = await CreateEngineWithDoc(new KnowledgeQaEngineOptions { TopKChapters = 3 });
        var library = new KnowledgeQaLibrary(engine);
        var info = Assert.Single(library.List());
        Assert.True(info.IsEnabled);

        await library.SetEnabledAsync(info.DocId, false);
        Assert.False(library.List().Single().IsEnabled);
        Assert.False(new KnowledgeQaCatalogStore().Read().Documents.Single().IsEnabled);
        var metadataPath = Path.Combine(KnowledgeQaPaths.JsonDocumentDirectory(info.DocId), "doc.json");
        var metadata = KnowledgeQaJson.Read<DocumentMetadata>(metadataPath);
        Assert.NotNull(metadata);
        Assert.False(metadata!.IsEnabled);

        var navigator = new FakeChatClient
        {
            ResponseHandler = (messages, _, _) =>
            {
                var prompt = messages.LastOrDefault()?.Text ?? string.Empty;
                return Task.FromResult(prompt.Contains("\"nodeId\":\"n0002\"", StringComparison.Ordinal)
                    ? """{"drillDown":[],"answerNodes":["n0002"],"reason":"命中"}"""
                    : """{"drillDown":["n0001"],"answerNodes":[]}""");
            },
        };
        engine.ChatClient = navigator;
        var retriever = new KnowledgeQaRetriever(engine);

        var disabled = await retriever.RetrieveAsync("零点校准");
        Assert.Empty(disabled.Sources);
        Assert.Empty(navigator.ResponseRequests);

        await library.SetEnabledAsync(info.DocId, true);
        Assert.True(library.List().Single().IsEnabled);
        var enabled = await retriever.RetrieveAsync("零点校准");
        Assert.Single(enabled.Sources);
        Assert.NotEmpty(navigator.ResponseRequests);
    }

    [Fact]
    public void QueryBuilder_RecentTurns()
    {
        Assert.Equal("当前问题", QaQueryBuilder.Build("当前问题", new[] { "上一轮" }, 0));
        var withRecent = QaQueryBuilder.Build("当前问题", new[] { "第一轮", "第二轮" }, 1);
        Assert.Contains("最近相关追问", withRecent);
        Assert.Contains("第二轮", withRecent);
        Assert.DoesNotContain("第一轮", withRecent);
        Assert.Contains("当前问题", withRecent);

        var withTwo = QaQueryBuilder.Build("当前问题", new[] { "第一轮", "第二轮" }, 2);
        Assert.Contains("第一轮", withTwo);
        Assert.Contains("第二轮", withTwo);
    }
}
