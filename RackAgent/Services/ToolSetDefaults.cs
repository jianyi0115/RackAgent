using RackAgent.Models;

namespace RackAgent.Services;

public static class ToolSetDefaults
{
    public static IReadOnlyList<ToolSetDefinition> All { get; } = new List<ToolSetDefinition>
    {
        new()
        {
            Id = "RackAgent.Tools.Time",
            Assembly = "RackAgent.Tools.Time",
            DisplayName = "时间工具",
            Description = "获取当前时间、日期与 UTC 时间",
            Enabled = true,
            RequireConfirmation = false,
        },
        new()
        {
            Id = "RackAgent.Tools.Math",
            Assembly = "RackAgent.Tools.Math",
            DisplayName = "数学工具",
            Description = "加减乘除",
            Enabled = true,
            RequireConfirmation = false,
        },
        new()
        {
            Id = "RackAgent.Tools.File",
            Assembly = "RackAgent.Tools.File",
            DisplayName = "文件工具",
            Description = "沙箱内文本文件读取",
            Enabled = true,
            RequireConfirmation = true,
        },
    };
}
