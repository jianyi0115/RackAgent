using CommunityToolkit.Mvvm.ComponentModel;

namespace RackAgent.ViewModels;

/// <summary>
/// 侧栏列表里的一条会话（对应 <see cref="RackAgent.Models.ConversationSummary"/> 的展示子集）。
/// 时间文案规则见 docs/conversation-history-design.md §5.2。
/// </summary>
public partial class ConversationItemViewModel : ObservableObject
{
    public ConversationItemViewModel(string id, string title, DateTimeOffset updatedAt)
    {
        Id = id;
        this.title = title;
        this.updatedAt = updatedAt;
    }

    public string Id { get; }

    [ObservableProperty]
    private string title;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TimeText))]
    private DateTimeOffset updatedAt;

    /// <summary>
    /// 已落盘的消息条数。用于判断是否真的产生了新对话内容——
    /// 仅仅是切换会话（保存会话状态）不应刷新时间、也不应改变列表顺序。
    /// </summary>
    [ObservableProperty]
    private int messageCount;

    /// <summary>相对时间：刚刚 / 5 分钟前 / 今天 HH:mm / 昨天 HH:mm / MM-dd（跨年补年份）。</summary>
    public string TimeText
    {
        get
        {
            var now = DateTimeOffset.Now;
            var local = UpdatedAt.ToLocalTime();
            var elapsed = now - local;
            if (elapsed < TimeSpan.Zero)
            {
                elapsed = TimeSpan.Zero;
            }

            if (elapsed.TotalMinutes < 1)
            {
                return "刚刚";
            }

            if (elapsed.TotalHours < 1)
            {
                return $"{(int)elapsed.TotalMinutes} 分钟前";
            }

            var today = now.ToLocalTime().Date;
            if (local.Date == today)
            {
                return local.ToString("HH:mm");
            }

            if (local.Date == today.AddDays(-1))
            {
                return $"昨天 {local:HH:mm}";
            }

            return local.Year == now.ToLocalTime().Year
                ? local.ToString("MM-dd")
                : local.ToString("yyyy-MM-dd");
        }
    }
}
