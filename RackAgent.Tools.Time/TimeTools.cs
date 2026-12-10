using System.ComponentModel;
using RackAgent.Abstractions;
using Microsoft.Extensions.AI;

namespace RackAgent.Tools;

public sealed class TimeTools : IToolProvider
{
    public IEnumerable<AIFunction> CreateTools()
    {
        yield return AIFunctionFactory.Create(GetCurrentTime, "get_current_time");
        yield return AIFunctionFactory.Create(GetCurrentDate, "get_current_date");
        yield return AIFunctionFactory.Create(GetUtcTime, "get_utc_time");
    }

    [Description("获取当前本地日期和时间")]
    static string GetCurrentTime() => DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz");

    [Description("获取当前本地日期和星期")]
    static string GetCurrentDate()
    {
        var now = DateTime.Now;
        return $"{now:yyyy-MM-dd} {GetChineseWeekday(now.DayOfWeek)}";
    }

    [Description("获取当前 UTC 时间")]
    static string GetUtcTime() => DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");

    static string GetChineseWeekday(DayOfWeek day) => day switch
    {
        DayOfWeek.Monday => "星期一",
        DayOfWeek.Tuesday => "星期二",
        DayOfWeek.Wednesday => "星期三",
        DayOfWeek.Thursday => "星期四",
        DayOfWeek.Friday => "星期五",
        DayOfWeek.Saturday => "星期六",
        _ => "星期日",
    };
}
