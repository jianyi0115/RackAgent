using System.IO;
using RackAgent.KnowledgeQa;
using RackAgent.KnowledgeQa.Ingestion;
using RackAgent.KnowledgeQa.Retrieval;
using RackAgent.KnowledgeQa.Storage;
using Xunit;

namespace RackAgent.Tests;

public sealed class KnowledgeQaRetrievalOptimizationTests : IDisposable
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

    private readonly string _root = TestPaths.CreateTempDirectory("retrieval-opt");
    private readonly string _fixtures;

    public KnowledgeQaRetrievalOptimizationTests()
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

    private async Task<KnowledgeQaEngine> CreateEngineWithDocs(params (string FileName, string Title, string Sentinel)[] docs)
    {
        var treeClient = new FakeChatClient((messages, _, _) =>
        {
            var user = messages.LastOrDefault()?.Text ?? string.Empty;
            if (user.Contains("生成层级目录树", StringComparison.Ordinal))
            {
                return Task.FromResult(ThreePageTreeJson);
            }

            return Task.FromResult("answer");
        });
        var engine = new KnowledgeQaEngine(new KnowledgeQaEngineOptions
        {
            TopKChapters = 4,
            MaxNavigationDepth = 3,
        }, treeClient);
        var ingestor = new KnowledgeQaIngestor(engine);
        foreach (var (fileName, title, sentinel) in docs)
        {
            var pdfPath = Path.Combine(_fixtures, fileName);
            File.WriteAllText(pdfPath, TestFixtures.CreateTextPdf(
                $"{sentinel} PAGE1 ZERO CALIBRATION complete steps.",
                $"{sentinel} PAGE2 MAINTENANCE complete steps.",
                $"{sentinel} PAGE3 ERROR CODE E102 complete steps."));
            await ingestor.ImportAsync(
                new KnowledgeQaImportRequest(pdfPath, title, "校准模块", null, "1.0"),
                null);
        }

        return engine;
    }

    private static string TwoLevelResponse(string prompt)
    {
        if (prompt.Contains("\"nodeId\":\"n0002\"", StringComparison.Ordinal))
        {
            return """{"drillDown":[],"answerNodes":["n0004","n0002"],"reason":"命中叶子"}""";
        }

        return """{"drillDown":["n0001"],"answerNodes":[],"reason":"进入子层"}""";
    }

    [Fact]
    public void CachingRepository_RepeatedCalls_HitInnerOnce_IncludingNullResults()
    {
        var inner = new CountingRepository
        {
            Tree = null,
            Chunk = new Chunk { NodeId = "n0001", Text = "父块内容" },
            Images = null,
            Documents = new[] { new KnowledgeQaDocumentInfo { DocId = "doc1" } },
        };
        var caching = new CachingKnowledgeQaRepository(inner);

        Assert.Null(caching.GetTree("doc1"));
        Assert.Null(caching.GetTree("doc1"));
        var chunk1 = caching.GetParentChunk("doc1", "n0001");
        var chunk2 = caching.GetParentChunk("doc1", "n0001");
        Assert.NotNull(chunk1);
        Assert.Same(chunk1, chunk2);
        Assert.Null(caching.GetImages("doc1"));
        Assert.Null(caching.GetImages("doc1"));
        Assert.Single(caching.ListDocuments());
        Assert.Single(caching.ListDocuments());

        Assert.Equal(1, inner.GetTreeCalls);
        Assert.Equal(1, inner.GetParentChunkCalls);
        Assert.Equal(1, inner.GetImagesCalls);
        Assert.Equal(1, inner.ListDocumentsCalls);
    }

    [Fact]
    public async Task CachingRepository_ConcurrentCalls_HitInnerOnce()
    {
        var inner = new CountingRepository
        {
            Tree = new TreeDocument { DocId = "doc1" },
            Chunk = new Chunk { NodeId = "n0001", Text = "父块内容" },
            Images = new ImagesDocument { DocId = "doc1" },
            Documents = new[] { new KnowledgeQaDocumentInfo { DocId = "doc1" } },
            DelayMs = 50,
        };
        var caching = new CachingKnowledgeQaRepository(inner);

        var tasks = Enumerable.Range(0, 16).Select(_ => Task.Run(() =>
        {
            caching.GetTree("doc1");
            caching.GetParentChunk("doc1", "n0001");
            caching.GetImages("doc1");
            caching.ListDocuments();
        }));
        await Task.WhenAll(tasks);

        Assert.Equal(1, inner.GetTreeCalls);
        Assert.Equal(1, inner.GetParentChunkCalls);
        Assert.Equal(1, inner.GetImagesCalls);
        Assert.Equal(1, inner.ListDocumentsCalls);
    }

    [Fact]
    public async Task Retrieve_ParallelNavigation_PreservesCandidateAndPreorderOrder()
    {
        var engine = await CreateEngineWithDocs(
            ("manual-a.pdf", "手册A", "SENTINEL-A"),
            ("manual-b.pdf", "手册B", "SENTINEL-B"));

        var active = 0;
        var maxActive = 0;
        var sync = new object();
        var navigator = new FakeChatClient
        {
            ResponseHandler = async (messages, _, ct) =>
            {
                var prompt = messages.LastOrDefault()?.Text ?? string.Empty;
                lock (sync)
                {
                    active++;
                    maxActive = Math.Max(maxActive, active);
                }

                try
                {
                    // 文档 A 故意更慢，验证最终仍按候选顺序输出。
                    if (prompt.Contains("文档：《手册A》", StringComparison.Ordinal))
                    {
                        await Task.Delay(120, ct);
                    }
                    else if (prompt.Contains("文档：《手册B》", StringComparison.Ordinal))
                    {
                        await Task.Delay(10, ct);
                    }

                    return TwoLevelResponse(prompt);
                }
                finally
                {
                    lock (sync)
                    {
                        active--;
                    }
                }
            },
        };
        engine.ChatClient = navigator;
        var retriever = new KnowledgeQaRetriever(engine);

        var result = await retriever.RetrieveAsync("零点校准 E102");

        Assert.True(maxActive >= 2);
        Assert.False(result.Degraded);
        Assert.Equal(4, result.Sources.Count);
        Assert.Equal(new[] { "手册A", "手册A", "手册B", "手册B" }, result.Sources.Select(source => source.DocTitle));
        Assert.Equal(new[] { "n0002", "n0004", "n0002", "n0004" }, result.Sources.Select(source => source.NodeId));
        Assert.Equal(new[] { 1, 2, 3, 4 }, result.Sources.Select(source => source.Rank));
        Assert.Contains("SENTINEL-A", result.Sources[0].Text);
        Assert.Contains("SENTINEL-A", result.Sources[1].Text);
        Assert.Contains("SENTINEL-B", result.Sources[2].Text);
        Assert.Contains("SENTINEL-B", result.Sources[3].Text);
    }

    [Fact]
    public async Task Retrieve_UsesNavigationChatClient_WhenConfigured()
    {
        var engine = await CreateEngineWithDocs(("manual-a.pdf", "手册A", "SENTINEL-A"));
        engine.ChatClient = new FakeChatClient((_, _, _) =>
            throw new InvalidOperationException("不应调用默认 ChatClient"));
        var navigator = new FakeChatClient
        {
            ResponseHandler = (messages, _, _) =>
            {
                var prompt = messages.LastOrDefault()?.Text ?? string.Empty;
                if (prompt.Contains("\"nodeId\":\"n0002\"", StringComparison.Ordinal))
                {
                    return Task.FromResult("""{"drillDown":[],"answerNodes":["n0002"],"reason":"命中叶子"}""");
                }

                return Task.FromResult("""{"drillDown":["n0001"],"answerNodes":[]}""");
            },
        };
        engine.NavigationChatClient = navigator;
        var retriever = new KnowledgeQaRetriever(engine);

        var result = await retriever.RetrieveAsync("零点校准");

        var source = Assert.Single(result.Sources);
        Assert.Equal("n0002", source.NodeId);
        Assert.Contains("SENTINEL-A", source.Text);
        Assert.NotEmpty(navigator.ResponseRequests);
    }

    [Fact]
    public async Task Retrieve_InvalidJson_StillRetriesOnceThenLexicalFallback()
    {
        var engine = await CreateEngineWithDocs(("manual-a.pdf", "手册A", "SENTINEL-A"));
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
    }

    [Fact]
    public async Task Retrieve_OneDocumentFails_PropagatesRetrievalException()
    {
        var engine = await CreateEngineWithDocs(
            ("manual-a.pdf", "手册A", "SENTINEL-A"),
            ("manual-b.pdf", "手册B", "SENTINEL-B"));
        engine.ChatClient = new FakeChatClient
        {
            ResponseHandler = (messages, _, _) =>
            {
                var prompt = messages.LastOrDefault()?.Text ?? string.Empty;
                if (prompt.Contains("文档：《手册B》", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("network down");
                }

                return Task.FromResult(TwoLevelResponse(prompt));
            },
        };
        var retriever = new KnowledgeQaRetriever(engine);

        var ex = await Assert.ThrowsAsync<KnowledgeQaRetrievalException>(() => retriever.RetrieveAsync("零点校准"));
        Assert.Contains("知识库检索失败", ex.Message);
        Assert.Contains("network down", ex.Message);
    }

    [Fact]
    public async Task Retrieve_Cancellation_CancelsOtherDocumentNavigations()
    {
        var engine = await CreateEngineWithDocs(
            ("manual-a.pdf", "手册A", "SENTINEL-A"),
            ("manual-b.pdf", "手册B", "SENTINEL-B"));
        engine.ChatClient = new FakeChatClient(async (_, _, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return string.Empty;
        });
        var retriever = new KnowledgeQaRetriever(engine);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => retriever.RetrieveAsync("零点校准", cts.Token));
    }

    private sealed class CountingRepository : IKnowledgeQaRepository
    {
        public int GetTreeCalls;
        public int GetParentChunkCalls;
        public int GetImagesCalls;
        public int ListDocumentsCalls;
        public int DelayMs;

        public TreeDocument? Tree { get; init; }
        public Chunk? Chunk { get; init; }
        public ImagesDocument? Images { get; init; }
        public IReadOnlyList<KnowledgeQaDocumentInfo> Documents { get; init; } = Array.Empty<KnowledgeQaDocumentInfo>();

        public TreeDocument? GetTree(string docId)
        {
            Interlocked.Increment(ref GetTreeCalls);
            if (DelayMs > 0)
            {
                Thread.Sleep(DelayMs);
            }

            return Tree;
        }

        public Chunk? GetParentChunk(string docId, string nodeId)
        {
            Interlocked.Increment(ref GetParentChunkCalls);
            if (DelayMs > 0)
            {
                Thread.Sleep(DelayMs);
            }

            return Chunk;
        }

        public ImagesDocument? GetImages(string docId)
        {
            Interlocked.Increment(ref GetImagesCalls);
            if (DelayMs > 0)
            {
                Thread.Sleep(DelayMs);
            }

            return Images;
        }

        public IReadOnlyList<KnowledgeQaDocumentInfo> ListDocuments()
        {
            Interlocked.Increment(ref ListDocumentsCalls);
            if (DelayMs > 0)
            {
                Thread.Sleep(DelayMs);
            }

            return Documents;
        }
    }
}
