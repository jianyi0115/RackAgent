using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using RackAgent.KnowledgeQa;
using RackAgent.KnowledgeQa.Ingestion;
using RackAgent.Models;
using RackAgent.Services;
using RackAgent.ViewModels;
using Xunit;

namespace RackAgent.Tests;

public sealed class KnowledgeQaConfigTests : IDisposable
{
    private readonly string _dataDir = TestPaths.CreateTempDirectory("config");

    public KnowledgeQaConfigTests()
    {
        Environment.SetEnvironmentVariable("RackAGENT_DATA_DIR", _dataDir);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("RackAGENT_DATA_DIR", null);
        TestPaths.TryDelete(_dataDir);
    }

    private static IConfiguration BuildConfiguration(string knowledgeQaEnabled = "false") =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["RackAgent:DefaultModel:ProviderId"] = "p",
                ["RackAgent:DefaultModel:ModelId"] = "m",
                ["RackAgent:Providers:0:Id"] = "p",
                ["RackAgent:Providers:0:Name"] = "P",
                ["RackAgent:Providers:0:Kind"] = "openai-compatible",
                ["RackAgent:Providers:0:BaseUrl"] = "http://localhost/v1",
                ["RackAgent:Providers:0:Models:0:Id"] = "m",
                ["RackAgent:SystemPrompt"] = "default prompt",
                ["RackAgent:Temperature"] = "0.7",
                ["RackAgent:MaxOutputTokens"] = "1024",
                ["RackAgent:KnowledgeQa:Enabled"] = knowledgeQaEnabled,
                ["RackAgent:KnowledgeQa:StorageType"] = "JSON",
                ["RackAgent:KnowledgeQa:TopKChapters"] = "4",
                ["RackAgent:KnowledgeQa:MaxCandidateDocs"] = "2",
            })
            .Build();

    [Fact]
    public void Validate_AcceptsLegalValuesAndRejectsInvalid()
    {
        var options = new KnowledgeQaOptions();
        options.Normalize();
        Assert.Null(options.Validate());

        options.StorageType = "SQLITE_BM25";
        options.Normalize();
        Assert.Equal("sqlite_bm25", options.StorageType);
        Assert.Null(options.Validate());

        options.StorageType = "sqlitebogus";
        Assert.NotNull(options.Validate());
        Assert.Contains("json", options.Validate());

        Assert.NotNull(new KnowledgeQaOptions { TopKChapters = 0 }.Validate());
        Assert.NotNull(new KnowledgeQaOptions { TopKChapters = 6 }.Validate());
        Assert.NotNull(new KnowledgeQaOptions { MaxCandidateDocs = 0 }.Validate());
        Assert.NotNull(new KnowledgeQaOptions { MaxNavigationDepth = 7 }.Validate());
        Assert.NotNull(new KnowledgeQaOptions { MaxNodesPerLevel = 7 }.Validate());
        Assert.NotNull(new KnowledgeQaOptions { RecentTurns = 3 }.Validate());
        Assert.NotNull(new KnowledgeQaOptions { MinImageSide = 513 }.Validate());

        var modeOptions = new KnowledgeQaOptions { ApplicationMode = "CONVERSATIONAL" };
        modeOptions.Normalize();
        Assert.Equal("conversational", modeOptions.ApplicationMode);
        Assert.Null(modeOptions.Validate());

        Assert.Null(new KnowledgeQaOptions { ApplicationMode = "fixed_pipeline" }.Validate());
        Assert.Null(new KnowledgeQaOptions { ApplicationMode = "tool_calling" }.Validate());
        Assert.NotNull(new KnowledgeQaOptions { ApplicationMode = "bogus" }.Validate());
        Assert.NotNull(new KnowledgeQaOptions { ConversationHistoryTurns = 7 }.Validate());
        Assert.NotNull(new KnowledgeQaOptions { MaxSupplementalRetrievalRounds = 4 }.Validate());
        Assert.NotNull(new KnowledgeQaOptions { MaxKnowledgeToolCalls = 0 }.Validate());
        Assert.NotNull(new KnowledgeQaOptions { MaxKnowledgeToolCalls = 9 }.Validate());
    }

    [Fact]
    public void ConversationDocument_QaState_RoundTripsAndOldDocumentLoads()
    {
        var document = new ConversationDocument
        {
            Id = "conv1",
            QaState = new ConversationQaState
            {
                ActiveTopic = "零点校准",
                ActiveDocIds = { "doc1" },
                RecentEvidenceRefs = { new EvidenceRef { DocId = "doc1", NodeId = "n0002", LastUsedTurn = 1 } },
                RecentDialogue = { new QaDialogueEntry { Role = "user", Text = "零点校准" } },
                LastOutcome = "Answered",
            },
        };
        var json = JsonSerializer.Serialize(document);
        var loaded = JsonSerializer.Deserialize<ConversationDocument>(json);
        Assert.NotNull(loaded?.QaState);
        Assert.Equal("零点校准", loaded!.QaState!.ActiveTopic);
        Assert.Equal("n0002", Assert.Single(loaded.QaState.RecentEvidenceRefs).NodeId);
        Assert.Equal("零点校准", Assert.Single(loaded.QaState.RecentDialogue).Text);
        Assert.Equal("Answered", loaded.QaState.LastOutcome);

        var legacy = JsonSerializer.Deserialize<ConversationDocument>("""{"Id":"old","Messages":[]}""");
        Assert.NotNull(legacy);
        Assert.Null(legacy!.QaState);
    }

    [Fact]
    public void Clone_CopiesApplicationModeAndModeFields()
    {
        var original = new KnowledgeQaOptions
        {
            ApplicationMode = "conversational",
            ConversationHistoryTurns = 5,
            EnableQueryRewrite = false,
            ReusePreviousEvidence = false,
            MaxSupplementalRetrievalRounds = 2,
            EnableClarification = false,
            MaxKnowledgeToolCalls = 6,
        };

        var clone = original.Clone();
        clone.ApplicationMode = "tool_calling";
        clone.ConversationHistoryTurns = 1;
        clone.EnableQueryRewrite = true;
        clone.ReusePreviousEvidence = true;
        clone.MaxSupplementalRetrievalRounds = 0;
        clone.EnableClarification = true;
        clone.MaxKnowledgeToolCalls = 2;

        Assert.Equal("conversational", original.ApplicationMode);
        Assert.Equal(5, original.ConversationHistoryTurns);
        Assert.False(original.EnableQueryRewrite);
        Assert.False(original.ReusePreviousEvidence);
        Assert.Equal(2, original.MaxSupplementalRetrievalRounds);
        Assert.False(original.EnableClarification);
        Assert.Equal(6, original.MaxKnowledgeToolCalls);
    }

    [Fact]
    public void Clone_IsDeepCopy()
    {
        var original = new AppSettings
        {
            EnableThinking = true,
            KnowledgeQa = new KnowledgeQaOptions
            {
                Enabled = true,
                StorageType = "sqlite",
                TopKChapters = 2,
                EnableImageCaption = true,
                CaptionModel = new ModelReference { ProviderId = "p", ModelId = "m" },
                RetrievalModel = new ModelReference { ProviderId = "nav", ModelId = "fast" },
                RetrievalModelEnableThinking = true,
            },
        };

        var clone = original.Clone();
        clone.EnableThinking = false;
        clone.KnowledgeQa.Enabled = false;
        clone.KnowledgeQa.TopKChapters = 5;
        clone.KnowledgeQa.EnableImageCaption = false;
        clone.KnowledgeQa.CaptionModel!.ModelId = "other";
        clone.KnowledgeQa.RetrievalModel!.ModelId = "other-nav";
        clone.KnowledgeQa.RetrievalModelEnableThinking = false;

        Assert.True(original.EnableThinking);
        Assert.True(original.KnowledgeQa.Enabled);
        Assert.Equal(2, original.KnowledgeQa.TopKChapters);
        Assert.True(original.KnowledgeQa.EnableImageCaption);
        Assert.Equal("m", original.KnowledgeQa.CaptionModel!.ModelId);
        Assert.Equal("fast", original.KnowledgeQa.RetrievalModel!.ModelId);
        Assert.True(original.KnowledgeQa.RetrievalModelEnableThinking);
        Assert.Equal("sqlite", original.KnowledgeQa.StorageType);
    }

    [Fact]
    public void Load_LegacySettingsWithoutKnowledgeQa_InheritsDefaults()
    {
        var store = new SettingsStore(BuildConfiguration(), new FakeCredentialStore());
        File.WriteAllText(store.SettingsFilePath, """
            {
              "DefaultModel": { "ProviderId": "p", "ModelId": "m" },
              "Providers": [
                { "Id": "p", "Name": "P", "Kind": "openai-compatible", "BaseUrl": "http://localhost", "Models": [ { "Id": "m" } ] }
              ],
              "SystemPrompt": "legacy",
              "Temperature": 0.5,
              "MaxOutputTokens": 512,
              "ToolSets": []
            }
            """);

        var settings = store.Load();
        Assert.False(settings.KnowledgeQa.Enabled);
        Assert.Equal("json", settings.KnowledgeQa.StorageType);
        Assert.Equal("fixed_pipeline", settings.KnowledgeQa.ApplicationMode);
        Assert.Equal(3, settings.KnowledgeQa.ConversationHistoryTurns);
        Assert.True(settings.KnowledgeQa.EnableQueryRewrite);
        Assert.True(settings.KnowledgeQa.ReusePreviousEvidence);
        Assert.Equal(1, settings.KnowledgeQa.MaxSupplementalRetrievalRounds);
        Assert.True(settings.KnowledgeQa.EnableClarification);
        Assert.Equal(3, settings.KnowledgeQa.MaxKnowledgeToolCalls);
        Assert.Equal(4, settings.KnowledgeQa.TopKChapters);
        Assert.Equal(2, settings.KnowledgeQa.MaxCandidateDocs);
        Assert.Equal(80, settings.KnowledgeQa.MinImageSide);
        Assert.False(settings.EnableThinking);
        Assert.Null(settings.KnowledgeQa.RetrievalModel);
        Assert.False(settings.KnowledgeQa.RetrievalModelEnableThinking);
    }

    [Fact]
    public void Load_SavedSettingsNormalizesFields()
    {
        var store = new SettingsStore(BuildConfiguration(), new FakeCredentialStore());
        var settings = store.Load();
        settings.KnowledgeQa.Enabled = true;
        settings.KnowledgeQa.StorageType = "SQLITE";
        settings.KnowledgeQa.ModuleFilter = "  校准模块  ";
        store.Save(settings);

        var loaded = store.Load();
        Assert.True(loaded.KnowledgeQa.Enabled);
        Assert.Equal("sqlite", loaded.KnowledgeQa.StorageType);
        Assert.Equal("校准模块", loaded.KnowledgeQa.ModuleFilter);
    }

    [Fact]
    public void Load_ExistingSectionOverridesDefaults()
    {
        var store = new SettingsStore(BuildConfiguration(), new FakeCredentialStore());
        File.WriteAllText(store.SettingsFilePath, """
            {
              "Providers": [
                { "Id": "p", "Name": "P", "Kind": "openai-compatible", "BaseUrl": "http://localhost", "Models": [ { "Id": "m" } ] }
              ],
              "DefaultModel": { "ProviderId": "p", "ModelId": "m" },
              "KnowledgeQa": { "Enabled": true, "StorageType": "sqlite", "TopKChapters": 1 }
            }
            """);

        var loaded = store.Load();
        Assert.True(loaded.KnowledgeQa.Enabled);
        Assert.Equal("sqlite", loaded.KnowledgeQa.StorageType);
        Assert.Equal(1, loaded.KnowledgeQa.TopKChapters);
        // 未在用户文件中出现的字段沿用属性默认值
        Assert.Equal(3, loaded.KnowledgeQa.MaxCandidateDocs);
    }

    [Fact]
    public async Task SettingsViewModel_Reindex_UsesSelectedStorageTypeEvenBeforeSave_AndCreatesSqliteDatabase()
    {
        var knowledgeDir = Path.Combine(_dataDir, "knowledge");
        var previousKnowledgeDir = Environment.GetEnvironmentVariable("RackAGENT_KNOWLEDGE_DIR");
        Environment.SetEnvironmentVariable("RackAGENT_KNOWLEDGE_DIR", knowledgeDir);
        try
        {
            var store = new SettingsStore(BuildConfiguration(), new FakeCredentialStore());
            var engine = new KnowledgeQaEngine();
            var agentService = new FakeAgentService
            {
                ApplyHandler = settings => engine.Options = KnowledgeQaRuntimeFactory.Map(settings.KnowledgeQa),
            };
            var library = new KnowledgeQaLibrary(engine);
            var viewModel = new SettingsViewModel(
                store,
                new FakeCredentialStore(),
                new FakeToolSetRegistry(),
                agentService,
                new FakeModelCatalogService(),
                library,
                dialogService: null);
            viewModel.Load();
            Assert.Equal("json", viewModel.KnowledgeQaStorageType);
            Assert.False(File.Exists(KnowledgeQaPaths.DatabaseFile));

            // 只在下拉框切换为 sqlite，不点保存，直接点重建索引
            viewModel.KnowledgeQaStorageType = "sqlite";
            await viewModel.ReindexKnowledgeQaCommand.ExecuteAsync(null);

            Assert.Equal("sqlite", store.Load().KnowledgeQa.StorageType);
            Assert.Equal("sqlite", engine.Options.StorageType);
            Assert.Equal(1, agentService.ApplyCount);
            Assert.True(File.Exists(KnowledgeQaPaths.DatabaseFile));
            Assert.Contains("sqlite", viewModel.KnowledgeQaStatusSummary);
            Assert.DoesNotContain("JSON 模式", viewModel.StatusMessage);
            Assert.Contains("完成", viewModel.StatusMessage);
        }
        finally
        {
            Environment.SetEnvironmentVariable("RackAGENT_KNOWLEDGE_DIR", previousKnowledgeDir);
        }
    }

    [Fact]
    public async Task SettingsViewModel_StorageTypeDropdown_SavesSelection()
    {
        var store = new SettingsStore(BuildConfiguration(), new FakeCredentialStore());
        var agentService = new FakeAgentService();
        var viewModel = new SettingsViewModel(
            store,
            new FakeCredentialStore(),
            new FakeToolSetRegistry(),
            agentService,
            new FakeModelCatalogService());
        viewModel.Load();

        Assert.Equal("json", viewModel.KnowledgeQaStorageType);
        Assert.Equal(new[] { "json", "sqlite", "sqlite_bm25" }, viewModel.StorageTypeOptions.Select(o => o.Value).ToArray());

        viewModel.KnowledgeQaStorageType = "sqlite";
        bool? closed = null;
        viewModel.RequestClose += result => closed = result;
        await viewModel.SaveCommand.ExecuteAsync(null);

        Assert.True(closed);
        Assert.Equal("sqlite", store.Load().KnowledgeQa.StorageType);
        Assert.Equal("sqlite", viewModel.KnowledgeQaStorageType);
        Assert.Contains("存储模式：sqlite", viewModel.KnowledgeQaStatusSummary);

        viewModel.Load();
        Assert.Equal("sqlite", viewModel.KnowledgeQaStorageType);
        viewModel.KnowledgeQaStorageType = "sqlite_bm25";
        closed = null;
        await viewModel.SaveCommand.ExecuteAsync(null);
        Assert.True(closed);
        Assert.Equal("sqlite_bm25", store.Load().KnowledgeQa.StorageType);
    }

    [Fact]
    public async Task SettingsViewModel_ApplicationMode_LoadSaveAndValidationBlocksInvalid()
    {
        var store = new SettingsStore(BuildConfiguration(), new FakeCredentialStore());
        var initial = store.Load();
        initial.KnowledgeQa.Enabled = true;
        initial.KnowledgeQa.ApplicationMode = KnowledgeQaOptions.ModeConversational;
        initial.KnowledgeQa.ConversationHistoryTurns = 5;
        initial.KnowledgeQa.MaxSupplementalRetrievalRounds = 2;
        initial.KnowledgeQa.MaxKnowledgeToolCalls = 6;
        store.Save(initial);

        var agentService = new FakeAgentService();
        var viewModel = new SettingsViewModel(
            store,
            new FakeCredentialStore(),
            new FakeToolSetRegistry(),
            agentService,
            new FakeModelCatalogService());
        viewModel.Load();
        Assert.Equal("conversational", viewModel.KnowledgeQaApplicationMode);
        Assert.Equal(new[] { "fixed_pipeline", "conversational", "tool_calling" },
            viewModel.ApplicationModeOptions.Select(option => option.Value).ToArray());

        // 只改其他字段并保存，模式和模式字段都必须保留
        viewModel.SystemPrompt = "changed";
        bool? closed = null;
        viewModel.RequestClose += result => closed = result;
        await viewModel.SaveCommand.ExecuteAsync(null);
        Assert.True(closed);
        var saved = store.Load();
        Assert.Equal("conversational", saved.KnowledgeQa.ApplicationMode);
        Assert.Equal(5, saved.KnowledgeQa.ConversationHistoryTurns);
        Assert.Equal(2, saved.KnowledgeQa.MaxSupplementalRetrievalRounds);
        Assert.Equal(6, saved.KnowledgeQa.MaxKnowledgeToolCalls);

        // 切换模式并保存
        viewModel.KnowledgeQaApplicationMode = "tool_calling";
        closed = null;
        await viewModel.SaveCommand.ExecuteAsync(null);
        Assert.True(closed);
        Assert.Equal("tool_calling", store.Load().KnowledgeQa.ApplicationMode);
        Assert.Equal(5, store.Load().KnowledgeQa.ConversationHistoryTurns);

        // 非法模式不保存、不关窗、不应用设置
        var invalid = store.Load();
        invalid.KnowledgeQa.ApplicationMode = "bad_mode";
        store.Save(invalid);
        viewModel.Load();
        viewModel.SystemPrompt = "should not save";
        agentService.ApplyCount = 0;
        var before = File.ReadAllText(store.SettingsFilePath);
        closed = null;
        await viewModel.SaveCommand.ExecuteAsync(null);
        Assert.Null(closed);
        Assert.Contains("应用模式", viewModel.StatusMessage);
        Assert.Equal(before, File.ReadAllText(store.SettingsFilePath));
        Assert.Equal(0, agentService.ApplyCount);
    }

    [Fact]
    public async Task SettingsViewModel_RetrievalModelAndThinkingSettings_LoadSaveAndValidate()
    {
        var store = new SettingsStore(BuildConfiguration(), new FakeCredentialStore());
        store.Save(store.Load());
        var agentService = new FakeAgentService();
        var viewModel = new SettingsViewModel(
            store,
            new FakeCredentialStore(),
            new FakeToolSetRegistry(),
            agentService,
            new FakeModelCatalogService());
        viewModel.Load();

        Assert.True(viewModel.UseDefaultRetrievalModel);
        Assert.False(viewModel.EnableThinking);
        Assert.False(viewModel.RetrievalModelEnableThinking);

        // 未选择读取模型时不能保存
        var before = File.ReadAllText(store.SettingsFilePath);
        viewModel.UseDefaultRetrievalModel = false;
        Assert.Equal("p", viewModel.SelectedRetrievalProvider!.Id);
        Assert.Equal("m", viewModel.SelectedRetrievalModel!.ModelName);
        viewModel.SelectedRetrievalProvider = null;
        viewModel.SelectedRetrievalModel = null;
        bool? closed = null;
        viewModel.RequestClose += result => closed = result;
        await viewModel.SaveCommand.ExecuteAsync(null);
        Assert.Null(closed);
        Assert.Contains("知识库读取模型", viewModel.StatusMessage);
        Assert.Equal(before, File.ReadAllText(store.SettingsFilePath));

        // 选择提供商/模型，并开启通用思考与读取模型思考
        viewModel.SelectedRetrievalProvider = viewModel.Providers[0];
        viewModel.SelectedRetrievalModel = viewModel.SelectedRetrievalProvider!.Models[0];
        viewModel.RetrievalModelEnableThinking = true;
        viewModel.EnableThinking = true;
        await viewModel.SaveCommand.ExecuteAsync(null);

        Assert.True(closed);
        var saved = store.Load();
        Assert.True(saved.EnableThinking);
        Assert.Equal("p", saved.KnowledgeQa.RetrievalModel!.ProviderId);
        Assert.Equal("m", saved.KnowledgeQa.RetrievalModel.ModelId);
        Assert.True(saved.KnowledgeQa.RetrievalModelEnableThinking);

        // 重新加载后恢复控件状态；只改其他字段时仍保留读取模型与思考配置
        viewModel.Load();
        Assert.False(viewModel.UseDefaultRetrievalModel);
        Assert.Equal("p", viewModel.SelectedRetrievalProvider!.Id);
        Assert.Equal("m", viewModel.SelectedRetrievalModel!.ModelName);
        Assert.True(viewModel.RetrievalModelEnableThinking);
        Assert.True(viewModel.EnableThinking);

        viewModel.SystemPrompt = "changed prompt";
        closed = null;
        await viewModel.SaveCommand.ExecuteAsync(null);
        Assert.True(closed);
        var preserved = store.Load();
        Assert.Equal("m", preserved.KnowledgeQa.RetrievalModel!.ModelId);
        Assert.True(preserved.KnowledgeQa.RetrievalModelEnableThinking);
        Assert.True(preserved.EnableThinking);

        // 切回使用默认模型：RetrievalModel 置空
        viewModel.UseDefaultRetrievalModel = true;
        closed = null;
        await viewModel.SaveCommand.ExecuteAsync(null);
        Assert.True(closed);
        var defaulted = store.Load();
        Assert.Null(defaulted.KnowledgeQa.RetrievalModel);
    }

    [Fact]
    public async Task SettingsViewModel_AdvancedOptionsAndCaption_LoadSaveAndDefaultModel()
    {
        var store = new SettingsStore(BuildConfiguration(), new FakeCredentialStore());
        store.Save(store.Load());
        var agentService = new FakeAgentService();
        var viewModel = new SettingsViewModel(
            store,
            new FakeCredentialStore(),
            new FakeToolSetRegistry(),
            agentService,
            new FakeModelCatalogService());
        viewModel.Load();

        Assert.Equal(4, viewModel.KnowledgeQaTopKChapters);
        Assert.Equal(2, viewModel.KnowledgeQaMaxCandidateDocs);
        Assert.False(viewModel.ImageCaptionEnabled);

        viewModel.KnowledgeQaTopKChapters = 2;
        viewModel.KnowledgeQaMaxCandidateDocs = 5;
        viewModel.KnowledgeQaMaxNavigationDepth = 6;
        viewModel.KnowledgeQaMaxNodesPerLevel = 64;
        viewModel.KnowledgeQaRecentTurns = 2;
        viewModel.KnowledgeQaMinImageSide = 120;
        viewModel.KnowledgeQaRenderPageImages = true;
        viewModel.KnowledgeQaModuleFilter = " 校准模块 ";
        viewModel.ImageCaptionEnabled = true;
        viewModel.UseDefaultCaptionModel = false;
        viewModel.SelectedCaptionProvider = viewModel.Providers[0];
        viewModel.SelectedCaptionModel = viewModel.SelectedCaptionProvider!.Models[0];

        bool? closed = null;
        viewModel.RequestClose += result => closed = result;
        await viewModel.SaveCommand.ExecuteAsync(null);

        Assert.True(closed);
        var saved = store.Load();
        Assert.Equal(2, saved.KnowledgeQa.TopKChapters);
        Assert.Equal(5, saved.KnowledgeQa.MaxCandidateDocs);
        Assert.Equal(6, saved.KnowledgeQa.MaxNavigationDepth);
        Assert.Equal(64, saved.KnowledgeQa.MaxNodesPerLevel);
        Assert.Equal(2, saved.KnowledgeQa.RecentTurns);
        Assert.Equal(120, saved.KnowledgeQa.MinImageSide);
        Assert.True(saved.KnowledgeQa.RenderPageImages);
        Assert.Equal("校准模块", saved.KnowledgeQa.ModuleFilter);
        Assert.True(saved.KnowledgeQa.EnableImageCaption);
        Assert.Equal("p", saved.KnowledgeQa.CaptionModel!.ProviderId);
        Assert.Equal("m", saved.KnowledgeQa.CaptionModel.ModelId);

        // 开启图片描述并改用全局默认模型：CaptionModel 置空但保持启用
        viewModel.Load();
        Assert.True(viewModel.ImageCaptionEnabled);
        Assert.False(viewModel.UseDefaultCaptionModel);
        Assert.Equal("m", viewModel.SelectedCaptionModel!.ModelName);
        viewModel.UseDefaultCaptionModel = true;
        closed = null;
        await viewModel.SaveCommand.ExecuteAsync(null);
        Assert.True(closed);
        var defaultCaption = store.Load();
        Assert.True(defaultCaption.KnowledgeQa.EnableImageCaption);
        Assert.Null(defaultCaption.KnowledgeQa.CaptionModel);

        // 关闭图片描述开关
        viewModel.ImageCaptionEnabled = false;
        closed = null;
        await viewModel.SaveCommand.ExecuteAsync(null);
        Assert.True(closed);
        var disabledCaption = store.Load();
        Assert.False(disabledCaption.KnowledgeQa.EnableImageCaption);
        Assert.Null(disabledCaption.KnowledgeQa.CaptionModel);
    }

    [Fact]
    public async Task SettingsViewModel_Save_PreservesKnowledgeQaAndValidationBlocksSave()
    {
        var configuration = BuildConfiguration("false");
        var store = new SettingsStore(configuration, new FakeCredentialStore());
        var initial = store.Load();
        initial.KnowledgeQa.Enabled = true;
        initial.KnowledgeQa.StorageType = "sqlite_bm25";
        initial.KnowledgeQa.TopKChapters = 2;
        initial.KnowledgeQa.ModuleFilter = "校准";
        initial.KnowledgeQa.CaptionModel = new ModelReference { ProviderId = "p", ModelId = "vision" };
        store.Save(initial);

        var registry = new FakeToolSetRegistry();
        var agentService = new FakeAgentService();
        var viewModel = new SettingsViewModel(store, new FakeCredentialStore(), registry, agentService, new FakeModelCatalogService());
        viewModel.Load();

        // 只改系统提示词并保存，KnowledgeQa 高级字段不能丢
        viewModel.SystemPrompt = "new prompt";
        bool? closed = null;
        viewModel.RequestClose += result => closed = result;
        await viewModel.SaveCommand.ExecuteAsync(null);

        Assert.True(closed);
        var saved = store.Load();
        Assert.True(saved.KnowledgeQa.Enabled);
        Assert.Equal("sqlite_bm25", saved.KnowledgeQa.StorageType);
        Assert.Equal(2, saved.KnowledgeQa.TopKChapters);
        Assert.Equal("校准", saved.KnowledgeQa.ModuleFilter);
        Assert.Equal("vision", saved.KnowledgeQa.CaptionModel!.ModelId);
        Assert.Equal("new prompt", saved.SystemPrompt);

        // 非法 StorageType：不保存、不关窗、显示 StatusMessage
        var previousJson = File.ReadAllText(store.SettingsFilePath);
        var invalid = new KnowledgeQaOptions { Enabled = true, StorageType = "bad_mode" };
        store.Save(new AppSettings
        {
            DefaultModel = saved.DefaultModel,
            Providers = saved.Providers,
            SystemPrompt = "should not persist",
            KnowledgeQa = invalid,
        });
        var beforeInvalidJson = File.ReadAllText(store.SettingsFilePath);
        viewModel.Load();
        viewModel.SystemPrompt = "changed again";
        agentService.ApplyCount = 0;
        closed = null;
        await viewModel.SaveCommand.ExecuteAsync(null);

        Assert.Null(closed);
        Assert.False(string.IsNullOrWhiteSpace(viewModel.StatusMessage));
        Assert.Contains("存储类型", viewModel.StatusMessage);
        Assert.Equal(beforeInvalidJson, File.ReadAllText(store.SettingsFilePath));
        Assert.NotEqual(previousJson, beforeInvalidJson);
        Assert.Equal(0, agentService.ApplyCount);

        // Agent 构建失败（如 SQLite/FTS 错误）时也必须留在窗口内并显示原因
        store.Save(new AppSettings
        {
            DefaultModel = saved.DefaultModel,
            Providers = saved.Providers,
            SystemPrompt = "ok",
            KnowledgeQa = new KnowledgeQaOptions { Enabled = true, StorageType = "json" },
        });
        viewModel.Load();
        viewModel.SystemPrompt = "should not close";
        agentService.IsAgentReady = false;
        agentService.LastError = "知识库初始化失败：当前 SQLite 未启用 FTS5";
        closed = null;
        await viewModel.SaveCommand.ExecuteAsync(null);
        Assert.Null(closed);
        Assert.Contains("FTS5", viewModel.StatusMessage);
    }

    private sealed class FakeCredentialStore : ICredentialStore
    {
        private readonly Dictionary<string, string> _keys = new(StringComparer.OrdinalIgnoreCase);
        public bool HasApiKey(string providerId) => _keys.ContainsKey(providerId);
        public string? GetApiKey(string providerId) => _keys.GetValueOrDefault(providerId);
        public void SetApiKey(string providerId, string apiKey) => _keys[providerId] = apiKey;
        public void ClearApiKey(string providerId) => _keys.Remove(providerId);
        public void MigrateLegacyApiKey(string providerId) { }
    }

    private sealed class FakeToolSetRegistry : IToolSetRegistry
    {
        public IReadOnlyList<ToolSetDescriptor> ToolSets => Array.Empty<ToolSetDescriptor>();
        public event EventHandler? Changed { add { } remove { } }
        public void Load(IEnumerable<ToolSetDescriptor> sets) { }
        public void SetEnabled(string id, bool enabled) { }
        public void SetRequireConfirmation(string id, bool requireConfirmation) { }
        public IReadOnlyList<Microsoft.Extensions.AI.AIFunction> GetEnabledTools() => Array.Empty<Microsoft.Extensions.AI.AIFunction>();
    }

    private sealed class FakeAgentService : IAgentService
    {
        public int ApplyCount { get; set; }
        public bool IsRunning => false;
        public bool IsAgentReady { get; set; } = true;
        public bool IsKnowledgeQaEnabled { get; set; } = true;
        public bool IsDebugEnabled { get; set; }
        public string? LastDebugTraceId { get; set; }
        public string? LastError { get; set; }
        public string? CurrentModel => "p / m";
        public string? CurrentProviderId => "p";
        public string? CurrentModelId => "m";
        public event EventHandler? Changed { add { } remove { } }
        public Action<AppSettings>? ApplyHandler { get; set; }

        public Task ApplySettingsAsync(AppSettings settings, CancellationToken cancellationToken = default)
        {
            ApplyCount++;
            ApplyHandler?.Invoke(settings);
            return Task.CompletedTask;
        }
        public Task ResetSessionAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<string?> ExportSessionAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task RestoreSessionAsync(string? sessionJson, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SwitchConversationAsync(string? sessionJson, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SendAsync(string input, IProgress<AgentStreamEvent> progress, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FakeModelCatalogService : IModelCatalogService
    {
        public Task<IReadOnlyList<ModelCatalogEntry>> ListModelsAsync(string apiKey, string baseUrl, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ModelCatalogEntry>>(Array.Empty<ModelCatalogEntry>());
    }
}
