using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows.Controls;
using System.Windows.Documents;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using RackAgent.KnowledgeQa;
using RackAgent.Models;
using RackAgent.Rendering;
using RackAgent.Services;
using RackAgent.ViewModels;
using RackAgent.Views;
using Xunit;

namespace RackAgent.Tests;

public sealed class KnowledgeQaPersistenceAndUiTests : IDisposable
{
    private const string KnowledgeEnv = "RackAGENT_KNOWLEDGE_DIR";
    private const string DataEnv = "RackAGENT_DATA_DIR";
    private readonly string _root = TestPaths.CreateTempDirectory("ui");
    private readonly string _dataDir;
    private readonly string _knowledgeDir;

    public KnowledgeQaPersistenceAndUiTests()
    {
        _dataDir = Path.Combine(_root, "data");
        _knowledgeDir = Path.Combine(_root, "knowledge");
        Directory.CreateDirectory(_dataDir);
        Directory.CreateDirectory(_knowledgeDir);
        Environment.SetEnvironmentVariable(DataEnv, _dataDir);
        Environment.SetEnvironmentVariable(KnowledgeEnv, _knowledgeDir);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(DataEnv, null);
        Environment.SetEnvironmentVariable(KnowledgeEnv, null);
        TestPaths.TryDelete(_root);
    }

    private sealed class InlineSyncContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => d(state);

        public override void Send(SendOrPostCallback d, object? state) => d(state);
    }

    private static void RunWithInlineSyncContext(Func<Task> action)
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new InlineSyncContext());
        try
        {
            action().GetAwaiter().GetResult();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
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

    private sealed class FakeUiStateStore : IUiStateStore
    {
        public bool IsSidebarCollapsed { get; set; }
    }

    private sealed class FakeDialogService : IDialogService
    {
        public Queue<bool> ConfirmResults { get; } = new();
        public int ShowKnowledgeLibraryCalls { get; private set; }
        public bool LastConfirmResult { get; set; } = true;

        public Task<bool> ShowSettingsAsync() => Task.FromResult(true);

        public Task ShowKnowledgeLibraryAsync()
        {
            ShowKnowledgeLibraryCalls++;
            return Task.CompletedTask;
        }

        public Task ShowAgentDebugAsync(string? traceId = null) => Task.CompletedTask;

        public Task<bool> ConfirmToolCallAsync(string toolName, string argumentsSummary) => Task.FromResult(true);

        public void ShowError(string title, string message)
        {
        }

        public Task<string?> PromptAsync(string title, string message, string? initialValue = null) =>
            Task.FromResult<string?>(initialValue);

        public Task<bool> ConfirmAsync(string title, string message) =>
            Task.FromResult(ConfirmResults.Count > 0 ? ConfirmResults.Dequeue() : LastConfirmResult);
    }

    private sealed class FakeEmptyToolRegistry : IToolSetRegistry
    {
        public IReadOnlyList<ToolSetDescriptor> ToolSets => Array.Empty<ToolSetDescriptor>();
        public event EventHandler? Changed { add { } remove { } }
        public void Load(IEnumerable<ToolSetDescriptor> descriptors) { }
        public void SetEnabled(string id, bool enabled) { }
        public void SetRequireConfirmation(string id, bool requireConfirmation) { }
        public IReadOnlyList<AIFunction> GetEnabledTools() => Array.Empty<AIFunction>();
    }

    private sealed class FakeMainAgentService : IAgentService
    {
        public Func<string, IProgress<AgentStreamEvent>, CancellationToken, Task>? SendHandler { get; set; }

        public bool IsRunning { get; private set; }
        public bool IsAgentReady => true;
        public bool IsKnowledgeQaEnabled { get; set; } = true;
        public bool IsDebugEnabled { get; set; }
        public string? LastDebugTraceId { get; set; }
        public string? LastError => null;
        public string? CurrentModel => "P / m";
        public string? CurrentProviderId => "p";
        public string? CurrentModelId => "m";
        public event EventHandler? Changed { add { } remove { } }

        public Task ApplySettingsAsync(AppSettings settings, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ResetSessionAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<string?> ExportSessionAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>("{\"stateBag\":{}}");
        public Task RestoreSessionAsync(string? sessionJson, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SwitchConversationAsync(string? sessionJson, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async Task SendAsync(string input, IProgress<AgentStreamEvent> progress, CancellationToken cancellationToken)
        {
            IsRunning = true;
            try
            {
                if (SendHandler is not null)
                {
                    await SendHandler(input, progress, cancellationToken);
                }
            }
            finally
            {
                IsRunning = false;
            }
        }
    }

    private static MainViewModel CreateMainViewModel(IAgentService agentService, IConversationStore store, IDialogService dialog) =>
        new(
            agentService,
            new FakeEmptyToolRegistry(),
            dialog,
            store,
            new FakeUiStateStore(),
            NullLogger<MainViewModel>.Instance);

    [Fact]
    public void MainViewModel_PersistsQaSources_AndRestoresThem_OldSessionWithoutSourcesStillLoads()
    {
        RunWithInlineSyncContext(async () =>
        {
            var store = new ConversationStore();
            var dialog = new FakeDialogService();
            var agent = new FakeMainAgentService
            {
                SendHandler = (input, progress, _) =>
                {
                    progress.Report(new AgentStreamEvent(AgentStreamEventKind.Status, "正在检索知识库…"));
                    progress.Report(new AgentStreamEvent(AgentStreamEventKind.AssistantText, "根据资料 [1]，零点校准步骤。"));
                    progress.Report(new AgentStreamEvent(
                        AgentStreamEventKind.QaSources,
                        string.Empty,
                        null,
                        new[]
                        {
                            new KnowledgeQaSource
                            {
                                Rank = 1,
                                DocId = "doc1",
                                NodeId = "n0002",
                                DocTitle = "操作手册",
                                DocVersion = "1.0",
                                ModuleName = "校准模块",
                                SectionPath = "第一章 > 1.1 零点校准",
                                LocatorKind = "page",
                                LocatorStart = 18,
                                LocatorEnd = 20,
                                SourceFile = "library/sources/doc1/manual.pdf",
                                Images =
                                {
                                    new KnowledgeQaSourceImage
                                    {
                                        ImageId = "img_doc1_001",
                                        Path = "images/doc1/page_018/img_001.png",
                                        Caption = "零点校准界面",
                                        PageNo = 18,
                                    },
                                },
                            },
                        }));
                    return Task.CompletedTask;
                },
            };

            var viewModel = CreateMainViewModel(agent, store, dialog);
            await viewModel.InitializeAsync();
            Assert.True(viewModel.IsKnowledgeQaVisible);
            Assert.Contains("知识库问答", viewModel.KnowledgeQaBadgeText);

            viewModel.InputText = "零点校准";
            await viewModel.SendCommand.ExecuteAsync(null);

            Assert.Contains(viewModel.Messages, m => m.Kind == ChatMessageKind.User && m.Text == "零点校准");
            var assistant = viewModel.Messages.Single(m => m.Kind == ChatMessageKind.Assistant);
            var source = Assert.Single(assistant.Sources);
            Assert.Equal(1, source.Rank);
            Assert.Equal("操作手册", source.DocTitle);
            Assert.Equal("第 18–20 页", source.LocatorText);

            // 会话落盘：正文 JSON 只有结构化 Sources，不含父块全文
            var saved = store.Load(viewModel.CurrentConversationId!)!;
            var persistedAssistant = saved.Messages.Single(m => m.Role == "assistant");
            var persistedSource = Assert.Single(persistedAssistant.Sources!);
            Assert.Equal("doc1", persistedSource.DocId);
            Assert.Equal("n0002", persistedSource.NodeId);
            Assert.Equal("第一章 > 1.1 零点校准", persistedSource.SectionPath);
            var persistedImage = Assert.Single(persistedSource.Images);
            Assert.Equal("img_doc1_001", persistedImage.ImageId);
            Assert.Equal("images/doc1/page_018/img_001.png", persistedImage.Path);
            Assert.Equal("零点校准界面", persistedImage.Caption);
            Assert.Equal(18, persistedImage.PageNo);
            Assert.Equal("library/sources/doc1/manual.pdf", persistedSource.SourceFile);
            Assert.Equal(2, saved.Version);
            var conversationJson = File.ReadAllText(Path.Combine(_dataDir, "conversations", viewModel.CurrentConversationId! + ".json"));
            Assert.Contains("\"sources\"", conversationJson);

            // 重新打开会话（新 MainViewModel）来源恢复
            var reopened = CreateMainViewModel(agent, store, dialog);
            await reopened.InitializeAsync();
            var restoredAssistant = reopened.Messages.Single(m => m.Kind == ChatMessageKind.Assistant);
            var restoredSource = Assert.Single(restoredAssistant.Sources);
            Assert.Equal("doc1", restoredSource.DocId);
            Assert.Equal("校准模块", restoredSource.ModuleName);
            Assert.Equal("page", restoredSource.LocatorKind);
            Assert.Equal("img_doc1_001", Assert.Single(restoredSource.Images).ImageId);
            Assert.Equal("library/sources/doc1/manual.pdf", restoredSource.SourceFile);

            // 旧会话（无 Sources、Version=1）照常加载，没有来源区域
            var legacy = store.Create("旧会话");
            legacy.Version = 1;
            legacy.Messages.Add(new PersistedMessage { Role = "user", Text = "旧问题" });
            legacy.Messages.Add(new PersistedMessage { Role = "assistant", Text = "旧回答" });
            Assert.True(store.Save(legacy));
            store.SetActive(legacy.Id);

            var legacyViewModel = CreateMainViewModel(agent, store, dialog);
            await legacyViewModel.InitializeAsync();
            Assert.Equal(2, legacyViewModel.Messages.Count);
            Assert.All(legacyViewModel.Messages, message => Assert.Empty(message.Sources));
            Assert.Contains(legacyViewModel.Messages, message => message.Text == "旧回答");
        });
    }

    [Fact]
    public void MainViewModel_ToolEventsWithEarlySources_StayBeforeAssistantAnswer()
    {
        RunWithInlineSyncContext(async () =>
        {
            var store = new ConversationStore();
            var dialog = new FakeDialogService();
            var agent = new FakeMainAgentService
            {
                SendHandler = (input, progress, _) =>
                {
                    progress.Report(new AgentStreamEvent(AgentStreamEventKind.ToolCall, string.Empty, "knowledge_query"));
                    progress.Report(new AgentStreamEvent(
                        AgentStreamEventKind.QaSources,
                        string.Empty,
                        null,
                        new[]
                        {
                            new KnowledgeQaSource
                            {
                                Rank = 1,
                                DocId = "doc1",
                                NodeId = "n0002",
                                DocTitle = "操作手册",
                                SectionPath = "第一章 零点校准",
                                LocatorKind = "page",
                                LocatorStart = 1,
                                LocatorEnd = 1,
                            },
                        }));
                    progress.Report(new AgentStreamEvent(AgentStreamEventKind.ToolResult, "工具结果内容"));
                    progress.Report(new AgentStreamEvent(AgentStreamEventKind.AssistantText, "最终回答 [1]"));
                    return Task.CompletedTask;
                },
            };

            var viewModel = CreateMainViewModel(agent, store, dialog);
            await viewModel.InitializeAsync();
            viewModel.InputText = "零点校准";
            await viewModel.SendCommand.ExecuteAsync(null);

            var toolCallIndex = viewModel.Messages.ToList().FindIndex(m =>
                m.Kind == ChatMessageKind.Tool && m.Text?.Contains("调用工具") == true);
            var toolResultIndex = viewModel.Messages.ToList().FindIndex(m =>
                m.Kind == ChatMessageKind.Tool && m.Text?.Contains("工具结果") == true);
            var assistantIndex = viewModel.Messages.ToList().FindIndex(m =>
                m.Kind == ChatMessageKind.Assistant);
            Assert.True(toolCallIndex >= 0);
            Assert.True(toolResultIndex > toolCallIndex);
            Assert.True(assistantIndex > toolResultIndex);
            var assistant = viewModel.Messages[assistantIndex];
            Assert.Equal("最终回答 [1]", assistant.Text);
            Assert.Single(assistant.Sources);
        });
    }

    private sealed class FakeKnowledgeQaLibrary : IKnowledgeQaLibrary
    {
        public List<KnowledgeQaDocumentInfo> Documents { get; } = new();
        public int DeleteCalls { get; private set; }
        public int ReindexCalls { get; private set; }

        public IReadOnlyList<KnowledgeQaDocumentInfo> List() => Documents.ToList();

        public Task DeleteAsync(string docId, CancellationToken ct = default)
        {
            DeleteCalls++;
            Documents.RemoveAll(doc => doc.DocId == docId);
            return Task.CompletedTask;
        }

        public Task SetEnabledAsync(string docId, bool enabled, CancellationToken ct = default)
        {
            var doc = Documents.FirstOrDefault(item => item.DocId == docId);
            if (doc is not null)
            {
                doc.IsEnabled = enabled;
            }

            return Task.CompletedTask;
        }

        public Task ReindexAsync(CancellationToken ct = default) => ReindexAsync(null, ct);

        public Task ReindexAsync(IProgress<KnowledgeQaIngestProgress>? progress, CancellationToken ct = default)
        {
            ReindexCalls++;
            progress?.Report(new KnowledgeQaIngestProgress(IngestStage.Ready, 100, "索引重建完成。"));
            return Task.CompletedTask;
        }
    }

    private sealed class FakeKnowledgeQaIngestor : IKnowledgeQaIngestor
    {
        public List<KnowledgeQaImportRequest> Requests { get; } = new();
        public List<string> ReprocDocIds { get; } = new();
        public Func<KnowledgeQaImportRequest, IProgress<KnowledgeQaIngestProgress>?, CancellationToken, Task<KnowledgeQaDocumentInfo>>? Handler { get; set; }
        public Func<string, IProgress<KnowledgeQaIngestProgress>?, CancellationToken, Task<KnowledgeQaDocumentInfo>>? ReprocessHandler { get; set; }

        public Task<KnowledgeQaDocumentInfo> ReprocessAsync(
            string docId,
            IProgress<KnowledgeQaIngestProgress>? progress,
            CancellationToken ct = default)
        {
            ReprocDocIds.Add(docId);
            if (ReprocessHandler is not null)
            {
                return ReprocessHandler(docId, progress, ct);
            }

            progress?.Report(new KnowledgeQaIngestProgress(IngestStage.Ready, 100, "文档已重新处理。"));
            return Task.FromResult(MakeDoc(docId, docId, "ready", true));
        }

        public Task<KnowledgeQaDocumentInfo> ImportAsync(
            KnowledgeQaImportRequest request,
            IProgress<KnowledgeQaIngestProgress>? progress,
            CancellationToken ct = default)
        {
            Requests.Add(request);
            if (Handler is not null)
            {
                return Handler(request, progress, ct);
            }

            progress?.Report(new KnowledgeQaIngestProgress(IngestStage.Writing, 90, "正在写入知识库…"));
            return Task.FromResult(new KnowledgeQaDocumentInfo
            {
                DocId = "new-doc-" + Requests.Count,
                DocKey = KnowledgeQaIdentity.NormalizeKey(request.Title, request.ModuleName),
                Title = request.Title,
                Version = request.Version,
                ModuleName = request.ModuleName,
                DocType = request.DocType,
                Status = KnowledgeQaConstants.StatusReady,
                IsActive = true,
                SourceFile = "library/sources/x/manual.pdf",
                SourceSha256 = "sha",
            });
        }
    }

    private static KnowledgeQaDocumentInfo MakeDoc(string id, string title, string status, bool active, bool enabled = true) => new()
    {
        DocId = id,
        DocKey = id,
        Title = title,
        Version = "1.0",
        ModuleName = "模块",
        Status = status,
        IsActive = active,
        IsEnabled = enabled,
        Error = status == "failed" ? "扫描页" : null,
    };

    [Fact]
    public void KnowledgeLibraryViewModel_ListFilterImportConflictReindexDelete()
    {
        RunWithInlineSyncContext(async () =>
        {
            var library = new FakeKnowledgeQaLibrary();
            library.Documents.Add(MakeDoc("active", "活动文档", "ready", true));
            library.Documents.Add(MakeDoc("archived", "归档文档", "ready", false));
            library.Documents.Add(MakeDoc("failed", "失败文档", "failed", false));
            var ingestor = new FakeKnowledgeQaIngestor();
            var dialog = new FakeDialogService();
            var engine = new KnowledgeQaEngine(new KnowledgeQaEngineOptions { StorageType = "json" });
            var vm = new KnowledgeLibraryViewModel(library, ingestor, dialog, engine, NullLogger<KnowledgeLibraryViewModel>.Instance);
            vm.Load();

            Assert.Equal(new[] { "活动文档", "失败文档" }, vm.Documents.Select(d => d.Title).ToArray());
            Assert.Contains("1 活动 · 3 全部", vm.StatusSummary);
            Assert.Contains("✕ 失败", vm.Documents.Single(d => d.Title == "失败文档").StatusText);

            vm.ShowArchived = true;
            Assert.Equal(3, vm.Documents.Count);
            Assert.Contains(vm.Documents, d => d.StatusText.Contains("已归档"));

            var filePath = Path.Combine(_root, "manual.docx");
            File.WriteAllText(filePath, "dummy");
            vm.ImportFilePath = filePath;
            vm.Title = "新手册";
            vm.ModuleName = "校准模块";
            vm.Version = "2.0";
            await vm.ImportCommand.ExecuteAsync(null);
            Assert.Single(ingestor.Requests);
            Assert.Equal("新手册", ingestor.Requests[0].Title);
            Assert.Equal("校准模块", ingestor.Requests[0].ModuleName);
            Assert.Equal("2.0", ingestor.Requests[0].Version);
            Assert.Contains("已导入", vm.StatusMessage);
            Assert.False(vm.IsImporting);

            // 版本冲突：确认后第二次带 ReplaceExistingVersion=true
            var calls = 0;
            ingestor.Handler = (request, _, _) =>
            {
                calls++;
                if (calls == 1)
                {
                    throw new KnowledgeQaVersionConflictException("active", "已存在同一文档的另一个版本，是否替换为新的活动版本？旧版本将归档。");
                }

                Assert.True(request.ReplaceExistingVersion);
                return Task.FromResult(MakeDoc("new-version", request.Title, "ready", true));
            };
            dialog.ConfirmResults.Enqueue(true);
            await vm.ImportCommand.ExecuteAsync(null);
            Assert.Equal(3, ingestor.Requests.Count);
            Assert.Contains("新版本", vm.StatusMessage);

            // 取消
            ingestor.Handler = (_, _, _) => throw new OperationCanceledException();
            await vm.ImportCommand.ExecuteAsync(null);
            Assert.Contains("已取消", vm.StatusMessage);

            // 重建索引
            await vm.ReindexCommand.ExecuteAsync(null);
            Assert.Equal(1, library.ReindexCalls);
            Assert.Contains("完成", vm.StatusMessage);

            // 删除（需要确认）
            dialog.ConfirmResults.Enqueue(true);
            var item = vm.Documents.First(d => d.DocId == "active");
            await vm.DeleteCommand.ExecuteAsync(item);
            Assert.Equal(1, library.DeleteCalls);
            Assert.DoesNotContain(vm.Documents, d => d.DocId == "active");
            Assert.Contains("已删除", vm.StatusMessage);
        });
    }

    [Fact]
    public void KnowledgeLibraryViewModel_ToggleEnabled_UpdatesStatusAndCounts()
    {
        RunWithInlineSyncContext(async () =>
        {
            var library = new FakeKnowledgeQaLibrary();
            library.Documents.Add(MakeDoc("active", "活动文档", "ready", true));
            var ingestor = new FakeKnowledgeQaIngestor();
            var dialog = new FakeDialogService();
            var engine = new KnowledgeQaEngine(new KnowledgeQaEngineOptions { StorageType = "json" });
            var vm = new KnowledgeLibraryViewModel(library, ingestor, dialog, engine, NullLogger<KnowledgeLibraryViewModel>.Instance);
            vm.Load();

            var item = Assert.Single(vm.Documents);
            Assert.Equal("禁用", item.ToggleEnabledText);
            Assert.Contains("活动/就绪", item.StatusText);
            Assert.Contains("1 活动", vm.StatusSummary);

            await vm.ToggleEnabledCommand.ExecuteAsync(item);
            Assert.Contains("已禁用", vm.StatusMessage);
            item = Assert.Single(vm.Documents);
            Assert.False(item.Info.IsEnabled);
            Assert.Equal("启用", item.ToggleEnabledText);
            Assert.Contains("已禁用", item.StatusText);
            Assert.Contains("已禁用 1", vm.StatusSummary);
            Assert.Contains("0 活动", vm.StatusSummary);

            await vm.ToggleEnabledCommand.ExecuteAsync(item);
            Assert.Contains("已启用", vm.StatusMessage);
            item = Assert.Single(vm.Documents);
            Assert.True(item.Info.IsEnabled);
            Assert.Equal("禁用", item.ToggleEnabledText);
            Assert.Contains("活动/就绪", item.StatusText);
            Assert.Contains("1 活动", vm.StatusSummary);
        });
    }

    [Fact]
    public void KnowledgeLibraryViewModel_BatchSelectionAndReprocessSelected()
    {
        RunWithInlineSyncContext(async () =>
        {
            var library = new FakeKnowledgeQaLibrary();
            var first = MakeDoc("doc1", "文档一", "ready", true);
            first.SourceFile = "library/sources/doc1/manual.pdf";
            var second = MakeDoc("doc2", "文档二", "ready", false);
            second.SourceFile = "library/sources/doc2/manual.pdf";
            var missing = MakeDoc("doc3", "缺源文件", "failed", false);
            missing.SourceFile = "library/sources/doc3/missing.pdf";
            library.Documents.AddRange(new[] { first, second, missing });

            Directory.CreateDirectory(Path.Combine(_knowledgeDir, "library", "sources", "doc1"));
            File.WriteAllText(Path.Combine(_knowledgeDir, "library", "sources", "doc1", "manual.pdf"), "x");
            Directory.CreateDirectory(Path.Combine(_knowledgeDir, "library", "sources", "doc2"));
            File.WriteAllText(Path.Combine(_knowledgeDir, "library", "sources", "doc2", "manual.pdf"), "x");

            var ingestor = new FakeKnowledgeQaIngestor();
            var dialog = new FakeDialogService();
            var engine = new KnowledgeQaEngine(new KnowledgeQaEngineOptions { StorageType = "json" });
            var vm = new KnowledgeLibraryViewModel(library, ingestor, dialog, engine, NullLogger<KnowledgeLibraryViewModel>.Instance);
            vm.Load();

            var item1 = vm.Documents.Single(d => d.DocId == "doc1");
            var itemMissing = vm.Documents.Single(d => d.DocId == "doc3");
            Assert.True(item1.CanSelect);
            Assert.False(itemMissing.CanSelect);
            Assert.True(vm.CanSelectAnyVisible);
            Assert.Equal(false, vm.SelectAllState);
            Assert.False(vm.ReprocessSelectedCommand.CanExecute(null));

            item1.IsSelected = true;
            Assert.Equal(1, vm.SelectedCount);
            Assert.Equal(true, vm.SelectAllState);
            Assert.True(vm.ReprocessSelectedCommand.CanExecute(null));

            vm.ToggleSelectAllCommand.Execute(null);
            Assert.Equal(0, vm.SelectedCount);
            Assert.Equal(false, vm.SelectAllState);

            vm.ShowArchived = true;
            Assert.Equal(0, vm.SelectedCount);
            vm.ToggleSelectAllCommand.Execute(null);
            Assert.Equal(2, vm.SelectedCount);
            Assert.Equal(true, vm.SelectAllState);

            var failSecond = true;
            ingestor.ReprocessHandler = (docId, progress, ct) =>
            {
                progress?.Report(new KnowledgeQaIngestProgress(IngestStage.Parsing, 20, "解析中"));
                if (failSecond && docId == "doc2")
                {
                    throw new InvalidOperationException("boom");
                }

                return Task.FromResult(MakeDoc(docId, docId, "ready", docId == "doc1"));
            };
            dialog.ConfirmResults.Enqueue(true);
            await vm.ReprocessSelectedCommand.ExecuteAsync(null);

            Assert.Equal(new[] { "doc1", "doc2" }, ingestor.ReprocDocIds.OrderBy(id => id).ToArray());
            Assert.False(vm.IsReprocessing);
            Assert.Contains("成功 1 篇", vm.StatusMessage);
            Assert.Contains("失败 1 篇", vm.StatusMessage);
            Assert.Contains("文档二", vm.StatusMessage);
            Assert.Equal(0, vm.SelectedCount);
            Assert.All(vm.Documents, item => Assert.False(item.IsBusy));
        });
    }

    [Fact]
    public void KnowledgeLibraryViewModel_SelectingAnotherFile_UpdatesAutoTitleAndFileType()
    {
        var library = new FakeKnowledgeQaLibrary();
        var ingestor = new FakeKnowledgeQaIngestor();
        var dialog = new FakeDialogService();
        var engine = new KnowledgeQaEngine();
        var vm = new KnowledgeLibraryViewModel(library, ingestor, dialog, engine, NullLogger<KnowledgeLibraryViewModel>.Instance);
        vm.Load();

        var first = Path.Combine(_root, "手册第一版.pdf");
        var second = Path.Combine(_root, "维护指南.docx");
        vm.SelectImportFile(first);
        Assert.Equal(first, vm.ImportFilePath);
        Assert.Equal("手册第一版", vm.Title);
        Assert.Equal("pdf", vm.DocType);

        // 再次选择其他文件：标题与文件类型都应同步更新
        vm.SelectImportFile(second);
        Assert.Equal(second, vm.ImportFilePath);
        Assert.Equal("维护指南", vm.Title);
        Assert.Equal("docx", vm.DocType);

        // 用户手动修改过的标题/类型不被下一次选择覆盖
        vm.Title = "自定义标题";
        vm.DocType = "manual";
        var third = Path.Combine(_root, "其它.pdf");
        vm.SelectImportFile(third);
        Assert.Equal("自定义标题", vm.Title);
        Assert.Equal("manual", vm.DocType);
    }

    [Fact]
    public void KnowledgeLibraryViewModel_ImportPreflightRequiresFileAndVersion()
    {
        RunWithInlineSyncContext(async () =>
        {
            var library = new FakeKnowledgeQaLibrary();
            var ingestor = new FakeKnowledgeQaIngestor();
            var dialog = new FakeDialogService();
            var engine = new KnowledgeQaEngine();
            var vm = new KnowledgeLibraryViewModel(library, ingestor, dialog, engine, NullLogger<KnowledgeLibraryViewModel>.Instance);
            vm.Load();

            await vm.ImportCommand.ExecuteAsync(null);
            Assert.Contains("请选择", vm.StatusMessage);
            Assert.Empty(ingestor.Requests);

            vm.ImportFilePath = Path.Combine(_root, "missing.docx");
            await vm.ImportCommand.ExecuteAsync(null);
            Assert.Contains("请选择", vm.StatusMessage);

            var filePath = Path.Combine(_root, "manual.pdf");
            File.WriteAllText(filePath, "dummy");
            vm.ImportFilePath = filePath;
            vm.Version = "  ";
            await vm.ImportCommand.ExecuteAsync(null);
            Assert.Contains("版本不能为空", vm.StatusMessage);
            Assert.Empty(ingestor.Requests);
        });
    }

    [Fact]
    public void MarkdownRenderer_PreservesOriginalOrderedListNumbers()
    {
        RunOnSta(() =>
        {
            var markdown = "安装步骤：\n\n10. 第十步\n11. 第十一步\n13. 第十三步";
            var document = MarkdownFlowDocumentRenderer.Render(markdown);

            var paragraphs = document.Blocks
                .OfType<Section>()
                .SelectMany(section => section.Blocks.OfType<Paragraph>())
                .ToList();
            Assert.Equal(3, paragraphs.Count);
            Assert.Equal("10. 第十步", new TextRange(paragraphs[0].ContentStart, paragraphs[0].ContentEnd).Text.Trim());
            Assert.Equal("11. 第十一步", new TextRange(paragraphs[1].ContentStart, paragraphs[1].ContentEnd).Text.Trim());
            Assert.Equal("13. 第十三步", new TextRange(paragraphs[2].ContentStart, paragraphs[2].ContentEnd).Text.Trim());
        });
    }

    [Fact]
    public void MarkdownRenderer_ImageOnOwnLine_RendersLineBreakBeforeImage()
    {
        RunOnSta(() =>
        {
            var markdown = "1. 点击 Next 按钮\n![第9页图示](knowledgeqa-image://img_doc1_001)\n2. 下一步";
            var document = MarkdownFlowDocumentRenderer.Render(
                markdown,
                (_, alt) => new MarkdownImage(null, alt, null, "图片占位"));

            var section = document.Blocks.OfType<Section>().First();
            var paragraph = section.Blocks.OfType<Paragraph>().First();
            var inlines = paragraph.Inlines.ToList();
            var placeholderIndex = inlines.FindIndex(inline =>
                inline is Run run && run.Text == "图片占位");
            Assert.True(placeholderIndex > 0);
            var previous = inlines[placeholderIndex - 1];
            Assert.IsType<LineBreak>(previous);
        });
    }

    [Fact]
    public void MarkdownRenderer_ResolvesOnlyWhitelistedKnowledgeImageIds_AndRendersInlineImage()
    {
        RunOnSta(() =>
        {
            var imageDir = Path.Combine(_knowledgeDir, "images", "doc1", "page_001");
            Directory.CreateDirectory(imageDir);
            File.WriteAllBytes(Path.Combine(imageDir, "img_001.png"), TestFixtures.CreatePng(120, 90));

            var source = new KnowledgeQaSource
            {
                Rank = 1,
                DocId = "doc1",
                NodeId = "n0001",
                DocTitle = "操作手册",
                SectionPath = "第一章",
                Images =
                {
                    new KnowledgeQaSourceImage
                    {
                        ImageId = "img_doc1_001",
                        Path = "images/doc1/page_001/img_001.png",
                        Caption = "零点校准界面",
                        PageNo = 1,
                    },
                },
            };
            var resolver = new KnowledgeQaImageResolver(new[] { source });
            var markdown = "操作说明见下图。\n\n![界面](knowledgeqa-image://img_doc1_001)\n\n[资料 1]";

            var document = MarkdownFlowDocumentRenderer.Render(markdown, resolver.Resolve);
            var paragraphs = document.Blocks.OfType<Paragraph>().ToList();
            var containers = paragraphs.SelectMany(p => p.Inlines.OfType<InlineUIContainer>()).ToList();
            var inlineImage = Assert.Single(containers);
            var image = Assert.IsType<Image>(inlineImage.Child);
            Assert.NotNull(image.Source);
            Assert.Equal("零点校准界面", image.ToolTip);

            // 伪造/未知 ID 与非 knowledgeqa-image 协议不加载真实图片
            Assert.Null(resolver.Resolve("knowledgeqa-image://img_forged", null));
            Assert.Null(resolver.Resolve("file:///C:/Windows/win.ini", null));
            Assert.Null(resolver.Resolve("https://example.com/a.png", null));

            var unknownDocument = MarkdownFlowDocumentRenderer.Render(
                "文字 ![伪造](knowledgeqa-image://img_forged)",
                resolver.Resolve);
            Assert.Empty(unknownDocument.Blocks.OfType<Paragraph>()
                .SelectMany(p => p.Inlines.OfType<InlineUIContainer>()));

            // 正确 MarkdownView 绑定（Markdown + Sources）也会生成内嵌图片
            var markdownView = new MarkdownView { Markdown = markdown, Sources = new[] { source } };
            var renderNow = typeof(MarkdownView).GetMethod("RenderNow", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            renderNow.Invoke(markdownView, null);
            var viewer = Assert.IsType<FlowDocumentScrollViewer>(markdownView.Content);
            Assert.NotEmpty(viewer.Document.Blocks.OfType<Paragraph>()
                .SelectMany(p => p.Inlines.OfType<InlineUIContainer>()));

            // 原图丢失时显示占位而不是崩溃
            File.Delete(Path.Combine(imageDir, "img_001.png"));
            var missing = resolver.Resolve("knowledgeqa-image://img_doc1_001", "界面");
            Assert.NotNull(missing);
            Assert.Null(missing!.Source);
            Assert.Equal("原图已不可用", missing.Placeholder);
        });
    }

    [Fact]
    public void UiWindows_Construct()
    {
        RunOnSta(() =>
        {
            var agent = new FakeMainAgentService();
            var store = new ConversationStore();
            var dialog = new FakeDialogService();
            var mainViewModel = CreateMainViewModel(agent, store, dialog);
            var mainWindow = new MainWindow(mainViewModel, dialog);
            Assert.NotNull(mainWindow.Content);

            var library = new FakeKnowledgeQaLibrary();
            var ingestor = new FakeKnowledgeQaIngestor();
            var engine = new KnowledgeQaEngine();
            var libraryViewModel = new KnowledgeLibraryViewModel(library, ingestor, dialog, engine, NullLogger<KnowledgeLibraryViewModel>.Instance);
            libraryViewModel.Load();
            var libraryWindow = new KnowledgeLibraryWindow { DataContext = libraryViewModel };
            Assert.NotNull(libraryWindow.Content);

            var settingsViewModel = new SettingsViewModel(
                new NullSettingsStore(),
                new FakeCredentialStore(),
                new FakeEmptyToolRegistry(),
                agent,
                new FakeModelCatalogService(),
                library,
                dialog);
            var settingsWindow = new SettingsWindow { DataContext = settingsViewModel };
            Assert.NotNull(settingsWindow.Content);
        });
    }

    private sealed class NullSettingsStore : ISettingsStore
    {
        public string SettingsFilePath => Path.Combine(AppDataPaths.Root, "settings.json");
        public AppSettings Load() => new();
        public void Save(AppSettings settings) { }
    }

    private sealed class FakeCredentialStore : ICredentialStore
    {
        public bool HasApiKey(string providerId) => false;
        public string? GetApiKey(string providerId) => null;
        public void SetApiKey(string providerId, string apiKey) { }
        public void ClearApiKey(string providerId) { }
        public void MigrateLegacyApiKey(string providerId) { }
    }

    private sealed class FakeModelCatalogService : IModelCatalogService
    {
        public Task<IReadOnlyList<ModelCatalogEntry>> ListModelsAsync(string apiKey, string baseUrl, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ModelCatalogEntry>>(Array.Empty<ModelCatalogEntry>());
    }
}
