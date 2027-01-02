using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using RackAgent.Models;
using RackAgent.Services;

namespace RackAgent.ViewModels;

/// <summary>
/// 主界面视图模型：左侧会话列表 + 主消息区。
/// 会话切换时序与忙碌保护见 docs/conversation-history-design.md §4.3 / §5.1。
/// </summary>
public partial class MainViewModel : ObservableObject
{
    /// <summary>回收站保留时长（设计 §3.5：30 天后自动清理）。</summary>
    private static readonly TimeSpan TrashRetention = TimeSpan.FromDays(30);

    private readonly IAgentService _agentService;
    private readonly IToolSetRegistry _toolSetRegistry;
    private readonly IDialogService _dialogService;
    private readonly IConversationStore _conversationStore;
    private readonly IUiStateStore _uiStateStore;
    private readonly ILogger<MainViewModel> _logger;

    private CancellationTokenSource? _cts;
    private ConversationItemViewModel? _selectedConversation;
    private bool _isSidebarCollapsed;
    private bool _isSwitching;

    public MainViewModel(
        IAgentService agentService,
        IToolSetRegistry toolSetRegistry,
        IDialogService dialogService,
        IConversationStore conversationStore,
        IUiStateStore uiStateStore,
        ILogger<MainViewModel> logger)
    {
        _agentService = agentService;
        _toolSetRegistry = toolSetRegistry;
        _dialogService = dialogService;
        _conversationStore = conversationStore;
        _uiStateStore = uiStateStore;
        _logger = logger;

        try
        {
            _isSidebarCollapsed = _uiStateStore.IsSidebarCollapsed;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取侧栏折叠状态失败");
        }

        _agentService.Changed += (_, _) => RefreshStatus();
        _toolSetRegistry.Changed += (_, _) => RefreshStatus();

        RefreshStatus();
    }

    public ObservableCollection<ChatMessageViewModel> Messages { get; } = new();

    /// <summary>侧栏会话列表，按 <see cref="ConversationItemViewModel.UpdatedAt"/> 倒序。</summary>
    public ObservableCollection<ConversationItemViewModel> Conversations { get; } = new();

    /// <summary>回收站列表，按删除时间倒序。</summary>
    public ObservableCollection<ConversationItemViewModel> TrashConversations { get; } = new();

    /// <summary>
    /// 当前选中的会话。setter 触发切换：<see cref="IsBusy"/> 时忽略并回弹到旧选中项（设计 §5.1）。
    /// </summary>
    public ConversationItemViewModel? SelectedConversation
    {
        get => _selectedConversation;
        set
        {
            if (ReferenceEquals(_selectedConversation, value))
            {
                return;
            }

            if (IsBusy || _isSwitching)
            {
                // 忙碌/切换中禁止切换；主动通知一次，让 UI 的选择回到旧值。
                OnPropertyChanged(nameof(SelectedConversation));
                return;
            }

            _selectedConversation = value;
            OnPropertyChanged();

            if (value is not null && !string.Equals(value.Id, CurrentConversationId, StringComparison.Ordinal))
            {
                _ = SwitchConversationAsync(value);
            }
        }
    }

    [ObservableProperty]
    private string? currentConversationId;

    [ObservableProperty]
    private bool isTrashOpen;

    public bool IsSidebarCollapsed
    {
        get => _isSidebarCollapsed;
        set
        {
            if (_isSidebarCollapsed == value)
            {
                return;
            }

            _isSidebarCollapsed = value;
            OnPropertyChanged();

            try
            {
                _uiStateStore.IsSidebarCollapsed = value;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "保存侧栏折叠状态失败");
            }
        }
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    private string inputText = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    private bool isBusy;

    [ObservableProperty]
    private string statusText = string.Empty;

    [ObservableProperty]
    private string modelText = string.Empty;

    [ObservableProperty]
    private string toolCountText = string.Empty;

    [ObservableProperty]
    private bool isKnowledgeQaVisible;

    [ObservableProperty]
    private string knowledgeQaBadgeText = string.Empty;

    [ObservableProperty]
    private bool isDebugVisible;

    public event EventHandler? ContentUpdated;

    /// <summary>
    /// 启动流程：清理过期回收站 → 读列表 → 打开上次会话（缺失则最近一条，仍无则新建）
    /// → 回填消息并恢复 Agent 会话状态。
    /// </summary>
    public async Task InitializeAsync()
    {
        try
        {
            _conversationStore.PurgeExpiredTrash(TrashRetention);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "清理过期回收站失败");
        }

        IReadOnlyList<ConversationSummary> summaries;
        try
        {
            summaries = _conversationStore.List();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "读取会话列表失败");
            summaries = Array.Empty<ConversationSummary>();
        }

        Conversations.Clear();
        foreach (var summary in summaries.OrderByDescending(s => s.UpdatedAt))
        {
            Conversations.Add(ToItem(summary));
        }

        var lastActiveId = SafeLastActiveId();

        // LastActiveId 优先；其余按列表顺序兜底（正文损坏的会话跳过并移出列表）。
        var candidateIds = new List<string>();
        if (!string.IsNullOrWhiteSpace(lastActiveId))
        {
            candidateIds.Add(lastActiveId);
        }

        candidateIds.AddRange(Conversations
            .Select(item => item.Id)
            .Where(id => !string.Equals(id, lastActiveId, StringComparison.Ordinal)));

        ConversationItemViewModel? selected = null;
        ConversationDocument? document = null;
        foreach (var id in candidateIds)
        {
            document = LoadSafely(id);
            if (document is not null)
            {
                selected = FindConversation(id);
                break;
            }

            var broken = FindConversation(id);
            if (broken is not null)
            {
                Conversations.Remove(broken);
            }
        }

        if (document is not null && selected is not null)
        {
            CurrentConversationId = document.Id;
            ReplaceMessages(document);
            SelectConversationSilently(selected);
            SetActiveSafely(document.Id);
            await _agentService.SwitchConversationAsync(document.SessionJson);
            _agentService.LoadQaState(document.QaState);
        }
        else
        {
            await CreateAndSwitchToNewConversationAsync();
        }

        // 侧栏底部「回收站 (N)」在收起回收站视图时也要显示正确数量。
        RefreshTrash();
        RefreshStatus();
    }

    private bool CanSend() => !IsBusy && !string.IsNullOrWhiteSpace(InputText);

    private bool CanStop() => IsBusy;

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task SendAsync()
    {
        var text = InputText.Trim();
        InputText = string.Empty;

        EnsureConversation();
        var turnStartIndex = Messages.Count;

        var cts = new CancellationTokenSource();
        _cts = cts;

        // 清理上一条临时提示，避免旧提示残留。
        StatusText = string.Empty;

        Messages.Add(new ChatMessageViewModel(ChatMessageKind.User, text));

        // 先在回复位置放一个助手占位气泡：等待模型/检索期间展示临时状态，
        // 正文到达后原地流式追加，不再占用底部状态栏。
        var assistant = new ChatMessageViewModel(ChatMessageKind.Assistant, string.Empty)
        {
            IsStreaming = true,
            StatusText = "正在回复…",
        };
        Messages.Add(assistant);

        // 必须同步处理事件：Progress<T> 会把回调异步 Post 到 UI 队列，
        // 当 Agent 同步完成（如知识库零命中）时，回调会晚于 finally 执行，
        // 导致占位气泡已被移除、回答丢失。
        var progress = new SynchronousProgress<AgentStreamEvent>(e =>
        {
            switch (e.Kind)
            {
                case AgentStreamEventKind.AssistantText:
                    assistant.StatusText = string.Empty;
                    assistant.AppendText(e.Text);
                    break;
                case AgentStreamEventKind.ToolCall:
                    AddBeforePendingAssistant(
                        assistant,
                        new ChatMessageViewModel(ChatMessageKind.Tool, $"调用工具：{e.ToolName}"));
                    break;
                case AgentStreamEventKind.ToolResult:
                    AddBeforePendingAssistant(
                        assistant,
                        new ChatMessageViewModel(ChatMessageKind.Tool, $"工具结果：{Truncate(e.Text, 240)}"));
                    break;
                case AgentStreamEventKind.Error:
                    AddBeforePendingAssistant(assistant, new ChatMessageViewModel(ChatMessageKind.Error, e.Text));
                    break;
                case AgentStreamEventKind.Status:
                    if (string.IsNullOrEmpty(assistant.Text))
                    {
                        assistant.StatusText = e.Text;
                    }
                    break;
                case AgentStreamEventKind.QaSources:
                    assistant.SetSources(e.Sources ?? Array.Empty<KnowledgeQaSource>());
                    break;
            }

            ContentUpdated?.Invoke(this, EventArgs.Empty);
        });

        IsBusy = true;
        try
        {
            await _agentService.SendAsync(text, progress, cts.Token);
        }
        catch (OperationCanceledException)
        {
            if (string.IsNullOrEmpty(assistant.Text))
            {
                Messages.Add(new ChatMessageViewModel(ChatMessageKind.Info, "已停止生成。"));
            }
        }
        catch (Exception ex)
        {
            Messages.Add(new ChatMessageViewModel(ChatMessageKind.Error, ex.Message));
        }
        finally
        {
            assistant.IsStreaming = false;
            assistant.StatusText = string.Empty;
            if (assistant.Text.Length == 0 && assistant.Sources.Count == 0)
            {
                Messages.Remove(assistant);
            }

            var debugTraceId = _agentService.LastDebugTraceId;
            if (!string.IsNullOrEmpty(debugTraceId))
            {
                if (Messages.Contains(assistant))
                {
                    assistant.DebugTraceId = debugTraceId;
                }
                else
                {
                    var target = Messages
                        .Skip(Math.Min(turnStartIndex, Messages.Count))
                        .LastOrDefault(message => message.Kind is ChatMessageKind.Error or ChatMessageKind.Assistant);
                    if (target is not null)
                    {
                        target.DebugTraceId = debugTraceId;
                    }
                }
            }

            cts.Dispose();
            if (ReferenceEquals(_cts, cts))
            {
                _cts = null;
            }

            // 保存期间保持 IsBusy=true，避免用户在落盘中途切换会话。
            var saveError = await SaveCurrentConversationAsync();

            IsBusy = false;
            RefreshStatus();

            if (saveError is not null)
            {
                StatusText = $"会话保存失败：{saveError}";
            }
        }
    }

    [RelayCommand(CanExecute = nameof(CanStop))]
    private void Stop() => _cts?.Cancel();

    [RelayCommand]
    private async Task NewConversationAsync()
    {
        if (IsBusy)
        {
            // 生成中禁止换会话：先请求停止，停止后可再次点击（设计 §5.1）。
            _cts?.Cancel();
            return;
        }

        try
        {
            await CreateAndSwitchToNewConversationAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "新建会话失败");
            StatusText = $"新建会话失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private void ToggleSidebar() => IsSidebarCollapsed = !IsSidebarCollapsed;

    [RelayCommand]
    private void OpenTrash()
    {
        RefreshTrash();
        IsTrashOpen = true;
    }

    [RelayCommand]
    private void CloseTrash() => IsTrashOpen = false;

    /// <summary>重命名（标题由 UI 先写入 <paramref name="item"/>.<see cref="ConversationItemViewModel.Title"/>）。</summary>
    [RelayCommand]
    private void RenameConversation(ConversationItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        RenameConversation(item, item.Title);
    }

    /// <summary>把 <paramref name="item"/> 的标题改为 <paramref name="title"/> 并落库；空标题忽略。</summary>
    public void RenameConversation(ConversationItemViewModel item, string title)
    {
        ArgumentNullException.ThrowIfNull(item);

        var trimmed = title?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            // UI 已把标题清空：从索引取回原标题，避免列表出现空标题。
            try
            {
                var current = _conversationStore.List()
                    .FirstOrDefault(s => string.Equals(s.Id, item.Id, StringComparison.Ordinal));
                item.Title = string.IsNullOrWhiteSpace(current?.Title) ? ConversationTitles.Default : current!.Title;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "读取会话标题失败：{ConversationId}", item.Id);
            }

            return;
        }

        try
        {
            _conversationStore.Rename(item.Id, trimmed);
            // 重命名不改变 UpdatedAt，因此不重排列表。
            item.Title = trimmed;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "重命名会话失败：{ConversationId}", item.Id);
            StatusText = $"重命名会话失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private async Task DeleteConversationAsync(ConversationItemViewModel? item)
    {
        if (item is null || IsBusy || _isSwitching)
        {
            return;
        }

        var wasCurrent = string.Equals(item.Id, CurrentConversationId, StringComparison.Ordinal);
        var index = Conversations.IndexOf(item);

        try
        {
            _conversationStore.Delete(item.Id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "删除会话失败：{ConversationId}", item.Id);
            StatusText = $"删除会话失败：{ex.Message}";
            return;
        }

        Conversations.Remove(item);
        RefreshTrash();

        if (!wasCurrent)
        {
            if (ReferenceEquals(_selectedConversation, item))
            {
                SelectConversationSilently(Conversations.FirstOrDefault());
            }

            return;
        }

        // 当前会话已移入回收站：不再保存它，直接切到下一条；列表空了就新建。
        CurrentConversationId = null;

        ConversationItemViewModel? next = null;
        if (Conversations.Count > 0)
        {
            var nextIndex = index < 0 ? 0 : Math.Min(index, Conversations.Count - 1);
            next = Conversations[nextIndex];
        }

        try
        {
            if (next is null)
            {
                await CreateAndSwitchToNewConversationAsync();
            }
            else
            {
                await SwitchConversationAsync(next);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "删除当前会话后切换失败");
            StatusText = $"切换会话失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private void RestoreConversation(ConversationItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        try
        {
            _conversationStore.Restore(item.Id);

            var summary = _conversationStore.List()
                .FirstOrDefault(s => string.Equals(s.Id, item.Id, StringComparison.Ordinal));
            if (summary is not null && FindConversation(summary.Id) is null)
            {
                Conversations.Add(ToItem(summary));
                SortConversations();
            }

            RefreshTrash();
            StatusText = "会话已恢复";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "恢复会话失败：{ConversationId}", item.Id);
            StatusText = $"恢复会话失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private void PurgeConversation(ConversationItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        try
        {
            _conversationStore.Purge(item.Id);
            RefreshTrash();
            StatusText = "会话已永久删除";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "永久删除会话失败：{ConversationId}", item.Id);
            StatusText = $"永久删除会话失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private async Task OpenSettingsAsync()
    {
        await _dialogService.ShowSettingsAsync();
        RefreshStatus();
    }

    [RelayCommand]
    private async Task OpenDebugAsync()
    {
        await _dialogService.ShowAgentDebugAsync();
    }

    [RelayCommand]
    private async Task OpenDebugTraceAsync(string? traceId)
    {
        await _dialogService.ShowAgentDebugAsync(traceId);
    }

    /// <summary>
    /// 切换会话：① 导出并保存旧会话 → ② 切换 Agent 会话状态 → ③ 替换消息集合（设计 §4.3，顺序不可反）。
    /// </summary>
    private async Task SwitchConversationAsync(ConversationItemViewModel target)
    {
        var previousItem = FindConversation(CurrentConversationId);

        if (IsBusy || _isSwitching)
        {
            SelectConversationSilently(previousItem);
            return;
        }

        if (string.Equals(target.Id, CurrentConversationId, StringComparison.Ordinal))
        {
            SelectConversationSilently(target);
            return;
        }

        _isSwitching = true;
        string? saveError = null;
        string? failure = null;
        try
        {
            var previousId = CurrentConversationId;
            if (!string.IsNullOrEmpty(previousId))
            {
                // ① 先把旧会话的 Agent 状态导出并写盘，否则本轮上下文会丢（设计 §4.3）。
                saveError = await SaveConversationAsync(previousId);
            }

            var document = LoadSafely(target.Id);
            if (document is null)
            {
                failure = $"会话加载失败：{target.Title}";
            }
            else
            {
                // ② 再切换 Agent 的会话状态。
                await _agentService.SwitchConversationAsync(document.SessionJson);
                _agentService.LoadQaState(document.QaState);

                // ③ 最后替换消息集合。
                ReplaceMessages(document);
                CurrentConversationId = document.Id;
                SetActiveSafely(document.Id);
                SelectConversationSilently(target);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "切换会话失败：{ConversationId}", target.Id);
            failure = $"切换会话失败：{ex.Message}";
        }
        finally
        {
            _isSwitching = false;
        }

        if (failure is not null)
        {
            SelectConversationSilently(previousItem);
            StatusText = failure;
            return;
        }

        if (saveError is not null)
        {
            StatusText = $"会话保存失败：{saveError}";
        }
    }

    private async Task CreateAndSwitchToNewConversationAsync()
    {
        var item = CreateConversationItem();
        await SwitchConversationAsync(item);
    }

    private ConversationItemViewModel CreateConversationItem()
    {
        var document = _conversationStore.Create(ConversationTitles.Default);
        var item = new ConversationItemViewModel(document.Id, ConversationTitles.Default, DateTimeOffset.Now);
        Conversations.Insert(0, item);
        return item;
    }

    /// <summary>发送前兜底：没有当前会话时补建一个（理论上 InitializeAsync 之后不会发生）。</summary>
    private void EnsureConversation()
    {
        if (!string.IsNullOrEmpty(CurrentConversationId))
        {
            return;
        }

        var item = CreateConversationItem();
        CurrentConversationId = item.Id;
        SelectConversationSilently(item);
        SetActiveSafely(item.Id);
    }

    private Task<string?> SaveCurrentConversationAsync()
    {
        var id = CurrentConversationId;
        return string.IsNullOrEmpty(id) ? Task.FromResult<string?>(null) : SaveConversationAsync(id);
    }

    /// <summary>把 <paramref name="id"/> 对应的会话（当前 <see cref="Messages"/> + 导出状态）写盘。</summary>
    /// <returns>写入失败时的错误信息；成功为 null。</returns>
    private async Task<string?> SaveConversationAsync(string id)
    {
        try
        {
            var sessionJson = await _agentService.ExportSessionAsync();
            var document = BuildDocument(id, sessionJson);
            if (!_conversationStore.Save(document))
            {
                return "写入会话文件失败（详见日志）";
            }

            var item = FindConversation(id);
            if (item is not null)
            {
                if (ConversationTitles.IsAutoGenerated(item.Title))
                {
                    var title = ConversationTitles.Build(document.Messages);
                    if (!string.Equals(title, item.Title, StringComparison.Ordinal)
                        && !ConversationTitles.IsAutoGenerated(title))
                    {
                        _conversationStore.Rename(id, title);
                        item.Title = title;
                    }
                }

                // 只有真的产生了新消息才刷新时间并重排：
                // 单纯切换会话（为了保存会话状态而落盘）不应改变列表顺序。
                var messageCount = document.Messages.Count;
                if (messageCount != item.MessageCount)
                {
                    item.MessageCount = messageCount;
                    item.UpdatedAt = DateTimeOffset.Now;
                    SortConversations();
                }
            }

            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "会话保存失败：{ConversationId}", id);
            return ex.Message;
        }
    }

    private ConversationDocument BuildDocument(string id, string? sessionJson)
    {
        var document = new ConversationDocument
        {
            Id = id,
            SessionJson = sessionJson,
            ProviderId = _agentService.CurrentProviderId,
            ModelId = _agentService.CurrentModelId,
            QaState = _agentService.CurrentQaState?.Clone(),
        };

        foreach (var message in Messages)
        {
            document.Messages.Add(new PersistedMessage
            {
                Role = MapRole(message.Kind),
                Text = message.Text,
                Timestamp = message.Timestamp,
                Sources = message.Sources.Count > 0 ? message.Sources.ToList() : null,
            });
        }

        return document;
    }

    private void ReplaceMessages(ConversationDocument document)
    {
        Messages.Clear();
        foreach (var message in document.Messages)
        {
            var viewModel = new ChatMessageViewModel(ParseKind(message.Role), message.Text, message.Timestamp);
            if (message.Sources is { Count: > 0 })
            {
                viewModel.SetSources(message.Sources);
            }

            Messages.Add(viewModel);
        }
    }

    private void RefreshTrash()
    {
        TrashConversations.Clear();
        try
        {
            foreach (var summary in _conversationStore.ListDeleted())
            {
                TrashConversations.Add(ToItem(summary));
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "读取回收站失败");
        }
    }

    private void SortConversations()
    {
        var ordered = Conversations.OrderByDescending(item => item.UpdatedAt).ToList();
        for (var target = 0; target < ordered.Count; target++)
        {
            var current = Conversations.IndexOf(ordered[target]);
            if (current != target)
            {
                Conversations.Move(current, target);
            }
        }
    }

    private ConversationItemViewModel? FindConversation(string? id) =>
        string.IsNullOrEmpty(id)
            ? null
            : Conversations.FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.Ordinal));

    private void SelectConversationSilently(ConversationItemViewModel? item)
    {
        _selectedConversation = item;
        OnPropertyChanged(nameof(SelectedConversation));
    }

    private ConversationDocument? LoadSafely(string id)
    {
        try
        {
            return _conversationStore.Load(id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "读取会话失败：{ConversationId}", id);
            return null;
        }
    }

    private string? SafeLastActiveId()
    {
        try
        {
            return _conversationStore.LastActiveId;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取上次会话 id 失败");
            return null;
        }
    }

    private void SetActiveSafely(string id)
    {
        try
        {
            _conversationStore.SetActive(id);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "记录当前会话失败：{ConversationId}", id);
        }
    }

    private static ConversationItemViewModel ToItem(ConversationSummary summary) => new(
        summary.Id,
        string.IsNullOrWhiteSpace(summary.Title) ? ConversationTitles.Default : summary.Title,
        summary.UpdatedAt)
    {
        MessageCount = summary.MessageCount,
    };

    private void RefreshStatus()
    {
        ModelText = string.IsNullOrWhiteSpace(_agentService.CurrentModel) ? "未配置模型" : _agentService.CurrentModel!;
        var enabledSets = _toolSetRegistry.ToolSets
            .Where(set => set.Enabled && set.Status == ToolSetStatus.Loaded)
            .ToList();
        var toolCount = enabledSets.Sum(set => set.Tools.Count);
        ToolCountText = $"工具集 {enabledSets.Count} · 工具 {toolCount}";
        IsKnowledgeQaVisible = _agentService.IsKnowledgeQaEnabled;
        var qaModeLabel = _agentService.KnowledgeQaMode switch
        {
            "fixed_pipeline" => "固定流水线",
            "conversational" => "多轮编排",
            "tool_calling" => "通用工具调用",
            _ => null,
        };
        var qaStateLabel = _agentService.IsRunning ? "检索中…" : "就绪";
        KnowledgeQaBadgeText = _agentService.IsKnowledgeQaEnabled
            ? (qaModeLabel is null
                ? $"知识库问答 · {qaStateLabel}"
                : $"知识库问答 · {qaModeLabel} · {qaStateLabel}")
            : string.Empty;
        IsDebugVisible = _agentService.IsDebugEnabled;
    }

    /// <summary>
    /// 把工具/错误等 interim 消息放到尚未产生正文的助手占位气泡之前，
    /// 让占位气泡始终停留在回复位置的最下方，正文到达后再原地追加。
    /// </summary>
    private void AddBeforePendingAssistant(ChatMessageViewModel assistant, ChatMessageViewModel message)
    {
        // 只要助手正文还没开始输出，工具调用/结果和错误都应插在占位气泡之前；
        // 来源卡片（QaSources）可能先于 ToolResult 到达，不能因为它而把工具消息追加到回答后面。
        if (assistant.Text.Length == 0)
        {
            var index = Messages.IndexOf(assistant);
            if (index >= 0)
            {
                Messages.Insert(index, message);
                return;
            }
        }

        Messages.Add(message);
    }

    /// <summary>
    /// 在事件报告线程上同步执行回调（如果不在创建线程则同步切回创建线程），
    /// 避免异步 Post 与发送流程的 finally 产生竞态。
    /// </summary>
    private sealed class SynchronousProgress<T> : IProgress<T>
    {
        private readonly Action<T> _handler;
        private readonly SynchronizationContext? _context;
        private readonly int _ownerThreadId;

        public SynchronousProgress(Action<T> handler)
        {
            _handler = handler;
            _context = SynchronizationContext.Current;
            _ownerThreadId = Environment.CurrentManagedThreadId;
        }

        public void Report(T value)
        {
            if (_context is null || Environment.CurrentManagedThreadId == _ownerThreadId)
            {
                _handler(value);
                return;
            }

            _context.Send(_ => _handler(value), null);
        }
    }

    private static string MapRole(ChatMessageKind kind) => kind switch
    {
        ChatMessageKind.User => "user",
        ChatMessageKind.Assistant => "assistant",
        ChatMessageKind.Tool => "tool",
        ChatMessageKind.Error => "error",
        _ => "info",
    };

    private static ChatMessageKind ParseKind(string role) => role?.ToLowerInvariant() switch
    {
        "user" => ChatMessageKind.User,
        "assistant" => ChatMessageKind.Assistant,
        "tool" => ChatMessageKind.Tool,
        "error" => ChatMessageKind.Error,
        _ => ChatMessageKind.Info,
    };

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
