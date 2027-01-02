using RackAgent.Diagnostics;

namespace RackAgent.Services;

/// <summary>当前异步流程中的调试记录器；AgentService 在每轮开始时设置，结束时清空。</summary>
public static class AgentDebugContext
{
    private static readonly AsyncLocal<AgentDebugRecorder?> CurrentRecorder = new();

    public static AgentDebugRecorder? Current
    {
        get => CurrentRecorder.Value;
        set => CurrentRecorder.Value = value;
    }
}
