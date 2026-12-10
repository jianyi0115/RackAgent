using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RackAgent.Models;
using RackAgent.Services;

namespace RackAgent.ViewModels;

public partial class MainViewModel : ObservableObject
{
    private readonly IAgentService _agentService;
    private readonly IToolSetRegistry _toolSetRegistry;
    private readonly IDialogService _dialogService;
    private readonly IConversationStore _conversationStore;
    private CancellationTokenSource? _cts;

    public MainViewModel(
        IAgentService agentService,
        IToolSetRegistry toolSetRegistry,
        IDialogService dialogService,
        IConversationStore conversationStore)
    {
        _agentService = agentService;
        _toolSetRegistry = toolSetRegistry;
        _dialogService = dialogService;
        _conversationStore = conversationStore;

        _agentService.Changed += (_, _) => RefreshStatus();
        _toolSetRegistry.Changed += (_, _) => RefreshStatus();

        RefreshStatus();
    }

    public ObservableCollection<ChatMessageViewModel> Messages { get; } = new();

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

    public event EventHandler? ContentUpdated;

    public async Task InitializeAsync()
    {
        var snapshot = _conversationStore.Load();
        if (snapshot is not null && snapshot.Messages.Count > 0)
        {
            foreach (var message in snapshot.Messages)
            {
                Messages.Add(new ChatMessageViewModel(ParseKind(message.Role), message.Text, message.Timestamp));
            }

            await _agentService.RestoreSessionAsync(snapshot.SessionJson);
        }
        else
        {
            Messages.Add(new ChatMessageViewModel(
                ChatMessageKind.Info,
                "欢迎使用 RackAgent。输入消息开始对话，可在设置中配置系统提示词与工具。"));
        }

        RefreshStatus();
    }

    private bool CanSend() => !IsBusy && !string.IsNullOrWhiteSpace(InputText);

    private bool CanStop() => IsBusy;

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task SendAsync()
    {
        var text = InputText.Trim();
        InputText = string.Empty;

        var cts = new CancellationTokenSource();
        _cts = cts;

        Messages.Add(new ChatMessageViewModel(ChatMessageKind.User, text));

        ChatMessageViewModel? assistant = null;
        var progress = new Progress<AgentStreamEvent>(e =>
        {
            switch (e.Kind)
            {
                case AgentStreamEventKind.AssistantText:
                    if (assistant is null)
                    {
                        var message = new ChatMessageViewModel(ChatMessageKind.Assistant, string.Empty)
                        {
                            IsStreaming = true,
                        };
                        assistant = message;
                        Messages.Add(message);
                    }

                    assistant.AppendText(e.Text);
                    break;
                case AgentStreamEventKind.ToolCall:
                    Messages.Add(new ChatMessageViewModel(ChatMessageKind.Tool, $"调用工具：{e.ToolName}"));
                    break;
                case AgentStreamEventKind.ToolResult:
                    Messages.Add(new ChatMessageViewModel(ChatMessageKind.Tool, $"工具结果：{Truncate(e.Text, 240)}"));
                    break;
                case AgentStreamEventKind.Error:
                    Messages.Add(new ChatMessageViewModel(ChatMessageKind.Error, e.Text));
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
            if (assistant is null)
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
            IsBusy = false;
            if (assistant is not null)
            {
                assistant.IsStreaming = false;
            }

            cts.Dispose();
            if (ReferenceEquals(_cts, cts))
            {
                _cts = null;
            }

            await SaveConversationAsync();
            RefreshStatus();
        }
    }

    [RelayCommand(CanExecute = nameof(CanStop))]
    private void Stop() => _cts?.Cancel();

    [RelayCommand]
    private async Task NewConversationAsync()
    {
        if (IsBusy)
        {
            _cts?.Cancel();
        }

        await _agentService.ResetSessionAsync();
        _conversationStore.Clear();
        Messages.Clear();
        Messages.Add(new ChatMessageViewModel(ChatMessageKind.Info, "已开始新对话。"));
        RefreshStatus();
    }

    [RelayCommand]
    private async Task OpenSettingsAsync()
    {
        await _dialogService.ShowSettingsAsync();
        RefreshStatus();
    }

    private async Task SaveConversationAsync()
    {
        try
        {
            var sessionJson = await _agentService.ExportSessionAsync();
            var snapshot = new ConversationSnapshot
            {
                SessionJson = sessionJson,
            };

            foreach (var message in Messages)
            {
                snapshot.Messages.Add(new PersistedMessage
                {
                    Role = MapRole(message.Kind),
                    Text = message.Text,
                    Timestamp = message.Timestamp,
                });
            }

            _conversationStore.Save(snapshot);
        }
        catch
        {
        }
    }

    private void RefreshStatus()
    {
        ModelText = string.IsNullOrWhiteSpace(_agentService.CurrentModel) ? "未配置模型" : _agentService.CurrentModel!;
        var enabledSets = _toolSetRegistry.ToolSets
            .Where(set => set.Enabled && set.Status == ToolSetStatus.Loaded)
            .ToList();
        var toolCount = enabledSets.Sum(set => set.Tools.Count);
        ToolCountText = $"工具集 {enabledSets.Count} · 工具 {toolCount}";
        StatusText = _agentService.IsRunning
            ? "正在生成…"
            : _agentService.IsAgentReady
                ? "就绪"
                : "未就绪：请在设置中配置 API Key 与模型";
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
