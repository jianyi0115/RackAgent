using System.ClientModel.Primitives;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Highlighting.Xshd;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using RackAgent.Controls;
using RackAgent.Diagnostics;
using RackAgent.KnowledgeQa;
using RackAgent.Models;
using RackAgent.Services;
using RackAgent.ViewModels;
using RackAgent.Views;
using Xunit;

namespace RackAgent.Tests;

public sealed class AgentDebugTests : IDisposable
{
    private readonly string _dataDir = TestPaths.CreateTempDirectory("debug");

    public AgentDebugTests()
    {
        Environment.SetEnvironmentVariable("RackAGENT_DATA_DIR", _dataDir);
        Environment.SetEnvironmentVariable("RACKAGENT_DEBUG", null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("RACKAGENT_DATA_DIR", null);
        Environment.SetEnvironmentVariable("RACKAGENT_DEBUG", null);
        TestPaths.TryDelete(_dataDir);
    }

    private static IConfiguration BuildConfiguration(string maxTraces = "7", string captureReasoning = "false") =>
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
                ["RackAgent:Temperature"] = "0.5",
                ["RackAgent:MaxOutputTokens"] = "512",
                ["RackAgent:Debug:Enabled"] = "false",
                ["RackAgent:Debug:MaxTracesInMemory"] = maxTraces,
                ["RackAgent:Debug:MaxCapturedTextChars"] = "5000",
                ["RackAgent:Debug:CaptureReasoning"] = captureReasoning,
            })
            .Build();

    [Fact]
    public void DebugOptions_ValidateClone_AndLegacySettingsInheritDefaults()
    {
        Assert.Null(new AgentDebugOptions().Validate());
        Assert.NotNull(new AgentDebugOptions { MaxTracesInMemory = 0 }.Validate());
        Assert.NotNull(new AgentDebugOptions { MaxTracesInMemory = 101 }.Validate());
        Assert.NotNull(new AgentDebugOptions { MaxCapturedTextChars = 999 }.Validate());

        var original = new AppSettings { Debug = new AgentDebugOptions { Enabled = true, MaxTracesInMemory = 9 } };
        var clone = original.Clone();
        clone.Debug.Enabled = false;
        clone.Debug.MaxTracesInMemory = 3;
        Assert.True(original.Debug.Enabled);
        Assert.Equal(9, original.Debug.MaxTracesInMemory);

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

        var loaded = store.Load();
        Assert.False(loaded.Debug.Enabled);
        Assert.Equal(7, loaded.Debug.MaxTracesInMemory);
        Assert.Equal(5000, loaded.Debug.MaxCapturedTextChars);
        Assert.False(loaded.Debug.CaptureReasoning);

        // 越界值读取时容错收敛
        loaded.Debug.MaxTracesInMemory = 500;
        loaded.Debug.MaxCapturedTextChars = 10;
        store.Save(loaded);
        var normalized = store.Load();
        Assert.Equal(100, normalized.Debug.MaxTracesInMemory);
        Assert.True(normalized.Debug.MaxCapturedTextChars >= 1000);
    }

    [Fact]
    public async Task SettingsViewModel_PreservesDebug_AndBlocksInvalidSave()
    {
        var store = new SettingsStore(BuildConfiguration(), new FakeCredentialStore());
        var initial = store.Load();
        initial.Debug.Enabled = true;
        initial.Debug.MaxTracesInMemory = 11;
        initial.Debug.MaxCapturedTextChars = 4096;
        initial.Debug.CaptureReasoning = false;
        store.Save(initial);

        var agentService = new FakeAgentService();
        var viewModel = new SettingsViewModel(
            store,
            new FakeCredentialStore(),
            new FakeToolSetRegistry(),
            agentService,
            new FakeModelCatalogService());
        viewModel.Load();
        Assert.True(viewModel.DebugEnabled);
        Assert.Equal(11, viewModel.MaxTracesInMemory);
        Assert.Equal(4096, viewModel.MaxCapturedTextChars);

        viewModel.SystemPrompt = "changed";
        bool? closed = null;
        viewModel.RequestClose += result => closed = result;
        await viewModel.SaveCommand.ExecuteAsync(null);
        Assert.True(closed);
        var saved = store.Load();
        Assert.True(saved.Debug.Enabled);
        Assert.Equal(11, saved.Debug.MaxTracesInMemory);
        Assert.Equal(4096, saved.Debug.MaxCapturedTextChars);
        Assert.False(saved.Debug.CaptureReasoning);

        var before = File.ReadAllText(store.SettingsFilePath);
        viewModel.MaxTracesInMemory = 0;
        viewModel.SystemPrompt = "should not save";
        agentService.ApplyCount = 0;
        closed = null;
        await viewModel.SaveCommand.ExecuteAsync(null);
        Assert.Null(closed);
        Assert.Contains("1 到 100", viewModel.StatusMessage);
        Assert.Equal(before, File.ReadAllText(store.SettingsFilePath));
        Assert.Equal(0, agentService.ApplyCount);
    }

    [Fact]
    public async Task NormalMode_DebugDisabled_CreatesNoTrace()
    {
        using var harness = new NormalHarness(debug: false);
        await harness.Service.ApplySettingsAsync(harness.Settings);
        await SendAsync(harness.Service, "hello");
        Assert.Equal(0, harness.Store.List().Count);
        Assert.Null(harness.Service.LastDebugTraceId);
    }

    [Fact]
    public async Task NormalMode_TextResponse_CapturesConfigMessagesOptionsAndOutput()
    {
        using var harness = new NormalHarness(debug: true);
        await harness.Service.ApplySettingsAsync(harness.Settings);
        var events = await SendAsync(harness.Service, "hello");

        Assert.Contains(events, e => e.Kind == AgentStreamEventKind.AssistantText);
        var traceId = harness.Service.LastDebugTraceId;
        Assert.False(string.IsNullOrWhiteSpace(traceId));
        var trace = harness.Store.TryGet(traceId);
        Assert.NotNull(trace);
        Assert.Equal(AgentDebugMode.Normal, trace!.Mode);
        Assert.Equal(AgentDebugTraceStatus.Completed, trace.Status);
        Assert.Equal("hello", trace.Input);
        Assert.Equal("answer", trace.FinalOutput);
        Assert.Null(trace.Error);
        Assert.Equal("普通模式系统提示词", trace.Config.SystemPrompt);
        Assert.Equal(0.5f, trace.Config.RequestedTemperature);
        Assert.Equal(0.5f, trace.Config.EffectiveTemperature);
        Assert.Equal(512, trace.Config.RequestedMaxOutputTokens);
        Assert.Equal(512, trace.Config.EffectiveMaxOutputTokens);
        Assert.Contains(trace.Config.ConfiguredToolSets, set => set.Id == "test.set" && set.ToolNames.Contains("dummy_tool"));
        Assert.Equal("P · m", trace.Config.ModelDisplay);

        var call = Assert.Single(trace.ModelCalls);
        Assert.True(call.Streaming);
        Assert.Equal(1, call.Index);
        Assert.Equal("answer", call.ResponseText);
        Assert.False(call.Cancelled);
        Assert.Null(call.Error);
        var userMessage = Assert.Single(call.Messages, message => message.Role == "user" && message.Text == "hello");
        Assert.Empty(userMessage.NonTextContents);
        Assert.False(userMessage.HasNonTextContents);
        Assert.Contains("普通模式系统提示词", call.Options.Instructions ?? string.Empty);
        Assert.Contains(call.Options.Tools, tool => tool.Name == "dummy_tool");
        Assert.Equal(0.5f, call.Options.Temperature);
        Assert.Equal(512, call.Options.MaxOutputTokens);
        Assert.Contains(trace.Events, e => e.Kind == "AssistantText" && e.Text == "answer");

        // 快照 JSON camelCase 且可重新反序列化
        var json = harness.Store.ExportJson(trace);
        using var document = JsonDocument.Parse(json);
        Assert.True(document.RootElement.TryGetProperty("traceId", out _));
        Assert.True(document.RootElement.TryGetProperty("modelCalls", out _));
        var roundtrip = JsonSerializer.Deserialize<AgentDebugTrace>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.NotNull(roundtrip);
        Assert.Equal(trace.TraceId, roundtrip!.TraceId);
    }

    [Fact]
    public async Task NormalMode_ToolCallLoop_CapturesFunctionCallResultEventsAndFollowUpMessages()
    {
        using var harness = new NormalHarness(debug: true, client: new FunctionThenTextClient());
        await harness.Service.ApplySettingsAsync(harness.Settings);
        await SendAsync(harness.Service, "call tool please");

        var trace = harness.Store.TryGet(harness.Service.LastDebugTraceId);
        Assert.NotNull(trace);
        Assert.Equal(AgentDebugTraceStatus.Completed, trace!.Status);
        Assert.True(trace.ModelCalls.Count >= 2);
        var first = trace.ModelCalls[0];
        var functionCall = Assert.Single(first.ResponseContents, c => c.Type == "functionCall");
        Assert.Equal("dummy_tool", functionCall.Name);
        Assert.Equal("call-1", functionCall.CallId);
        Assert.Contains("abc", functionCall.ArgumentsJson ?? string.Empty);

        Assert.Contains(trace.Events, e => e.Kind == "ToolCall" && e.ToolName == "dummy_tool");
        Assert.Contains(trace.Events, e => e.Kind == "ToolResult" && e.Text.Contains("tool:abc"));

        var later = trace.ModelCalls[^1];
        Assert.Contains(later.Messages, message =>
            message.NonTextContents.Any(c => c.Type == "functionResult" && c.ResultText != null && c.ResultText.Contains("tool:abc")));
        Assert.Contains("final answer", trace.FinalOutput ?? string.Empty);
        var assistantEvent = Assert.Single(trace.Events, e => e.Kind == "AssistantText");
        Assert.Equal("final answer", assistantEvent.Text);
    }

    [Fact]
    public void Recorder_MergesConsecutiveAssistantText_ButKeepsToolEventsAndLaterTextSeparate()
    {
        var store = new AgentDebugStore();
        var recorder = store.BeginTraceRecorder(
            "question",
            AgentDebugMode.Normal,
            new AgentConfigSnapshot(),
            new AgentDebugOptions());
        recorder.AddEvent(new AgentEventTrace { Kind = "AssistantText", Text = "是" });
        recorder.AddEvent(new AgentEventTrace { Kind = "AssistantText", Text = "《" });
        recorder.AddEvent(new AgentEventTrace { Kind = "AssistantText", Text = "Install" });
        recorder.AddEvent(new AgentEventTrace { Kind = "ToolCall", Text = string.Empty, ToolName = "dummy_tool" });
        recorder.AddEvent(new AgentEventTrace { Kind = "ToolResult", Text = "tool:abc" });
        recorder.AddEvent(new AgentEventTrace { Kind = "AssistantText", Text = "后续" });
        recorder.AddEvent(new AgentEventTrace { Kind = "AssistantText", Text = "回答" });
        recorder.Finish(AgentDebugTraceStatus.Completed, recorder.CurrentAssistantText, null);

        var trace = store.TryGet(recorder.TraceId);
        Assert.NotNull(trace);
        Assert.Equal(
            new[] { "AssistantText", "ToolCall", "ToolResult", "AssistantText" },
            trace!.Events.Select(e => e.Kind).ToArray());
        Assert.Equal("是《Install", trace.Events[0].Text);
        Assert.Equal("dummy_tool", trace.Events[1].ToolName);
        Assert.Equal("后续回答", trace.Events[3].Text);
        Assert.Equal("是《Install后续回答", trace.FinalOutput);
    }

    [Fact]
    public async Task NormalMode_ModelError_CapturesErrorStatusModelCallAndEvent()
    {
        var client = new FakeChatClient
        {
            StreamingHandler = (_, _, _) => throw new InvalidOperationException("boom"),
        };
        using var harness = new NormalHarness(debug: true, client: client);
        await harness.Service.ApplySettingsAsync(harness.Settings);
        var events = await SendAsync(harness.Service, "fail");

        Assert.Contains(events, e => e.Kind == AgentStreamEventKind.Error && e.Text.Contains("boom"));
        var trace = harness.Store.TryGet(harness.Service.LastDebugTraceId);
        Assert.NotNull(trace);
        Assert.Equal(AgentDebugTraceStatus.Error, trace!.Status);
        Assert.Contains("boom", trace.Error ?? string.Empty);
        Assert.Contains(trace.Events, e => e.Kind == "Error");
        Assert.NotEmpty(trace.ModelCalls);
        Assert.Contains("boom", trace.ModelCalls[0].Error ?? string.Empty);
    }

    [Fact]
    public async Task RecordingChatClient_CancelAndDataContent_NoBinaryOrCancelledFlag()
    {
        var store = new AgentDebugStore();
        var recorder = store.BeginTraceRecorder(
            "input",
            AgentDebugMode.Normal,
            new AgentConfigSnapshot(),
            new AgentDebugOptions { MaxCapturedTextChars = 1000 });
        AgentDebugContext.Current = recorder;
        try
        {
            var client = new RecordingChatClient(new CancelAfterPartialClient());
            var messages = new List<ChatMessage> { new(ChatRole.User, "hi") };
            var received = new List<string>();
            var cancelled = false;
            try
            {
                await foreach (var update in client.GetStreamingResponseAsync(messages))
                {
                    received.Add(update.Text ?? string.Empty);
                }
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }

            Assert.True(cancelled);
            Assert.Equal(new[] { "partial" }, received);
            recorder.Finish(AgentDebugTraceStatus.Cancelled, recorder.CurrentAssistantText, "cancelled");
            var trace = store.TryGet(recorder.TraceId);
            Assert.NotNull(trace);
            var call = Assert.Single(trace!.ModelCalls);
            Assert.True(call.Cancelled);
            Assert.Equal("partial", call.ResponseText);
        }
        finally
        {
            AgentDebugContext.Current = null;
        }

        var dataStore = new AgentDebugStore();
        var dataRecorder = dataStore.BeginTraceRecorder(
            "input",
            AgentDebugMode.Normal,
            new AgentConfigSnapshot(),
            new AgentDebugOptions());
        AgentDebugContext.Current = dataRecorder;
        try
        {
            var client = new RecordingChatClient(new DataContentClient());
            var response = await client.GetResponseAsync(new[] { new ChatMessage(ChatRole.User, "img") });
            Assert.NotNull(response);
            dataRecorder.Finish(AgentDebugTraceStatus.Completed, response.Text, null);
            var trace = dataStore.TryGet(dataRecorder.TraceId);
            Assert.NotNull(trace);
            var data = Assert.Single(trace!.ModelCalls[0].ResponseContents, c => c.Type == "data");
            Assert.Equal("image/png", data.MediaType);
            Assert.Equal("SECRETBYTES".Length, data.DataLength);
            var json = dataStore.ExportJson(trace);
            Assert.DoesNotContain("U0VDUkVU", json); // 不记录原始字节 base64
        }
        finally
        {
            AgentDebugContext.Current = null;
        }
    }

    [Fact]
    public void Store_CapacityAndTruncation()
    {
        var store = new AgentDebugStore { MaximumTraces = 2 };
        var options = new AgentDebugOptions { MaxCapturedTextChars = 1000 };
        var first = store.BeginTrace(new string('a', 1500), AgentDebugMode.Normal, new AgentConfigSnapshot(), options);
        store.Complete(first);
        Assert.Equal(AgentDebugTraceStatus.Completed, first.Status);
        var second = store.BeginTrace("second", AgentDebugMode.Normal, new AgentConfigSnapshot(), options);
        store.Complete(second);
        var third = store.BeginTrace("third", AgentDebugMode.Normal, new AgentConfigSnapshot(), options);
        store.Complete(third);

        var list = store.List();
        Assert.Equal(2, list.Count);
        Assert.Equal(third.TraceId, list[0].TraceId);
        Assert.Equal(second.TraceId, list[1].TraceId);
        Assert.Null(store.TryGet(first.TraceId));

        var truncated = store.TryGet(second.TraceId);
        Assert.NotNull(truncated);
        Assert.NotNull(store.TryGet(third.TraceId));
        Assert.True(first.Truncated);
        Assert.Equal(1000, first.Input.Length);
        store.Clear();
        Assert.Empty(store.List());
    }

    [Fact]
    public void DebugWindow_ConstructsOnSta_WithAndWithoutTraces()
    {
        RunOnSta(() =>
        {
            var store = new AgentDebugStore();
            var viewModel = new AgentDebugViewModel(store);
            viewModel.Load();
            var emptyWindow = new AgentDebugWindow { DataContext = viewModel };
            Assert.NotNull(emptyWindow.Content);
            Assert.Empty(viewModel.Traces);
            Assert.False(viewModel.HasSelection);

            var recorder = store.BeginTraceRecorder(
                "question",
                AgentDebugMode.Normal,
                new AgentConfigSnapshot { SystemPrompt = "sys", ModelDisplay = "P · m" },
                new AgentDebugOptions());
            recorder.Finish(AgentDebugTraceStatus.Completed, "answer", null);

            viewModel.Load();
            Assert.Single(viewModel.Traces);
            Assert.True(viewModel.HasSelection);
            Assert.Equal("answer", viewModel.SelectedTraceDetail!.FinalOutput);
            Assert.Contains("\"traceId\"", viewModel.SelectedTraceJson);
            viewModel.RefreshCommand.Execute(null);
            viewModel.CopyCurrentCommand.Execute(null);

            var window = new AgentDebugWindow { DataContext = viewModel };
            Assert.NotNull(window.Content);
        });
    }

    [Fact]
    public void JsonViewer_FoldingStrategyAndEmbeddedHighlightingAreValid()
    {
        var document = new TextDocument("""
            {
              "text": "{not a fold}",
              "child": {
                "x": 1
              },
              "array": [
                1,
                2
              ]
            }
            """);
        var strategy = new JsonFoldingStrategy();
        var foldings = strategy.CreateNewFoldings(document, out var firstErrorOffset).ToList();
        Assert.Equal(-1, firstErrorOffset);
        Assert.Equal(3, foldings.Count);

        // 全部折叠：根对象保留展开；子对象折叠；数组本身不折叠。
        var collapseFoldings = strategy.CreateCollapseFoldings(document);
        Assert.Single(collapseFoldings);
        Assert.Equal('{', document.GetCharAt(collapseFoldings[0].StartOffset));
        Assert.NotEqual(0, collapseFoldings[0].StartOffset);

        // 根数组：折叠每个数组元素对象，不折叠根数组。
        var rootArray = new TextDocument("""
            [
              {
                "a": 1
              },
              {
                "b": 2
              }
            ]
            """);
        var arrayCollapse = strategy.CreateCollapseFoldings(rootArray);
        Assert.Equal(2, arrayCollapse.Count);
        Assert.All(arrayCollapse, f => Assert.Equal('{', rootArray.GetCharAt(f.StartOffset)));

        // AvalonEdit 6.3.1 的 IsFolded setter 可经反射调用（internal）。
        var isFoldedSetter = typeof(ICSharpCode.AvalonEdit.Folding.FoldingSection)
            .GetProperty("IsFolded", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
            ?.GetSetMethod(nonPublic: true);
        Assert.NotNull(isFoldedSetter);

        using var stream = typeof(JsonViewer).Assembly
            .GetManifestResourceStream("RackAgent.Resources.Json.xshd");
        Assert.NotNull(stream);
        using var reader = System.Xml.XmlReader.Create(stream!);
        var definition = HighlightingLoader.Load(reader, HighlightingManager.Instance);
        Assert.NotNull(definition);
        Assert.Equal("Json", definition.Name);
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

    private static void RunOnSta(Action action)
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (captured is not null)
        {
            ExceptionDispatchInfo.Capture(captured).Throw();
        }
    }

    private sealed class NormalHarness : IDisposable
    {
        private readonly string _root = TestPaths.CreateTempDirectory("normaldebug");
        private readonly string? _previousDataDir;

        public NormalHarness(bool debug, IChatClient? client = null)
        {
            _previousDataDir = Environment.GetEnvironmentVariable("RackAGENT_DATA_DIR");
            Environment.SetEnvironmentVariable("RackAGENT_DATA_DIR", _root);
            Client = client ?? new FakeChatClient((_, _, _) => Task.FromResult("answer"));
            var factory = new SingleClientFactory(Client);
            var engine = new KnowledgeQaEngine();
            var runtimeFactory = new KnowledgeQaRuntimeFactory(engine, NullLoggerFactory.Instance);
            Registry = new DebugToolRegistry();
            var agentFactory = new AgentFactory(
                new IChatClientFactory[] { factory },
                Registry,
                new DebugConfirmation(),
                runtimeFactory,
                NullLoggerFactory.Instance,
                NullLogger<AgentFactory>.Instance);
            Store = new AgentDebugStore();
            Service = new AgentService(agentFactory, NullLogger<AgentService>.Instance, Store, Registry);
            Settings = new AppSettings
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
                SystemPrompt = "普通模式系统提示词",
                Temperature = 0.5f,
                MaxOutputTokens = 512,
                Debug = new AgentDebugOptions { Enabled = debug },
                KnowledgeQa = new KnowledgeQaOptions { Enabled = false },
            };
        }

        public IChatClient Client { get; }

        public DebugToolRegistry Registry { get; }

        public AgentDebugStore Store { get; }

        public AgentService Service { get; }

        public AppSettings Settings { get; }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("RackAGENT_DATA_DIR", _previousDataDir);
            TestPaths.TryDelete(_root);
        }
    }

    private sealed class SingleClientFactory(IChatClient client) : IChatClientFactory
    {
        public ProviderKind Kind => ProviderKind.OpenAICompatible;

        public Task<IChatClient> CreateAsync(
            ModelProviderConfig provider,
            ModelConfig model,
            CancellationToken cancellationToken = default) => Task.FromResult(client);
    }

    private sealed class DebugToolRegistry : IToolSetRegistry
    {
        private static readonly AIFunction Function =
            AIFunctionFactory.Create((Func<string, string>)(input => "tool:" + input), "dummy_tool", "测试工具");

        private readonly ToolSetDescriptor _descriptor = new()
        {
            Id = "test.set",
            AssemblyName = "test",
            DisplayName = "测试工具集",
            Enabled = true,
            RequireConfirmation = false,
            Status = ToolSetStatus.Loaded,
            Tools = new[] { new ToolInfo("dummy_tool", "测试工具") },
            Functions = new[] { Function },
        };

        public IReadOnlyList<ToolSetDescriptor> ToolSets => new[] { _descriptor };

        public event EventHandler? Changed { add { } remove { } }

        public void Load(IEnumerable<ToolSetDescriptor> sets) { }

        public void SetEnabled(string id, bool enabled) { }

        public void SetRequireConfirmation(string id, bool requireConfirmation) { }

        public IReadOnlyList<AIFunction> GetEnabledTools() => new[] { Function };
    }

    private sealed class DebugConfirmation : IToolConfirmationService
    {
        public Task<bool> ConfirmAsync(string toolName, string argumentsSummary, CancellationToken cancellationToken) =>
            Task.FromResult(true);
    }

    private sealed class FunctionThenTextClient : IChatClient
    {
        private int _streamingCalls;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "answer")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            var call = Interlocked.Increment(ref _streamingCalls);
            if (call == 1)
            {
                var functionCall = new FunctionCallContent(
                    "call-1",
                    "dummy_tool",
                    new Dictionary<string, object> { ["input"] = "abc" });
                yield return new ChatResponseUpdate(ChatRole.Assistant, new List<AIContent> { functionCall });
            }
            else
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, "final ");
                yield return new ChatResponseUpdate(ChatRole.Assistant, "answer");
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    private sealed class CancelAfterPartialClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "partial");
            throw new OperationCanceledException("cancelled");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    private sealed class DataContentClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var bytes = "SECRETBYTES"u8.ToArray();
            var message = new ChatMessage(ChatRole.Assistant, new List<AIContent>
            {
                new TextContent("ok"),
                new DataContent(bytes, "image/png"),
            });
            return Task.FromResult(new ChatResponse(message));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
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
        public IReadOnlyList<AIFunction> GetEnabledTools() => Array.Empty<AIFunction>();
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

        public Task ApplySettingsAsync(AppSettings settings, CancellationToken cancellationToken = default)
        {
            ApplyCount++;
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
