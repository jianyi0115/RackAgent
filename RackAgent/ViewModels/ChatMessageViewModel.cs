using CommunityToolkit.Mvvm.ComponentModel;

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
}
