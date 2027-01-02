namespace RackAgent.Models;

/// <summary>全局开发者调试模式配置；默认关闭，调试数据仅保存在进程内存中。</summary>
public sealed class AgentDebugOptions
{
    public const int DefaultMaxTracesInMemory = 20;
    public const int DefaultMaxCapturedTextChars = 200000;
    public const int MinMaxCapturedTextChars = 1000;

    public bool Enabled { get; set; } = false;

    /// <summary>内存环形缓冲保留的最近轮数，范围 1..100。</summary>
    public int MaxTracesInMemory { get; set; } = DefaultMaxTracesInMemory;

    /// <summary>单字段文本上限，小于 1000 视为非法。</summary>
    public int MaxCapturedTextChars { get; set; } = DefaultMaxCapturedTextChars;

    /// <summary>是否记录模型 reasoning 内容。</summary>
    public bool CaptureReasoning { get; set; } = true;

    public AgentDebugOptions Clone() => new()
    {
        Enabled = Enabled,
        MaxTracesInMemory = MaxTracesInMemory,
        MaxCapturedTextChars = MaxCapturedTextChars,
        CaptureReasoning = CaptureReasoning,
    };

    /// <summary>将越界值收敛到合法范围，用于读取 settings.json 时的容错。</summary>
    public void Normalize()
    {
        MaxTracesInMemory = Math.Clamp(MaxTracesInMemory, 1, 100);
        if (MaxCapturedTextChars < MinMaxCapturedTextChars)
        {
            MaxCapturedTextChars = DefaultMaxCapturedTextChars;
        }
    }

    /// <summary>校验配置；合法返回 null，否则返回错误说明。</summary>
    public string? Validate()
    {
        if (MaxTracesInMemory is < 1 or > 100)
        {
            return "调试保留轮数必须在 1 到 100 之间。";
        }

        if (MaxCapturedTextChars < MinMaxCapturedTextChars)
        {
            return $"调试单字段文本上限不能小于 {MinMaxCapturedTextChars}。";
        }

        return null;
    }
}
