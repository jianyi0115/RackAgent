namespace RackAgent.Services;

/// <summary>
/// 界面状态（侧栏折叠等）。不放进 <c>AppSettings</c>：
/// 设置页保存时会重建整个 <c>AppSettings</c>，混进去会被表单覆盖。
/// </summary>
public interface IUiStateStore
{
    bool IsSidebarCollapsed { get; set; }
}
