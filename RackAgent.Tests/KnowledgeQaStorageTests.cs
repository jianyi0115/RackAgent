using System.IO;
using Microsoft.Data.Sqlite;
using RackAgent.KnowledgeQa;
using RackAgent.KnowledgeQa.Ingestion;
using RackAgent.KnowledgeQa.Storage;
using Xunit;

namespace RackAgent.Tests;

public sealed class KnowledgeQaStorageTests : IDisposable
{
    private const string KnowledgeEnv = "RackAGENT_KNOWLEDGE_DIR";
    private readonly string _root = TestPaths.CreateTempDirectory("storage");

    public KnowledgeQaStorageTests()
    {
        Environment.SetEnvironmentVariable(KnowledgeEnv, _root);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(KnowledgeEnv, null);
        TestPaths.TryDelete(_root);
    }

    private static DocumentBundle CreateBundle(
        string docId = "doc1",
        string title = "XX仪器操作手册",
        string? module = "校准模块",
        string? docType = "manual",
        string summary = "零点校准与错误码 E102 说明",
        bool active = true,
        string status = "ready")
    {
        var imageId = $"img_{docId}_1";
        var tree = new TreeDocument
        {
            DocId = docId,
            LocatorKind = KnowledgeQaConstants.LocatorPage,
            Roots =
            {
                new TreeNode
                {
                    NodeId = "n0001",
                    Title = "第三章 校准",
                    SectionPath = "第三章 校准",
                    Locator = new Locator { Start = 1, End = 2 },
                    Summary = "校准步骤",
                    ImageIds = { imageId },
                    Children =
                    {
                        new TreeNode
                        {
                            NodeId = "n0002",
                            Title = "3.2 零点校准",
                            SectionPath = "第三章 校准 > 3.2 零点校准",
                            Locator = new Locator { Start = 1, End = 1 },
                            Summary = "零点校准步骤",
                        },
                    },
                },
            },
        };

        var chunks = new ChunksDocument
        {
            DocId = docId,
            Chunks =
            {
                new Chunk
                {
                    ChunkId = $"{docId}:n0002:p",
                    ParentId = null,
                    DocId = docId,
                    NodeId = "n0002",
                    ChunkKind = "parent",
                    Ordinal = 0,
                    SectionPath = "第三章 校准 > 3.2 零点校准",
                    LocatorStart = 1,
                    LocatorEnd = 1,
                    Text = "将参数 E102 置零后确认零点校准完成。",
                    ImageIds = { imageId },
                },
                new Chunk
                {
                    ChunkId = $"{docId}:n0002:c:0000",
                    ParentId = $"{docId}:n0002:p",
                    DocId = docId,
                    NodeId = "n0002",
                    ChunkKind = "child",
                    Ordinal = 0,
                    SectionPath = "第三章 校准 > 3.2 零点校准",
                    LocatorStart = 1,
                    LocatorEnd = 1,
                    Text = "将参数 E102 置零后确认零点校准完成。",
                    ImageIds = { imageId },
                },
            },
        };

        var images = new ImagesDocument
        {
            DocId = docId,
            Images =
            {
                new ImageMetadata
                {
                    ImageId = imageId,
                    DocId = docId,
                    PageNo = 1,
                    SectionPath = "第三章 校准 > 3.2 零点校准",
                    Bbox = new[] { 1.0, 2.0, 3.0, 4.0 },
                    Width = 100,
                    Height = 80,
                    Format = "png",
                    Sha256 = "abc",
                    StoragePath = $"images/{docId}/page_001/img_001.png",
                },
            },
        };

        var info = new KnowledgeQaDocumentInfo
        {
            DocId = docId,
            DocKey = KnowledgeQaIdentity.NormalizeKey(title, module),
            Title = title,
            ModuleName = module,
            DocType = docType,
            Version = "1.0",
            Summary = summary,
            IsActive = active,
            Status = status,
            SourceFile = $"library/sources/{docId}/manual.pdf",
            SourceSha256 = "sha-" + docId,
            LocatorKind = KnowledgeQaConstants.LocatorPage,
            CreatedAt = DateTimeOffset.UtcNow,
            IndexedAt = status == "ready" ? DateTimeOffset.UtcNow : null,
        };

        return new DocumentBundle
        {
            Info = info,
            Tree = tree,
            Chunks = chunks,
            Images = images,
        };
    }

    [Fact]
    public async Task JsonLayer_WritesReadableFiles_AndCatalogCanRebuildFromCorruption()
    {
        var pipeline = StoragePipelineFactory.Create("json");
        var bundle = CreateBundle();
        await pipeline.WriteAsync(bundle);

        Assert.False(File.Exists(KnowledgeQaPaths.DatabaseFile));
        var docDir = KnowledgeQaPaths.JsonDocumentDirectory("doc1");
        Assert.True(File.Exists(Path.Combine(docDir, "doc.json")));
        Assert.True(File.Exists(Path.Combine(docDir, "tree.json")));
        Assert.True(File.Exists(Path.Combine(docDir, "chunks.json")));
        Assert.True(File.Exists(Path.Combine(docDir, "images.json")));
        Assert.Contains("XX仪器操作手册", File.ReadAllText(Path.Combine(docDir, "doc.json")));

        var catalogStore = new KnowledgeQaCatalogStore();
        catalogStore.Write(new CatalogDocument { Documents = { bundle.Info } });
        Assert.Single(catalogStore.Read().Documents);

        // 损坏 catalog 后可从 JSON 基础层重建
        File.WriteAllText(KnowledgeQaPaths.CatalogFile, "{ not valid json");
        var rebuilt = catalogStore.Read();
        var doc = Assert.Single(rebuilt.Documents);
        Assert.Equal("doc1", doc.DocId);
        Assert.Equal("ready", doc.Status);
        Assert.True(doc.IsActive);
    }

    [Fact]
    public async Task SqliteLayer_RoundTripsAndTransactionRollsBackOnFailure()
    {
        var pipeline = StoragePipelineFactory.Create("sqlite");
        var bundle = CreateBundle();
        await pipeline.WriteAsync(bundle);

        var sqlite = new SqliteStorageLayer();
        var tree = sqlite.GetTree("doc1");
        Assert.NotNull(tree);
        Assert.Equal("第三章 校准", Assert.Single(tree!.Roots).Title);
        Assert.Equal("n0002", tree.Roots[0].Children[0].NodeId);
        Assert.Equal("page", tree.LocatorKind);

        var parent = sqlite.GetParentChunk("doc1", "n0002");
        Assert.NotNull(parent);
        Assert.Equal("将参数 E102 置零后确认零点校准完成。", parent!.Text);
        Assert.Equal(new[] { "img_doc1_1" }, parent.ImageIds);

        var images = sqlite.GetImages("doc1");
        Assert.Equal(100, Assert.Single(images!.Images).Width);
        Assert.Equal(new[] { 1.0, 2.0, 3.0, 4.0 }, images.Images[0].Bbox);
        Assert.Equal("ready", Assert.Single(sqlite.ListDocuments()).Status);

        // 写入失败：child 指向不存在的 parent -> 外键失败，事务回滚，旧数据保持
        var broken = CreateBundle("doc2", "坏文档");
        broken.Chunks.Chunks[1].ParentId = "missing-parent";
        await Assert.ThrowsAsync<KnowledgeQaStorageException>(() => pipeline.WriteAsync(broken));
        Assert.Equal(new[] { "doc1" }, sqlite.ListDocumentIds());
        Assert.Null(sqlite.GetTree("doc2"));
    }

    [Fact]
    public async Task SqliteRebuild_MatchesJsonSemantics_AndValidateDetectsMismatch()
    {
        var jsonRepo = new JsonKnowledgeQaRepository();
        var bundle = CreateBundle();
        await StoragePipelineFactory.Create("json").WriteAsync(bundle);
        var info = bundle.Info;
        var bundles = new[] { bundle };

        var reindex = new KnowledgeQaReindexService();
        await reindex.RebuildAsync("sqlite", bundles);

        var sqlite = new SqliteStorageLayer();
        var jsonTree = jsonRepo.GetTree("doc1")!;
        var sqliteTree = sqlite.GetTree("doc1")!;
        Assert.Equal(jsonTree.Roots[0].NodeId, sqliteTree.Roots[0].NodeId);
        Assert.Equal(jsonTree.Roots[0].Children[0].SectionPath, sqliteTree.Roots[0].Children[0].SectionPath);
        Assert.Equal(
            jsonRepo.GetParentChunk("doc1", "n0002")!.Text,
            sqlite.GetParentChunk("doc1", "n0002")!.Text);
        Assert.Equal(
            jsonRepo.GetImages("doc1")!.Images.Single().StoragePath,
            sqlite.GetImages("doc1")!.Images.Single().StoragePath);

        var valid = await sqlite.ValidateAsync(new[] { info.DocId });
        Assert.True(valid.IsValid);

        var invalid = await sqlite.ValidateAsync(new[] { "doc1", "missing" });
        Assert.False(invalid.IsValid);

        // Synchronize 检测到不一致后从 JSON 重建
        var state = await reindex.SynchronizeAsync("sqlite", new[] { info });
        Assert.True(state.Valid);
        Assert.Equal(1, sqlite.ListDocumentIds().Count);
    }

    [Fact]
    public async Task JsonMode_DoesNotCreateDatabase_AndDowngradeDeletesDerivedIndexes()
    {
        var bundle = CreateBundle();
        await StoragePipelineFactory.Create("json").WriteAsync(bundle);
        Assert.False(File.Exists(KnowledgeQaPaths.DatabaseFile));

        var reindex = new KnowledgeQaReindexService();
        await reindex.RebuildAsync("sqlite_bm25", new[] { bundle });
        Assert.True(File.Exists(KnowledgeQaPaths.DatabaseFile));
        Assert.True(SqliteBm25StorageLayer.FtsTableExists());

        // 降级 sqlite_bm25 -> sqlite：移除 docs_fts，保留其余 SQLite 表
        await reindex.SynchronizeAsync("sqlite", new[] { bundle.Info });
        Assert.False(SqliteBm25StorageLayer.FtsTableExists());
        Assert.NotNull(new SqliteStorageLayer().GetTree("doc1"));

        // 降级 sqlite -> json：删除数据库文件
        var state = await reindex.SynchronizeAsync("json", new[] { bundle.Info });
        Assert.True(state.Valid);
        Assert.False(File.Exists(KnowledgeQaPaths.DatabaseFile));
        Assert.True(File.Exists(Path.Combine(KnowledgeQaPaths.JsonDocumentDirectory("doc1"), "tree.json")));
    }

    [Fact]
    public async Task Bm25_OnlyInSqliteBm25_AndSearchFiltersActiveAndModule()
    {
        var active = CreateBundle("active", "离心机手册", "测量模块", "manual", "离心机转速设置 错误码 E102");
        var inactive = CreateBundle("inactive", "旧版离心机手册", "测量模块", "manual", "离心机转速设置 错误码 E102", active: false);
        var otherModule = CreateBundle("other", "离心机手册", "校准模块", "manual", "离心机转速设置 错误码 E102");
        var collection = new[] { active, inactive, otherModule };

        var reindex = new KnowledgeQaReindexService();
        await reindex.RebuildAsync("sqlite", collection);
        Assert.False(SqliteBm25StorageLayer.FtsTableExists());

        await reindex.RebuildAsync("sqlite_bm25", collection);
        Assert.True(SqliteBm25StorageLayer.FtsTableExists());

        var bm25 = new SqliteBm25StorageLayer();
        var hits = bm25.SearchDocumentIds("离心机 E102", 10);
        Assert.Contains("active", hits);
        Assert.Contains("other", hits);
        Assert.DoesNotContain("inactive", hits);

        var filtered = bm25.SearchDocumentIds("离心机 E102", 10, "测量模块");
        Assert.Equal(new[] { "active" }, filtered);

        // 禁用文档（通过 allowedDocIds 白名单排除）不占用 BM25 候选名额
        Assert.Equal(new[] { "active" }, bm25.SearchDocumentIds("离心机 E102", 10, null, new[] { "active" }));
        Assert.DoesNotContain("active", bm25.SearchDocumentIds("离心机 E102", 10, null, new[] { "other" }));
        Assert.Empty(bm25.SearchDocumentIds("离心机 E102", 10, null, Array.Empty<string>()));

        // 恶意查询字符串不会进入 MATCH 原文，也不抛异常
        Assert.NotNull(bm25.SearchDocumentIds("\" OR *", 10));
        Assert.NotNull(bm25.SearchDocumentIds("()) AND \"x", 10));
        // 无 token（只有标点）直接返回空
        Assert.Empty(bm25.SearchDocumentIds("，。！", 10));
    }

    [Fact]
    public async Task Fts5Unavailable_GivesClearError()
    {
        var bundle = CreateBundle();
        await StoragePipelineFactory.Create("json").WriteAsync(bundle);
        var reindex = new KnowledgeQaReindexService(
            fts5Probe: _ => false);
        var ex = await Assert.ThrowsAsync<KnowledgeQaStorageException>(
            () => reindex.RebuildAsync("sqlite_bm25", new[] { bundle }));
        Assert.Contains("FTS5", ex.Message);
        Assert.Contains("sqlite_bm25", ex.Message);
    }

    [Fact]
    public async Task StorageType_UnknownIsRejected()
    {
        Assert.Throws<KnowledgeQaStorageException>(() => StoragePipelineFactory.Create("bogus"));
    }

    [Fact]
    public async Task Reindex_ExcludesDisabledDocuments_AndToggleUpdatesDerivedIndex()
    {
        var bundle1 = CreateBundle("doc1", "旧版手册");
        var bundle2 = CreateBundle("doc2", "新版手册", summary: "零点校准与错误码 E102 说明");
        var catalogStore = new KnowledgeQaCatalogStore();
        catalogStore.Write(new CatalogDocument { Documents = { bundle1.Info, bundle2.Info } });
        await StoragePipelineFactory.Create("json").WriteAsync(bundle1);
        await StoragePipelineFactory.Create("json").WriteAsync(bundle2);

        var engine = new KnowledgeQaEngine(new KnowledgeQaEngineOptions { StorageType = "sqlite_bm25" });
        var library = new KnowledgeQaLibrary(engine);
        var sqlite = new SqliteStorageLayer();
        var bm25 = new SqliteBm25StorageLayer();

        // 重建索引只包含启用文档
        await library.ReindexAsync();
        Assert.Equal(new[] { "doc1", "doc2" }, sqlite.ListDocumentIds().OrderBy(id => id).ToArray());
        Assert.Equal(2, bm25.CountFtsRows());

        // 禁用文档：保留 JSON/源文件，但从 SQLite/FTS 移除
        await library.SetEnabledAsync("doc1", false);
        Assert.False(catalogStore.Read().Documents.Single(doc => doc.DocId == "doc1").IsEnabled);
        Assert.Equal(new[] { "doc2" }, sqlite.ListDocumentIds().ToArray());
        Assert.Equal(1, bm25.CountFtsRows());
        Assert.Contains("doc2", bm25.SearchDocumentIds("零点校准", 10));
        Assert.DoesNotContain("doc1", bm25.SearchDocumentIds("零点校准", 10));
        Assert.True(File.Exists(Path.Combine(KnowledgeQaPaths.JsonDocumentDirectory("doc1"), "tree.json")));

        // 再次重建索引：禁用文档不参与，仍只有 doc2
        await library.ReindexAsync();
        Assert.Equal(new[] { "doc2" }, sqlite.ListDocumentIds().ToArray());
        Assert.Equal(1, bm25.CountFtsRows());
        Assert.Contains("doc2", bm25.SearchDocumentIds("零点校准", 10));
        Assert.DoesNotContain("doc1", bm25.SearchDocumentIds("零点校准", 10));

        // 启动校验也以“ready 且启用”的文档集合为准
        var syncState = await engine.CreateReindexService().SynchronizeAsync(
            "sqlite_bm25",
            catalogStore.Read().Documents);
        Assert.True(syncState.Valid);
        Assert.False(syncState.Rebuilt);

        // 重新启用：自动补回派生索引
        await library.SetEnabledAsync("doc1", true);
        Assert.True(catalogStore.Read().Documents.Single(doc => doc.DocId == "doc1").IsEnabled);
        Assert.Equal(new[] { "doc1", "doc2" }, sqlite.ListDocumentIds().OrderBy(id => id).ToArray());
        Assert.Equal(2, bm25.CountFtsRows());
        Assert.Contains("doc1", bm25.SearchDocumentIds("零点校准", 10));
    }

    [Fact]
    public void KnowledgeRoot_DefaultsToBaseDirectoryKnowledge_AndEnvOverrides()
    {
        var previous = Environment.GetEnvironmentVariable(KnowledgeEnv);
        try
        {
            Environment.SetEnvironmentVariable(KnowledgeEnv, null);
            Assert.Equal(Path.Combine(AppContext.BaseDirectory, "knowledge"), KnowledgeQaPaths.Root);

            Environment.SetEnvironmentVariable(KnowledgeEnv, _root);
            Assert.Equal(Path.GetFullPath(_root), KnowledgeQaPaths.Root);
        }
        finally
        {
            Environment.SetEnvironmentVariable(KnowledgeEnv, previous);
        }
    }

    [Fact]
    public async Task KnowledgeDirectory_CanBeCopiedWithExe_RelativePathsRemainUsable()
    {
        var bundle = CreateBundle();
        await StoragePipelineFactory.Create("json").WriteAsync(bundle);
        var imageAbsolute = KnowledgeQaPaths.ToAbsolute(bundle.Images.Images[0].StoragePath);
        Directory.CreateDirectory(Path.GetDirectoryName(imageAbsolute)!);
        await File.WriteAllBytesAsync(imageAbsolute, new byte[] { 1, 2, 3 });
        var sourceAbsolute = KnowledgeQaPaths.ToAbsolute(bundle.Info.SourceFile);
        Directory.CreateDirectory(Path.GetDirectoryName(sourceAbsolute)!);
        await File.WriteAllBytesAsync(sourceAbsolute, new byte[] { 4, 5, 6 });
        var catalogStore = new KnowledgeQaCatalogStore();
        catalogStore.Write(new CatalogDocument { Documents = { bundle.Info } });

        var relocated = TestPaths.CreateTempDirectory("relocated");
        try
        {
            CopyDirectory(KnowledgeQaPaths.Root, relocated);
            Environment.SetEnvironmentVariable(KnowledgeEnv, relocated);

            var repository = new JsonKnowledgeQaRepository();
            Assert.NotNull(repository.GetTree("doc1"));
            Assert.NotNull(repository.GetParentChunk("doc1", "n0002"));
            var images = repository.GetImages("doc1")!;
            var imagePath = images.Images.Single().StoragePath;
            Assert.Equal($"images/doc1/page_001/img_001.png", imagePath);
            Assert.True(File.Exists(KnowledgeQaPaths.ToAbsolute(imagePath)));
            Assert.True(File.Exists(KnowledgeQaPaths.ToAbsolute(bundle.Info.SourceFile)));
            Assert.Single(new KnowledgeQaCatalogStore().Read().Documents);
        }
        finally
        {
            Environment.SetEnvironmentVariable(KnowledgeEnv, _root);
            TestPaths.TryDelete(relocated);
        }
    }

    [Fact]
    public async Task SqliteReadRepository_FallsBackToJsonWhenDatabaseCorrupted()
    {
        var bundle = CreateBundle();
        await StoragePipelineFactory.Create("json").WriteAsync(bundle);
        await StoragePipelineFactory.Create("sqlite").WriteAsync(bundle);
        var engine = new KnowledgeQaEngine(new KnowledgeQaEngineOptions { StorageType = "sqlite" });
        var repository = engine.CreateReadRepository();
        Assert.Equal("n0002", repository.GetTree("doc1")!.Roots[0].Children[0].NodeId);

        File.WriteAllBytes(KnowledgeQaPaths.DatabaseFile, new byte[] { 1, 2, 3, 4 });
        var tree = repository.GetTree("doc1");
        Assert.NotNull(tree);
        Assert.Equal("n0002", tree!.Roots[0].Children[0].NodeId);
        Assert.NotNull(repository.GetParentChunk("doc1", "n0002"));
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }
}
