using System.ClientModel.Primitives;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using ChatCompletionOptions = OpenAI.Chat.ChatCompletionOptions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using RackAgent.Diagnostics;
using RackAgent.KnowledgeQa;
using RackAgent.KnowledgeQa.Ingestion;
using RackAgent.KnowledgeQa.Prompts;
using RackAgent.KnowledgeQa.Retrieval;
using RackAgent.KnowledgeQa.Storage;
using RackAgent.Models;
using RackAgent.Services;
using Xunit;

namespace RackAgent.Tests;

public sealed class KnowledgeQaAgentIntegrationTests
{
    private const string KnowledgeEnv = "RackAGENT_KNOWLEDGE_DIR";
    private const string DataEnv = "RackAGENT_DATA_DIR";
    private const string SecretEvidence = "EVIDENCE-UNIQUE-SECRET-123";

    private const string TwoPageTreeJson =
        """
        {"roots":[{"title":"手册","summary":"整本手册","locator":{"start":1,"end":2},
          "children":[
            {"title":"第一章 零点校准","summary":"零点校准步骤","locator":{"start":1,"end":1},"children":[]},
            {"title":"第二章 日常维护","summary":"日常维护","locator":{"start":2,"end":2},"children":[]}
          ]}]}
        """;

    private sealed class Harness : IDisposable
    {
        private readonly string _root = TestPaths.CreateTempDirectory("agentqa");
        private readonly string _data;

        public Harness(
            bool seedDocument = true,
            bool reasoningModel = false,
            int recentTurns = 0,
            FakeChatClient? defaultClient = null,
            FakeChatClient? retrievalClient = null,
            bool enableThinking = false,
            bool retrievalThinking = false,
            bool deepSeekProvider = false,
            bool debug = false,
            IChatClient? customClient = null)
        {
            _data = Path.Combine(_root, "data");
            Directory.CreateDirectory(_data);
            Environment.SetEnvironmentVariable(KnowledgeEnv, Path.Combine(_root, "knowledge"));
            Environment.SetEnvironmentVariable(DataEnv, _data);

            Engine = new KnowledgeQaEngine(new KnowledgeQaEngineOptions(), null);
            if (seedDocument)
            {
                SeedAsync(reasoningModel).GetAwaiter().GetResult();
            }

            ChatClient = defaultClient ?? CreateNavigationAndAnswerClient();
            var byModel = retrievalClient is null
                ? null
                : new Dictionary<string, IChatClient>(StringComparer.OrdinalIgnoreCase) { ["deepseek-fast"] = retrievalClient };
            ChatClientFactory = new FakeChatClientFactory(customClient ?? ChatClient, byModel);
            RuntimeFactory = new KnowledgeQaRuntimeFactory(Engine, NullLoggerFactory.Instance);
            ToolRegistry = new FakeToolRegistry(CreateTool());
            Confirmation = new FakeConfirmation();
            AgentFactory = new AgentFactory(
                new IChatClientFactory[] { ChatClientFactory },
                ToolRegistry,
                Confirmation,
                RuntimeFactory,
                NullLoggerFactory.Instance,
                NullLogger<AgentFactory>.Instance);
            DebugStore = new AgentDebugStore();
            AgentService = new AgentService(AgentFactory, NullLogger<AgentService>.Instance, DebugStore, ToolRegistry);
            Settings = CreateSettings(
                reasoningModel,
                recentTurns,
                retrievalClient is not null,
                enableThinking,
                retrievalThinking,
                deepSeekProvider,
                debug);
        }

        public KnowledgeQaEngine Engine { get; }

        public FakeChatClient ChatClient { get; set; }

        public FakeChatClientFactory ChatClientFactory { get; }

        public KnowledgeQaRuntimeFactory RuntimeFactory { get; }

        public FakeToolRegistry ToolRegistry { get; }

        public FakeConfirmation Confirmation { get; }

        public AgentFactory AgentFactory { get; }

        public AgentService AgentService { get; }

        public AgentDebugStore DebugStore { get; }

        public AppSettings Settings { get; }

        private static AIFunction CreateTool() =>
            AIFunctionFactory.Create((Func<string, string>)(input => "tool:" + input), "dummy_tool");

        private static AppSettings CreateSettings(
            bool reasoningModel,
            int recentTurns,
            bool hasRetrievalModel = false,
            bool enableThinking = false,
            bool retrievalThinking = false,
            bool deepSeekProvider = false,
            bool debug = false)
        {
            var provider = new ModelProviderConfig
            {
                Id = "p",
                Name = "P",
                Kind = ProviderKinds.OpenAiCompatible,
                BaseUrl = deepSeekProvider ? "https://api.deepseek.com/v1" : "http://localhost/v1",
                Models = { new ModelConfig { Id = reasoningModel ? "o3-mini" : "m" } },
            };
            if (hasRetrievalModel)
            {
                provider.Models.Add(new ModelConfig { Id = "deepseek-fast" });
            }

            return new AppSettings
            {
                DefaultModel = new ModelReference { ProviderId = "p", ModelId = reasoningModel ? "o3-mini" : "m" },
                Providers = { provider },
                SystemPrompt = "普通模式系统提示词",
                Temperature = 0.5f,
                MaxOutputTokens = 512,
                EnableThinking = enableThinking,
                Debug = new AgentDebugOptions { Enabled = debug },
                KnowledgeQa = new KnowledgeQaOptions
                {
                    Enabled = true,
                    StorageType = "json",
                    TopKChapters = 3,
                    MaxNavigationDepth = 3,
                    RecentTurns = recentTurns,
                    RetrievalModel = hasRetrievalModel
                        ? new ModelReference { ProviderId = "p", ModelId = "deepseek-fast" }
                        : null,
                    RetrievalModelEnableThinking = retrievalThinking,
                },
            };
        }

        private async Task SeedAsync(bool reasoningModel)
        {
            var pdfPath = Path.Combine(_root, "manual.pdf");
            File.WriteAllText(pdfPath, TestFixtures.CreateTextPdf(
                $"Pump E102 zero calibration {SecretEvidence} complete procedure steps.",
                "Maintenance daily check SENTINEL-B complete procedure."));
            var treeClient = new FakeChatClient((messages, _, _) =>
            {
                var user = messages.LastOrDefault()?.Text ?? string.Empty;
                if (user.Contains("生成层级目录树", StringComparison.Ordinal))
                {
                    return Task.FromResult(TwoPageTreeJson);
                }

                return Task.FromResult("answer");
            });
            var previous = Engine.Options;
            Engine.Options = new KnowledgeQaEngineOptions();
            Engine.ChatClient = treeClient;
            await new KnowledgeQaIngestor(Engine).ImportAsync(
                new KnowledgeQaImportRequest(pdfPath, "操作手册", "校准模块", null, "1.0"),
                null);
            Engine.Options = previous;
        }

        private static FakeChatClient CreateNavigationAndAnswerClient()
        {
            return new FakeChatClient
            {
                ResponseHandler = (messages, _, _) =>
                {
                    var prompt = messages.LastOrDefault()?.Text ?? string.Empty;
                    if (prompt.Contains("问题：无关问题", StringComparison.Ordinal))
                    {
                        return Task.FromResult("""{"drillDown":[],"answerNodes":[],"reason":"无相关章节"}""");
                    }

                    if (prompt.Contains("\"nodeId\":\"n0002\"", StringComparison.Ordinal))
                    {
                        return Task.FromResult("""{"drillDown":[],"answerNodes":["n0002"],"reason":"命中零点校准"}""");
                    }

                    return Task.FromResult("""{"drillDown":["n0001"],"answerNodes":[],"reason":"查看目录"}""");
                },
                StreamingHandler = (_, _, _) => Task.FromResult("根据资料 [1]，先检查电源并执行零点校准。"),
            };
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable(KnowledgeEnv, null);
            Environment.SetEnvironmentVariable(DataEnv, null);
            TestPaths.TryDelete(_root);
        }
    }

    private sealed class FakeChatClientFactory : IChatClientFactory
    {
        private readonly IChatClient _default;
        private readonly IReadOnlyDictionary<string, IChatClient>? _byModel;

        public FakeChatClientFactory(IChatClient client, IReadOnlyDictionary<string, IChatClient>? byModel = null)
        {
            _default = client;
            _byModel = byModel;
        }

        public ProviderKind Kind => ProviderKind.OpenAICompatible;

        public Task<IChatClient> CreateAsync(
            ModelProviderConfig provider,
            ModelConfig model,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_byModel?.GetValueOrDefault(model.Id) ?? _default);
    }

    private sealed class FakeToolRegistry(AIFunction function) : IToolSetRegistry
    {
        private readonly ToolSetDescriptor _descriptor = new()
        {
            Id = "test.set",
            AssemblyName = "test",
            DisplayName = "测试工具集",
            Enabled = true,
            RequireConfirmation = false,
            Status = ToolSetStatus.Loaded,
            Tools = new[] { new ToolInfo("dummy_tool", "dummy") },
            Functions = new[] { function },
        };

        public IReadOnlyList<ToolSetDescriptor> ToolSets => new[] { _descriptor };

        public event EventHandler? Changed { add { } remove { } }

        public void Load(IEnumerable<ToolSetDescriptor> sets)
        {
        }

        public void SetEnabled(string id, bool enabled)
        {
        }

        public void SetRequireConfirmation(string id, bool requireConfirmation)
        {
        }

        public IReadOnlyList<AIFunction> GetEnabledTools() => new[] { function };
    }

    private sealed class FakeConfirmation : IToolConfirmationService
    {
        public Task<bool> ConfirmAsync(string toolName, string argumentsSummary, CancellationToken cancellationToken) =>
            Task.FromResult(true);
    }

    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private static Task<List<AgentStreamEvent>> SendAsync(AgentService service, string input)
    {
        var events = new List<AgentStreamEvent>();
        return SendCoreAsync();

        async Task<List<AgentStreamEvent>> SendCoreAsync()
        {
            await service.SendAsync(input, new SyncProgress<AgentStreamEvent>(events.Add), CancellationToken.None);
            return events;
        }
    }

    private static string JoinMessageTexts(IEnumerable<ChatMessage> messages) =>
        string.Join("\n", messages.Select(message => message.Text ?? string.Empty));

    private static List<string> GetToolResultTexts(IEnumerable<ChatMessage> messages) =>
        messages.SelectMany(message => message.Contents)
            .OfType<FunctionResultContent>()
            .Select(content => content.Result?.ToString() ?? string.Empty)
            .ToList();

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    [Fact]
    public async Task QaSend_Hit_InjectsEvidenceInStreamOnly_EmitsSources_SessionJsonClean_SecondRoundCurrentEvidenceOnly()
    {
        using var harness = new Harness();
        await harness.AgentService.ApplySettingsAsync(harness.Settings);
        Assert.True(harness.AgentService.IsAgentReady);

        var events = await SendAsync(harness.AgentService, "零点校准");

        Assert.Contains(events, e => e.Kind == AgentStreamEventKind.Status && e.Text.Contains("正在检索知识库"));
        Assert.Contains(events, e => e.Kind == AgentStreamEventKind.Status && e.Text.Contains("正在生成回答"));
        var retrievalStatusIndex = events.FindIndex(e => e.Kind == AgentStreamEventKind.Status && e.Text.Contains("正在检索知识库"));
        var generationStatusIndex = events.FindIndex(e => e.Kind == AgentStreamEventKind.Status && e.Text.Contains("正在生成回答"));
        Assert.True(retrievalStatusIndex >= 0 && generationStatusIndex > retrievalStatusIndex);
        Assert.Contains(events, e => e.Kind == AgentStreamEventKind.AssistantText && e.Text.Contains("资料 [1]"));
        var sourceEvent = Assert.Single(events, e => e.Kind == AgentStreamEventKind.QaSources);
        var source = Assert.Single(sourceEvent.Sources!);
        Assert.Equal(1, source.Rank);
        Assert.Equal("操作手册", source.DocTitle);
        Assert.Equal("手册 > 第一章 零点校准", source.SectionPath);
        Assert.Equal("page", source.LocatorKind);
        Assert.Equal(1, source.LocatorStart);
        Assert.Equal(1, source.LocatorEnd);
        Assert.Equal("第 1 页", source.LocatorText);

        // 生成请求只发原始用户输入 + 证据注入消息；模型看到 [资料 1] 与父块全文
        Assert.Single(harness.ChatClient.StreamingRequests);
        var firstStreaming = harness.ChatClient.StreamingRequests[0];
        var joined = JoinMessageTexts(firstStreaming);
        Assert.Contains("[资料 1]", joined);
        Assert.Contains(SecretEvidence, joined);
        Assert.Contains("零点校准", joined);
        Assert.Equal(1, CountOccurrences(joined, SecretEvidence));
        var firstOptions = harness.ChatClient.StreamingOptions.Last();
        Assert.NotNull(firstOptions);
        Assert.Contains("只能使用本轮提供的【参考资料】", firstOptions!.Instructions);
        Assert.True(firstOptions.Tools is null || firstOptions.Tools.Count == 0);
        // 普通模式的系统提示词在 QA 模式不生效
        Assert.DoesNotContain("普通模式系统提示词", firstOptions.Instructions ?? string.Empty);

        // SessionJson 不包含证据全文/注入文本
        var session1 = await harness.AgentService.ExportSessionAsync();
        Assert.NotNull(session1);
        Assert.DoesNotContain(SecretEvidence, session1);
        Assert.DoesNotContain("[资料 1]", session1);
        Assert.Contains("零点校准", session1);

        // 导航只在本轮预检调用 2 次（根->叶子），TextSearchProvider 不触发第二次导航
        var navCallsAfterFirst = harness.ChatClient.ResponseRequests.Count;
        Assert.Equal(2, navCallsAfterFirst);

        // 第二轮：发给 fake client 的上下文只含当前一份证据，不包含上一轮证据副本
        var events2 = await SendAsync(harness.AgentService, "零点校准");
        Assert.Single(events2, e => e.Kind == AgentStreamEventKind.QaSources);
        Assert.Equal(2, harness.ChatClient.StreamingRequests.Count);
        Assert.Equal(navCallsAfterFirst + 2, harness.ChatClient.ResponseRequests.Count);

        var secondStreaming = harness.ChatClient.StreamingRequests[1];
        var secondJoined = JoinMessageTexts(secondStreaming);
        Assert.Equal(1, CountOccurrences(secondJoined, SecretEvidence));
        Assert.Contains("根据资料 [1]，先检查电源并执行零点校准。", secondJoined);
        Assert.Equal(1, secondStreaming.Count(m => m.Text?.Contains("零点校准", StringComparison.Ordinal) == true &&
                                                    m.Text?.Contains("[资料 1]", StringComparison.Ordinal) == true));

        var session2 = await harness.AgentService.ExportSessionAsync();
        Assert.NotNull(session2);
        Assert.DoesNotContain(SecretEvidence, session2);
    }

    [Fact]
    public async Task QaZeroHit_NoGenerationAndNoSessionChange_FixedRefusal()
    {
        using var harness = new Harness();
        await harness.AgentService.ApplySettingsAsync(harness.Settings);
        var sessionBefore = await harness.AgentService.ExportSessionAsync();

        var events = await SendAsync(harness.AgentService, "无关问题");

        Assert.DoesNotContain(events, e => e.Kind == AgentStreamEventKind.QaSources);
        Assert.DoesNotContain(events, e => e.Kind == AgentStreamEventKind.Error);
        var refusal = Assert.Single(events, e => e.Kind == AgentStreamEventKind.AssistantText);
        Assert.Equal(KnowledgeQaPrompts.NoEvidence, refusal.Text);
        Assert.DoesNotContain(KnowledgeQaPrompts.EmptyLibraryHint, refusal.Text);

        Assert.Empty(harness.ChatClient.StreamingRequests);
        Assert.Empty(harness.ChatClient.StreamingOptions);
        Assert.Single(harness.ChatClient.ResponseRequests); // 仅一次导航判定空选择
        Assert.DoesNotContain(events, e => e.Kind == AgentStreamEventKind.Status && e.Text.Contains("正在生成回答"));

        var sessionAfter = await harness.AgentService.ExportSessionAsync();
        Assert.Equal(sessionBefore, sessionAfter);
    }

    [Fact]
    public async Task QaEmptyLibrary_RefusalIncludesImportHint_NoModelCalls()
    {
        using var harness = new Harness(seedDocument: false);
        await harness.AgentService.ApplySettingsAsync(harness.Settings);

        var events = await SendAsync(harness.AgentService, "任意问题");

        var refusal = Assert.Single(events, e => e.Kind == AgentStreamEventKind.AssistantText);
        Assert.Contains(KnowledgeQaPrompts.NoEvidence, refusal.Text);
        Assert.Contains(KnowledgeQaPrompts.EmptyLibraryHint, refusal.Text);
        Assert.Empty(harness.ChatClient.Requests);
        Assert.True(harness.AgentService.IsAgentReady);
    }

    [Fact]
    public async Task QaNetworkError_ReportsErrorAndDoesNotGenerate()
    {
        using var harness = new Harness();
        await harness.AgentService.ApplySettingsAsync(harness.Settings);
        harness.ChatClient.ResponseHandler = (_, _, _) => throw new InvalidOperationException("network down");

        var events = await SendAsync(harness.AgentService, "零点校准");

        var error = Assert.Single(events, e => e.Kind == AgentStreamEventKind.Error);
        Assert.Contains("知识库检索失败", error.Text);
        Assert.Contains("network down", error.Text);
        Assert.DoesNotContain(events, e => e.Kind == AgentStreamEventKind.AssistantText);
        Assert.DoesNotContain(events, e => e.Kind == AgentStreamEventKind.QaSources);
        Assert.Empty(harness.ChatClient.StreamingRequests);
    }

    [Fact]
    public async Task QaMode_NoTools_NormalModeStillMountsTools()
    {
        using var harness = new Harness();
        await harness.AgentService.ApplySettingsAsync(harness.Settings);
        await SendAsync(harness.AgentService, "零点校准");

        var qaOptions = harness.ChatClient.StreamingOptions.Last();
        Assert.NotNull(qaOptions);
        Assert.True(qaOptions!.Tools is null || qaOptions.Tools.Count == 0);

        var normalSettings = harness.Settings.Clone();
        normalSettings.KnowledgeQa.Enabled = false;
        await harness.AgentService.ApplySettingsAsync(normalSettings);
        Assert.True(harness.AgentService.IsAgentReady);

        await SendAsync(harness.AgentService, "普通问题");
        var normalOptions = harness.ChatClient.StreamingOptions.Last();
        Assert.NotNull(normalOptions);
        Assert.NotNull(normalOptions!.Tools);
        Assert.Contains(normalOptions.Tools!, tool => tool.Name == "dummy_tool");
        Assert.Contains("普通模式系统提示词", normalOptions.Instructions ?? string.Empty);
    }

    [Fact]
    public async Task QaSampling_RespectsModelCapabilities_DoesNotHardcodeTemperature()
    {
        using var normalHarness = new Harness(reasoningModel: false);
        await normalHarness.AgentService.ApplySettingsAsync(normalHarness.Settings);
        await SendAsync(normalHarness.AgentService, "零点校准");
        Assert.Equal(0.5f, normalHarness.ChatClient.StreamingOptions.Last()!.Temperature);

        using var reasoningHarness = new Harness(reasoningModel: true);
        await reasoningHarness.AgentService.ApplySettingsAsync(reasoningHarness.Settings);
        await SendAsync(reasoningHarness.AgentService, "零点校准");
        Assert.Null(reasoningHarness.ChatClient.StreamingOptions.Last()!.Temperature);
    }

    [Fact]
    public async Task QaRecentTurns_UsesPreviousZeroHitQuestionInRetrievalQuery_AndBufferClearedOnSwitch()
    {
        using var harness = new Harness(recentTurns: 1);
        await harness.AgentService.ApplySettingsAsync(harness.Settings);

        await SendAsync(harness.AgentService, "无关问题");
        await SendAsync(harness.AgentService, "零点校准");

        var navPrompts = harness.ChatClient.ResponseRequests
            .Select(request => request.LastOrDefault()?.Text ?? string.Empty)
            .ToList();
        Assert.Contains(navPrompts, prompt =>
            prompt.Contains("最近相关追问", StringComparison.Ordinal) &&
            prompt.Contains("无关问题", StringComparison.Ordinal) &&
            prompt.Contains("零点校准", StringComparison.Ordinal));

        // 关闭设置/切换会话后清空最近提问缓冲
        await harness.AgentService.SwitchConversationAsync(null);
        var countBefore = harness.ChatClient.ResponseRequests.Count;
        await SendAsync(harness.AgentService, "零点校准");
        var newPrompts = harness.ChatClient.ResponseRequests.Skip(countBefore)
            .Select(request => request.LastOrDefault()?.Text ?? string.Empty)
            .ToList();
        Assert.NotEmpty(newPrompts);
        Assert.All(newPrompts, prompt => Assert.DoesNotContain("最近相关追问", prompt));
    }

    [Fact]
    public async Task QaImageCaption_EnabledWithoutDedicatedModel_UsesDefaultClient_AndToggleDisables()
    {
        using var harness = new Harness();
        harness.Settings.KnowledgeQa.EnableImageCaption = true;
        harness.Settings.KnowledgeQa.CaptionModel = null;

        await harness.AgentService.ApplySettingsAsync(harness.Settings);
        Assert.True(harness.AgentService.IsAgentReady);
        Assert.NotNull(harness.Engine.CaptionClient);

        harness.Settings.KnowledgeQa.EnableImageCaption = false;
        await harness.AgentService.ApplySettingsAsync(harness.Settings);
        Assert.True(harness.AgentService.IsAgentReady);
        Assert.Null(harness.Engine.CaptionClient);
    }

    [Fact]
    public async Task QaImageReference_EvidenceCarriesImageIdAndCaption_ModelMarkdownReferenceMapsToSourceImage()
    {
        var root = TestPaths.CreateTempDirectory("agentimage");
        var knowledgeDir = Path.Combine(root, "knowledge");
        var dataDir = Path.Combine(root, "data");
        Directory.CreateDirectory(knowledgeDir);
        Directory.CreateDirectory(dataDir);
        Environment.SetEnvironmentVariable(KnowledgeEnv, knowledgeDir);
        Environment.SetEnvironmentVariable(DataEnv, dataDir);
        try
        {
            var docxPath = Path.Combine(root, "manual.docx");
            TestFixtures.CreateDocx(docxPath, TestFixtures.CreatePng(120, 90));
            const string treeJson = """{"roots":[{"title":"全部","summary":"全部内容","locator":{"start":1,"end":6},"children":[]}]}""";
            var captionClient = new FakeChatClient((_, _, _) => Task.FromResult("参数界面截图：显示 E102"));
            var treeClient = new FakeChatClient((messages, _, _) =>
            {
                var user = messages.LastOrDefault()?.Text ?? string.Empty;
                return Task.FromResult(user.Contains("生成层级目录树", StringComparison.Ordinal) ? treeJson : "answer");
            });
            var engine = new KnowledgeQaEngine(
                new KnowledgeQaEngineOptions { CaptionModelLabel = "local-vlm/qwen-vl" },
                treeClient)
            {
                CaptionClient = captionClient,
            };
            var info = await new KnowledgeQaIngestor(engine).ImportAsync(
                new KnowledgeQaImportRequest(docxPath, "图文手册", "校准模块", "manual", "1.0"),
                null);
            var image = Assert.Single(new JsonKnowledgeQaRepository().GetImages(info.DocId)!.Images);
            Assert.Equal("参数界面截图：显示 E102", image.Caption);

            var hostClient = new FakeChatClient
            {
                ResponseHandler = (_, _, _) =>
                    Task.FromResult("""{"drillDown":[],"answerNodes":["n0001"],"reason":"命中"}"""),
                StreamingHandler = (_, _, _) =>
                    Task.FromResult($"操作说明见下图。\n\n![参数界面](knowledgeqa-image://{image.ImageId})\n\n依据 [资料 1]。"),
            };
            var chatClientFactory = new FakeChatClientFactory(hostClient);
            var runtimeFactory = new KnowledgeQaRuntimeFactory(engine, NullLoggerFactory.Instance);
            var tool = AIFunctionFactory.Create((Func<string, string>)(input => input), "dummy_tool");
            var agentFactory = new AgentFactory(
                new IChatClientFactory[] { chatClientFactory },
                new FakeToolRegistry(tool),
                new FakeConfirmation(),
                runtimeFactory,
                NullLoggerFactory.Instance,
                NullLogger<AgentFactory>.Instance);
            var agentService = new AgentService(agentFactory, NullLogger<AgentService>.Instance);
            var settings = new AppSettings
            {
                DefaultModel = new ModelReference { ProviderId = "p", ModelId = "m" },
                Providers =
                {
                    new ModelProviderConfig
                    {
                        Id = "p",
                        Name = "P",
                        Kind = ProviderKinds.OpenAiCompatible,
                        BaseUrl = "http://localhost/v1",
                        Models = { new ModelConfig { Id = "m" } },
                    },
                },
                SystemPrompt = "普通系统提示词",
                Temperature = 0.5f,
                MaxOutputTokens = 512,
                KnowledgeQa = new KnowledgeQaOptions
                {
                    Enabled = true,
                    StorageType = "json",
                    TopKChapters = 3,
                    MaxNavigationDepth = 3,
                },
            };
            await agentService.ApplySettingsAsync(settings);
            Assert.True(agentService.IsAgentReady);

            var events = await SendAsync(agentService, "怎么校准？");

            // 1) 参考资料中带文本 + 图片描述 + 图片 ID
            var streamingRequest = Assert.Single(hostClient.StreamingRequests);
            var injected = JoinMessageTexts(streamingRequest);
            Assert.Contains("可引用图片", injected);
            Assert.Contains($"图片ID: {image.ImageId}", injected);
            Assert.Contains("参数界面截图：显示 E102", injected);
            Assert.Contains("knowledgeqa-image://", injected);
            Assert.DoesNotContain("【图：参数界面截图：显示 E102】", injected);
            Assert.Contains($"【图片ID：{image.ImageId}】", injected);
            Assert.Equal(injected.IndexOf("参数界面截图：显示 E102", StringComparison.Ordinal),
                injected.LastIndexOf("参数界面截图：显示 E102", StringComparison.Ordinal));
            var instructions = hostClient.StreamingOptions.Last()!.Instructions ?? string.Empty;
            Assert.Contains("knowledgeqa-image://<图片ID>", instructions);
            Assert.Contains("只能引用本轮参考资料中列出的图片ID", instructions);
            Assert.Contains("正文中出现该图片ID标记", instructions);
            Assert.Contains("同一图片ID在一轮回答中最多引用一次", instructions);

            // 2) 流式回答里的 Markdown 图片引用 + 3) 来源事件带图片元数据供渲染解析
            var answer = string.Concat(events.Where(e => e.Kind == AgentStreamEventKind.AssistantText).Select(e => e.Text));
            Assert.Contains($"![参数界面](knowledgeqa-image://{image.ImageId})", answer);
            var sourceEvent = Assert.Single(events, e => e.Kind == AgentStreamEventKind.QaSources);
            var source = Assert.Single(sourceEvent.Sources!);
            var sourceImage = Assert.Single(source.Images);
            Assert.Equal(image.ImageId, sourceImage.ImageId);
            Assert.Equal(image.StoragePath, sourceImage.Path);
            Assert.Equal("参数界面截图：显示 E102", sourceImage.Caption);
            Assert.Equal($"library/sources/{info.DocId}/manual.docx", source.SourceFile);
        }
        finally
        {
            Environment.SetEnvironmentVariable(KnowledgeEnv, null);
            Environment.SetEnvironmentVariable(DataEnv, null);
            TestPaths.TryDelete(root);
        }
    }

    [Fact]
    public async Task QaRetrievalModel_AndThinkingToggles_UseSeparateClientsAndThinkingFlags()
    {
        var defaultClient = new FakeChatClient
        {
            ResponseHandler = (_, _, _) => throw new InvalidOperationException("默认模型不应被用于知识库导航"),
            StreamingHandler = (_, _, _) => Task.FromResult("根据资料 [1]，先检查电源再执行零点校准。"),
        };
        var retrievalClient = new FakeChatClient
        {
            ResponseHandler = (messages, _, _) =>
            {
                var prompt = messages.LastOrDefault()?.Text ?? string.Empty;
                return Task.FromResult(prompt.Contains("\"nodeId\":\"n0002\"", StringComparison.Ordinal)
                    ? """{"drillDown":[],"answerNodes":["n0002"],"reason":"命中零点校准"}"""
                    : """{"drillDown":["n0001"],"answerNodes":[],"reason":"查看目录"}""");
            },
            StreamingHandler = (_, _, _) => Task.FromResult("读取模型不应被用于生成"),
        };
        using var harness = new Harness(
            defaultClient: defaultClient,
            retrievalClient: retrievalClient,
            enableThinking: true,
            retrievalThinking: false,
            deepSeekProvider: true);

        await harness.AgentService.ApplySettingsAsync(harness.Settings);
        Assert.True(harness.AgentService.IsAgentReady);

        var events = await SendAsync(harness.AgentService, "零点校准");

        Assert.Contains(events, e => e.Kind == AgentStreamEventKind.QaSources);
        Assert.NotEmpty(retrievalClient.ResponseRequests);
        Assert.Empty(defaultClient.ResponseRequests);
        Assert.Single(defaultClient.StreamingRequests);
        Assert.Empty(retrievalClient.StreamingRequests);

        // 默认模型思考开启
        var generationOptions = defaultClient.StreamingOptions.Last();
        Assert.NotNull(generationOptions?.RawRepresentationFactory);
        var generationRaw = Assert.IsType<ChatCompletionOptions>(
            generationOptions!.RawRepresentationFactory!(defaultClient));
        Assert.Contains("\"thinking\":{\"type\":\"enabled\"}", ModelReaderWriter.Write(generationRaw).ToString());

        // 知识库读取模型思考关闭
        var navigationOptions = retrievalClient.RequestOptions.Last();
        Assert.NotNull(navigationOptions?.RawRepresentationFactory);
        var navigationRaw = Assert.IsType<ChatCompletionOptions>(
            navigationOptions!.RawRepresentationFactory!(retrievalClient));
        Assert.Contains("\"thinking\":{\"type\":\"disabled\"}", ModelReaderWriter.Write(navigationRaw).ToString());
    }

    [Fact]
    public async Task QaDebug_CapturesNavigationAndGeneration_MarksZeroHit()
    {
        using var harness = new Harness(debug: true);
        await harness.AgentService.ApplySettingsAsync(harness.Settings);
        Assert.True(harness.AgentService.IsAgentReady);

        var events = await SendAsync(harness.AgentService, "零点校准");

        Assert.Contains(events, e => e.Kind == AgentStreamEventKind.QaSources);
        var traceId = harness.AgentService.LastDebugTraceId;
        Assert.False(string.IsNullOrWhiteSpace(traceId));
        var trace = harness.DebugStore.TryGet(traceId);
        Assert.NotNull(trace);
        Assert.Equal(AgentDebugMode.KnowledgeQa, trace!.Mode);
        Assert.Equal(AgentDebugTraceStatus.Completed, trace.Status);
        Assert.Equal("零点校准", trace.Input);
        Assert.Contains("根据资料 [1]", trace.FinalOutput ?? string.Empty);
        Assert.Equal(AgentDebugMode.KnowledgeQa, trace.Config.Mode);
        Assert.True(trace.Config.KnowledgeQaEnabled);

        var navigationCalls = trace.ModelCalls.Where(c => !c.Streaming).ToList();
        var generationCalls = trace.ModelCalls.Where(c => c.Streaming).ToList();
        Assert.Equal(2, navigationCalls.Count);
        Assert.Single(generationCalls);
        Assert.All(navigationCalls, call =>
        {
            Assert.Contains(call.Messages, message =>
                (message.Text ?? string.Empty).Contains("候选节点", StringComparison.Ordinal));
            Assert.NotEmpty(call.ResponseText);
        });
        Assert.Contains("drillDown", navigationCalls.Last().ResponseText);

        var generation = generationCalls[0];
        var generationText = string.Join("\n", generation.Messages.Select(message => message.Text ?? string.Empty));
        Assert.Contains("[资料 1]", generationText);
        Assert.Contains(SecretEvidence, generationText);
        Assert.True(generation.Options.Tools.Count == 0);
        Assert.NotNull(generation.Options.Instructions);

        Assert.Contains(trace.Events, e => e.Kind == "AssistantText");
        var qaSources = Assert.Single(trace.Events, e => e.Kind == "QaSources");
        Assert.Contains(qaSources.SourceSummaries!, summary => summary.Contains("操作手册") && summary.Contains("零点校准"));
        Assert.DoesNotContain(trace.Events, e => e.Kind == "Error");

        // 零命中：不产生生成调用，状态 ZeroHit，无 QaSources
        var zeroEvents = await SendAsync(harness.AgentService, "无关问题");
        Assert.DoesNotContain(zeroEvents, e => e.Kind == AgentStreamEventKind.QaSources);
        var zeroTrace = harness.DebugStore.TryGet(harness.AgentService.LastDebugTraceId);
        Assert.NotNull(zeroTrace);
        Assert.Equal(AgentDebugTraceStatus.ZeroHit, zeroTrace!.Status);
        Assert.Equal(KnowledgeQaPrompts.NoEvidence, zeroTrace.FinalOutput);
        Assert.DoesNotContain(zeroTrace.ModelCalls, call => call.Streaming);
        Assert.DoesNotContain(zeroTrace.Events, e => e.Kind == "QaSources");
    }

    [Fact]
    public async Task Conversational_SecondTurn_RewritesAndReusesEvidence_WithoutStoringEvidenceInSession()
    {
        var client = new FakeChatClient
        {
            ResponseHandler = (messages, _, _) =>
            {
                var prompt = messages.LastOrDefault()?.Text ?? string.Empty;
                if (prompt.Contains("任务：根据对话和状态理解当前用户问题", StringComparison.Ordinal))
                {
                    return Task.FromResult("""
                        {"resolvedQuery":"零点校准 第二步","intent":"follow_up","needsRetrieval":false,"reusePreviousEvidence":true,"topicShift":false,"constraints":{"docIds":[]},"clarificationQuestion":null}
                        """);
                }

                if (prompt.Contains("任务：判断当前证据是否足以回答当前问题", StringComparison.Ordinal))
                {
                    return Task.FromResult("""{"sufficient":true,"missing":null,"supplementaryQueries":[],"targetDocId":null}""");
                }

                if (prompt.Contains("\"nodeId\":\"n0002\"", StringComparison.Ordinal))
                {
                    return Task.FromResult("""{"drillDown":[],"answerNodes":["n0002"],"reason":"命中零点校准"}""");
                }

                return Task.FromResult("""{"drillDown":["n0001"],"answerNodes":[],"reason":"查看目录"}""");
            },
            StreamingHandler = (messages, _, _) =>
            {
                var count = messages.Count;
                return Task.FromResult(count > 0 ? "继续执行第二步 [1]" : "根据资料 [1]，先执行零点校准。");
            },
        };

        using var harness = new Harness(defaultClient: client);
        harness.Settings.KnowledgeQa.ApplicationMode = KnowledgeQaOptions.ModeConversational;
        harness.Settings.KnowledgeQa.MaxSupplementalRetrievalRounds = 1;
        await harness.AgentService.ApplySettingsAsync(harness.Settings);
        Assert.True(harness.AgentService.IsAgentReady);

        var events1 = await SendAsync(harness.AgentService, "零点校准");
        Assert.Contains(events1, e => e.Kind == AgentStreamEventKind.QaSources);
        var state1 = harness.AgentService.CurrentQaState!;
        Assert.Equal("Answered", state1.LastOutcome);
        Assert.Single(state1.RecentEvidenceRefs);
        Assert.Equal(2, state1.RecentDialogue.Count);

        var navigationCallsBefore = client.ResponseRequests.Count(request =>
            (request.LastOrDefault()?.Text ?? string.Empty).Contains("候选节点", StringComparison.Ordinal));

        var events2 = await SendAsync(harness.AgentService, "第二步呢");
        var sourceEvent = Assert.Single(events2, e => e.Kind == AgentStreamEventKind.QaSources);
        Assert.Single(sourceEvent.Sources!);
        Assert.Equal(1, sourceEvent.Sources![0].Rank);

        var plannerRequests = client.ResponseRequests
            .Where(request => (request.LastOrDefault()?.Text ?? string.Empty)
                .Contains("任务：根据对话和状态理解当前用户问题", StringComparison.Ordinal))
            .ToList();
        var plannerPrompt = Assert.Single(plannerRequests).Last().Text ?? string.Empty;
        Assert.Contains("零点校准", plannerPrompt);
        Assert.Contains("第二步呢", plannerPrompt);
        Assert.Equal(navigationCallsBefore, client.ResponseRequests.Count(request =>
            (request.LastOrDefault()?.Text ?? string.Empty).Contains("候选节点", StringComparison.Ordinal)));

        Assert.Equal(2, client.StreamingRequests.Count);
        var secondStreaming = JoinMessageTexts(client.StreamingRequests[1]);
        Assert.Contains(SecretEvidence, secondStreaming);
        Assert.Equal(1, CountOccurrences(secondStreaming, SecretEvidence));
        Assert.Contains("只能使用本轮提供的【参考资料】", client.StreamingOptions.Last()!.Instructions ?? string.Empty);
        Assert.Contains("历史对话仅用于理解指代", client.StreamingOptions.Last()!.Instructions ?? string.Empty);

        var state2 = harness.AgentService.CurrentQaState!;
        Assert.Equal(4, state2.RecentDialogue.Count);
        Assert.Single(state2.RecentEvidenceRefs);
        var sessionJson = await harness.AgentService.ExportSessionAsync();
        Assert.NotNull(sessionJson);
        Assert.DoesNotContain(SecretEvidence, sessionJson);
    }

    [Fact]
    public async Task Conversational_ZeroHit_RecordsStateAndEntersHistoryForNextPlanner()
    {
        var client = new FakeChatClient
        {
            ResponseHandler = (messages, _, _) =>
            {
                var prompt = messages.LastOrDefault()?.Text ?? string.Empty;
                if (prompt.Contains("任务：根据对话和状态理解当前用户问题", StringComparison.Ordinal))
                {
                    return Task.FromResult("""
                        {"resolvedQuery":"零点校准","intent":"follow_up","needsRetrieval":true,"reusePreviousEvidence":false,"topicShift":false,"constraints":{"docIds":[]},"clarificationQuestion":null}
                        """);
                }

                if (prompt.Contains("任务：判断当前证据是否足以回答当前问题", StringComparison.Ordinal))
                {
                    return Task.FromResult("""{"sufficient":true,"missing":null,"supplementaryQueries":[],"targetDocId":null}""");
                }

                if (prompt.Contains("问题：无关问题", StringComparison.Ordinal))
                {
                    return Task.FromResult("""{"drillDown":[],"answerNodes":[],"reason":"无相关章节"}""");
                }

                if (prompt.Contains("\"nodeId\":\"n0002\"", StringComparison.Ordinal))
                {
                    return Task.FromResult("""{"drillDown":[],"answerNodes":["n0002"],"reason":"命中零点校准"}""");
                }

                return Task.FromResult("""{"drillDown":["n0001"],"answerNodes":[],"reason":"查看目录"}""");
            },
            StreamingHandler = (_, _, _) => Task.FromResult("根据资料 [1] 回答。"),
        };

        using var harness = new Harness(defaultClient: client);
        harness.Settings.KnowledgeQa.ApplicationMode = KnowledgeQaOptions.ModeConversational;
        harness.Settings.KnowledgeQa.MaxSupplementalRetrievalRounds = 1;
        await harness.AgentService.ApplySettingsAsync(harness.Settings);

        var zeroEvents = await SendAsync(harness.AgentService, "无关问题");
        Assert.DoesNotContain(zeroEvents, e => e.Kind == AgentStreamEventKind.QaSources);
        var refusal = Assert.Single(zeroEvents, e => e.Kind == AgentStreamEventKind.AssistantText);
        Assert.Equal(KnowledgeQaPrompts.NoEvidence, refusal.Text);
        Assert.Empty(client.StreamingRequests);

        var state = harness.AgentService.CurrentQaState!;
        Assert.Equal("NoEvidence", state.LastOutcome);
        Assert.Equal(2, state.RecentDialogue.Count);
        var sessionAfterZero = await harness.AgentService.ExportSessionAsync();
        Assert.Contains(KnowledgeQaPrompts.NoEvidence, sessionAfterZero);

        var events2 = await SendAsync(harness.AgentService, "零点校准");
        Assert.Contains(events2, e => e.Kind == AgentStreamEventKind.QaSources);
        var plannerPrompt = client.ResponseRequests
            .Select(request => request.LastOrDefault()?.Text ?? string.Empty)
            .Single(prompt => prompt.Contains("任务：根据对话和状态理解当前用户问题", StringComparison.Ordinal));
        Assert.Contains("无关问题", plannerPrompt);
        Assert.Contains(KnowledgeQaPrompts.NoEvidence, plannerPrompt);
        Assert.Equal(4, harness.AgentService.CurrentQaState!.RecentDialogue.Count);
    }

    [Fact]
    public async Task Conversational_SupplementalRetrieval_RunsWithinConfiguredBoundAndMergesSources()
    {
        var evaluationCalls = 0;
        var client = new FakeChatClient
        {
            ResponseHandler = (messages, _, _) =>
            {
                var prompt = messages.LastOrDefault()?.Text ?? string.Empty;
                if (prompt.Contains("任务：判断当前证据是否足以回答当前问题", StringComparison.Ordinal))
                {
                    evaluationCalls++;
                    return Task.FromResult("""
                        {"sufficient":false,"missing":"缺少日常维护步骤","supplementaryQueries":["日常维护"],"targetDocId":null}
                        """);
                }

                if (prompt.Contains("问题：日常维护", StringComparison.Ordinal) &&
                    prompt.Contains("\"nodeId\":\"n0003\"", StringComparison.Ordinal))
                {
                    return Task.FromResult("""{"drillDown":[],"answerNodes":["n0003"],"reason":"补充命中日常维护"}""");
                }

                if (prompt.Contains("问题：日常维护", StringComparison.Ordinal))
                {
                    return Task.FromResult("""{"drillDown":["n0001"],"answerNodes":[],"reason":"补充检索先看目录"}""");
                }

                if (prompt.Contains("\"nodeId\":\"n0002\"", StringComparison.Ordinal))
                {
                    return Task.FromResult("""{"drillDown":[],"answerNodes":["n0002"],"reason":"命中零点校准"}""");
                }

                return Task.FromResult("""{"drillDown":["n0001"],"answerNodes":[],"reason":"查看目录"}""");
            },
            StreamingHandler = (_, _, _) => Task.FromResult("根据资料 [1][2] 回答。"),
        };

        using var harness = new Harness(defaultClient: client);
        harness.Settings.KnowledgeQa.ApplicationMode = KnowledgeQaOptions.ModeConversational;
        harness.Settings.KnowledgeQa.MaxSupplementalRetrievalRounds = 1;
        await harness.AgentService.ApplySettingsAsync(harness.Settings);

        var events = await SendAsync(harness.AgentService, "零点校准");

        Assert.Equal(1, evaluationCalls);
        Assert.Contains(events, e => e.Kind == AgentStreamEventKind.Status && e.Text.Contains("正在补充检索"));
        var sourceEvent = Assert.Single(events, e => e.Kind == AgentStreamEventKind.QaSources);
        Assert.Equal(2, sourceEvent.Sources!.Count);
        Assert.Equal(1, sourceEvent.Sources[0].Rank);
        Assert.Equal(2, sourceEvent.Sources[1].Rank);
        var streaming = JoinMessageTexts(Assert.Single(client.StreamingRequests));
        Assert.Contains(SecretEvidence, streaming);
        Assert.Contains("SENTINEL-B", streaming);

        var state = harness.AgentService.CurrentQaState!;
        Assert.Equal(2, state.RecentEvidenceRefs.Count);
        Assert.Equal(2, state.RecentDialogue.Count);
    }

    [Fact]
    public async Task ToolCalling_MountsConfiguredAndKnowledgeTools_MergesSourcesAndSanitizesSession()
    {
        var client = new ToolCallingChatClient(new[] { "零点校准", "日常维护" });
        using var harness = new Harness(customClient: client);
        harness.Settings.KnowledgeQa.ApplicationMode = KnowledgeQaOptions.ModeToolCalling;
        harness.Settings.KnowledgeQa.MaxKnowledgeToolCalls = 2;
        await harness.AgentService.ApplySettingsAsync(harness.Settings);
        Assert.True(harness.AgentService.IsAgentReady);

        var events = await SendAsync(harness.AgentService, "怎么校准和日常维护？");

        Assert.Equal(3, client.StreamingRequests.Count);
        var options = client.StreamingOptions[0];
        Assert.NotNull(options);
        Assert.NotNull(options!.Tools);
        Assert.Contains(options.Tools!, tool => tool.Name == "dummy_tool");
        Assert.Contains(options.Tools!, tool => tool.Name == "knowledge_query");
        Assert.Contains("普通模式系统提示词", options.Instructions ?? string.Empty);
        Assert.Contains("knowledge_query", options.Instructions ?? string.Empty);
        Assert.Contains("知识库工具使用提示", options.Instructions ?? string.Empty);
        Assert.Contains("knowledgeqa-image://", options.Instructions ?? string.Empty);
        Assert.Contains("不要等用户明确要求", options.Instructions ?? string.Empty);

        var sourceEvents = events.Where(e => e.Kind == AgentStreamEventKind.QaSources).ToList();
        Assert.Equal(2, sourceEvents.Count);
        Assert.Single(sourceEvents[0].Sources!);
        var finalSources = sourceEvents[^1].Sources!;
        Assert.Equal(2, finalSources.Count);
        Assert.Equal(1, finalSources[0].Rank);
        Assert.Equal(2, finalSources[1].Rank);
        Assert.Contains("第一章 零点校准", finalSources[0].SectionPath);
        Assert.Contains("第二章 日常维护", finalSources[1].SectionPath);

        var answer = string.Concat(events.Where(e => e.Kind == AgentStreamEventKind.AssistantText).Select(e => e.Text));
        Assert.Contains("final answer", answer);
        Assert.Contains(events, e => e.Kind == AgentStreamEventKind.ToolCall && e.ToolName == "knowledge_query");

        var sessionJson = await harness.AgentService.ExportSessionAsync();
        Assert.NotNull(sessionJson);
        Assert.DoesNotContain(SecretEvidence, sessionJson);
        Assert.DoesNotContain("SENTINEL-B", sessionJson);
        Assert.Contains("原文已省略", sessionJson);

        // 第二次请求中模型看到的第一个知识库工具结果包含完整证据与引用编号
        var secondRequestToolResults = GetToolResultTexts(client.StreamingRequests[1]);
        Assert.Contains(secondRequestToolResults, text => text.Contains("[资料 1]", StringComparison.Ordinal));
        Assert.Contains(secondRequestToolResults, text => text.Contains(SecretEvidence, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ToolCalling_EnforcesMaxKnowledgeToolCalls_AndHandlesZeroHitAsToolResult()
    {
        var client = new ToolCallingChatClient(new[] { "无关问题", "零点校准" });
        using var harness = new Harness(customClient: client);
        harness.Settings.KnowledgeQa.ApplicationMode = KnowledgeQaOptions.ModeToolCalling;
        harness.Settings.KnowledgeQa.MaxKnowledgeToolCalls = 1;
        await harness.AgentService.ApplySettingsAsync(harness.Settings);

        var events = await SendAsync(harness.AgentService, "随便问");

        Assert.Equal(3, client.StreamingRequests.Count);
        Assert.Equal(2, client.KnowledgeQueryInvocations);
        Assert.DoesNotContain(events, e => e.Kind == AgentStreamEventKind.QaSources);
        var secondRequest = GetToolResultTexts(client.StreamingRequests[1]);
        Assert.Contains(secondRequest, text => text.Contains("未检索到相关依据", StringComparison.Ordinal));
        var thirdRequest = GetToolResultTexts(client.StreamingRequests[2]);
        Assert.Contains(thirdRequest, text => text.Contains("已达到本轮知识库查询次数上限", StringComparison.Ordinal));
        var sessionJson = await harness.AgentService.ExportSessionAsync();
        Assert.NotNull(sessionJson);
    }

    private sealed class ToolCallingChatClient : IChatClient
    {
        private readonly IReadOnlyList<string> _queries;
        private int _streamingCalls;
        private int _knowledgeQueryInvocations;

        public ToolCallingChatClient(IReadOnlyList<string> queries)
        {
            _queries = queries;
        }

        public int KnowledgeQueryInvocations => _knowledgeQueryInvocations;

        public List<List<ChatMessage>> StreamingRequests { get; } = new();

        public List<ChatOptions?> StreamingOptions { get; } = new();

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var list = messages.ToList();
            var prompt = list.LastOrDefault()?.Text ?? string.Empty;
            string response;
            if (prompt.Contains("问题：无关问题", StringComparison.Ordinal))
            {
                response = """{"drillDown":[],"answerNodes":[],"reason":"无相关章节"}""";
            }
            else if (prompt.Contains("问题：日常维护", StringComparison.Ordinal))
            {
                response = prompt.Contains("\"nodeId\":\"n0003\"", StringComparison.Ordinal)
                    ? """{"drillDown":[],"answerNodes":["n0003"],"reason":"命中日常维护"}"""
                    : """{"drillDown":["n0001"],"answerNodes":[],"reason":"查看目录"}""";
            }
            else if (prompt.Contains("\"nodeId\":\"n0002\"", StringComparison.Ordinal))
            {
                response = """{"drillDown":[],"answerNodes":["n0002"],"reason":"命中零点校准"}""";
            }
            else
            {
                response = """{"drillDown":["n0001"],"answerNodes":[],"reason":"查看目录"}""";
            }

            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, response)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            var list = messages.ToList();
            StreamingRequests.Add(list);
            StreamingOptions.Add(options);
            var call = Interlocked.Increment(ref _streamingCalls);
            if (call <= _queries.Count)
            {
                Interlocked.Increment(ref _knowledgeQueryInvocations);
                var functionCall = new FunctionCallContent(
                    $"call-{call}",
                    "knowledge_query",
                    new Dictionary<string, object> { ["query"] = _queries[call - 1] });
                yield return new ChatResponseUpdate(ChatRole.Assistant, new List<AIContent> { functionCall });
                yield break;
            }

            yield return new ChatResponseUpdate(ChatRole.Assistant, "final answer [1]");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
