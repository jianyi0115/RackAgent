using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using RackAgent.Models;

namespace RackAgent.ViewModels;

public enum ChatMessageKind
{
    User,
    Assistant,
    Tool,
    Error,
    Info,
}

public partial class ChatMessageViewModel : ObservableObject
{
    public ChatMessageKind Kind { get; }

    public DateTimeOffset Timestamp { get; }

    [ObservableProperty]
    private string text;

    [ObservableProperty]
    private bool isStreaming;

    /// <summary>
    /// 助手气泡内的临时状态提示（例如“正在回复…”“正在检索知识库…”）。
    /// 只在等待首段正文时展示；正文开始输出后清空。
    /// </summary>
    [ObservableProperty]
    private string statusText = string.Empty;

    public ObservableCollection<KnowledgeQaSource> Sources { get; } = new();

    /// <summary>本轮内存调试 trace id；仅当前进程有效，不写入会话持久化。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDebugTrace))]
    private string? debugTraceId;

    public bool HasDebugTrace => !string.IsNullOrEmpty(DebugTraceId);

    public ChatMessageViewModel(ChatMessageKind kind, string text, DateTimeOffset? timestamp = null)
    {
        Kind = kind;
        this.text = text;
        Timestamp = timestamp is null || timestamp == default ? DateTimeOffset.Now : timestamp.Value;
    }

    public string Sender => Kind switch
    {
        ChatMessageKind.User => "我",
        ChatMessageKind.Assistant => "RackAgent",
        ChatMessageKind.Tool => "工具",
        ChatMessageKind.Error => "错误",
        _ => "提示",
    };

    public string TimeText => Timestamp.ToLocalTime().ToString("HH:mm");

    public bool IsChatBubble => Kind is ChatMessageKind.User or ChatMessageKind.Assistant;

    public void AppendText(string delta) => Text += delta;

    public void SetSources(IEnumerable<KnowledgeQaSource> sources)
    {
        Sources.Clear();
        foreach (var source in sources)
        {
            Sources.Add(source);
        }

        OnPropertyChanged(nameof(Sources));
    }
}
