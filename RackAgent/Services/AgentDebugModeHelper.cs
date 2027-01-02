using RackAgent.Models;

namespace RackAgent.Services;

public static class AgentDebugModeHelper
{
    public const string EnvironmentVariableName = "RACKAGENT_DEBUG";

    /// <summary>
    /// 调试开关：设置中的 Enabled 或环境变量 RACKAGENT_DEBUG=1。
    /// 环境变量只在本进程内生效，不写回设置。
    /// </summary>
    public static bool IsEnabled(AgentDebugOptions? options)
    {
        if (options?.Enabled == true)
        {
            return true;
        }

        var value = Environment.GetEnvironmentVariable(EnvironmentVariableName);
        return string.Equals(value?.Trim(), "1", StringComparison.Ordinal) ||
               string.Equals(value?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
    }
}
