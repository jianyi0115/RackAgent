using System.Text.Json;
using RackAgent.Diagnostics;
using RackAgent.Models;

namespace RackAgent.Services;

/// <summary>宿主单例：进程内存中的调试 trace 环形缓冲，不写磁盘。</summary>
public sealed class AgentDebugStore
{
    private sealed class Entry
    {
        public Entry(AgentDebugTrace trace, AgentDebugRecorder recorder)
        {
            Trace = trace;
            Recorder = recorder;
        }

        public AgentDebugTrace Trace { get; }

        public AgentDebugRecorder Recorder { get; }
    }

    private readonly object _gate = new();
    private readonly List<Entry> _entries = new();
    private int _maximumTraces = AgentDebugOptions.DefaultMaxTracesInMemory;

    public event EventHandler? TraceUpdated;

    public int MaximumTraces
    {
        get
        {
            lock (_gate)
            {
                return _maximumTraces;
            }
        }
        set
        {
            var clamped = Math.Clamp(value, 1, 100);
            lock (_gate)
            {
                _maximumTraces = clamped;
                TrimLocked();
            }
        }
    }

    public void Configure(AgentDebugOptions? options)
    {
        var max = options?.MaxTracesInMemory ?? AgentDebugOptions.DefaultMaxTracesInMemory;
        MaximumTraces = max;
    }

    /// <summary>创建并加入一条 trace（与设计稿一致，返回 trace 本身）。</summary>
    public AgentDebugTrace BeginTrace(
        string input,
        AgentDebugMode mode,
        AgentConfigSnapshot config,
        AgentDebugOptions? options = null) =>
        BeginTraceRecorder(input, mode, config, options).Trace;

    /// <summary>创建 trace 并返回对应的单轮记录器；AgentService 使用该重载。</summary>
    public AgentDebugRecorder BeginTraceRecorder(
        string input,
        AgentDebugMode mode,
        AgentConfigSnapshot config,
        AgentDebugOptions? options = null)
    {
        var effective = options ?? new AgentDebugOptions();
        var trace = new AgentDebugTrace
        {
            Mode = mode,
            Status = AgentDebugTraceStatus.Running,
            Input = input ?? string.Empty,
            StartedAt = DateTimeOffset.Now,
            Config = config,
        };

        var recorder = new AgentDebugRecorder(
            trace,
            effective.MaxCapturedTextChars,
            effective.CaptureReasoning);

        lock (_gate)
        {
            _entries.Add(new Entry(trace, recorder));
            TrimLocked();
        }

        RaiseUpdated();
        return recorder;
    }

    public void Complete(AgentDebugTrace trace)
    {
        if (trace is null)
        {
            return;
        }

        AgentDebugRecorder? recorder;
        lock (_gate)
        {
            recorder = _entries.FirstOrDefault(item =>
                ReferenceEquals(item.Trace, trace) ||
                string.Equals(item.Trace.TraceId, trace.TraceId, StringComparison.Ordinal))?.Recorder;
        }

        // 未显式 Finish 的 trace 在 Complete 时兜底标记为完成。
        recorder?.Finish(AgentDebugTraceStatus.Completed, recorder.CurrentAssistantText, null);
        RaiseUpdated();
    }

    public IReadOnlyList<AgentDebugTraceSummary> List()
    {
        lock (_gate)
        {
            var result = new List<AgentDebugTraceSummary>(_entries.Count);
            for (var i = _entries.Count - 1; i >= 0; i--)
            {
                result.Add(_entries[i].Recorder.GetSummary());
            }

            return result;
        }
    }

    public AgentDebugTrace? TryGet(string? traceId)
    {
        if (string.IsNullOrWhiteSpace(traceId))
        {
            return null;
        }

        lock (_gate)
        {
            var entry = _entries.FirstOrDefault(item =>
                string.Equals(item.Trace.TraceId, traceId, StringComparison.Ordinal));
            return entry?.Recorder.Snapshot();
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
        }

        RaiseUpdated();
    }

    public string ExportJson(AgentDebugTrace trace)
    {
        ArgumentNullException.ThrowIfNull(trace);
        return JsonSerializer.Serialize(trace, AgentDebugJson.Options);
    }

    private void TrimLocked()
    {
        while (_entries.Count > _maximumTraces)
        {
            _entries.RemoveAt(0);
        }
    }

    private void RaiseUpdated()
    {
        try
        {
            TraceUpdated?.Invoke(this, EventArgs.Empty);
        }
        catch
        {
            // 调试窗口刷新事件不应影响主流程。
        }
    }
}
