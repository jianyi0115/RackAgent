using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using RackAgent.Diagnostics;
using RackAgent.Services;

namespace RackAgent.ViewModels;

public partial class AgentDebugViewModel : ObservableObject
{
    private readonly AgentDebugStore _store;
    private readonly IDialogService? _dialogService;

    public AgentDebugViewModel(AgentDebugStore store, IDialogService? dialogService = null)
    {
        _store = store;
        _dialogService = dialogService;
    }

    public ObservableCollection<AgentDebugTraceSummary> Traces { get; } = new();

    [ObservableProperty]
    private AgentDebugTraceSummary? selectedTrace;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    private AgentDebugTrace? selectedTraceDetail;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasModelCall))]
    private ModelCallTrace? selectedModelCall;

    [ObservableProperty]
    private string selectedTraceJson = string.Empty;

    [ObservableProperty]
    private string statusMessage = string.Empty;

    public bool HasSelection => SelectedTraceDetail is not null;

    public bool HasModelCall => SelectedModelCall is not null;

    public void Load(string? traceId = null)
    {
        StatusMessage = string.Empty;
        Traces.Clear();
        foreach (var summary in _store.List())
        {
            Traces.Add(summary);
        }

        AgentDebugTraceSummary? target = null;
        if (!string.IsNullOrWhiteSpace(traceId))
        {
            target = Traces.FirstOrDefault(item =>
                string.Equals(item.TraceId, traceId, StringComparison.Ordinal));
        }

        target ??= Traces.FirstOrDefault();
        SelectedTrace = target;
        if (target is null)
        {
            SelectedTraceDetail = null;
            SelectedTraceJson = string.Empty;
            SelectedModelCall = null;
        }
    }

    partial void OnSelectedTraceChanged(AgentDebugTraceSummary? value)
    {
        if (value is null)
        {
            SelectedTraceDetail = null;
            SelectedTraceJson = string.Empty;
            SelectedModelCall = null;
            return;
        }

        var detail = _store.TryGet(value.TraceId);
        SelectedTraceDetail = detail;
        SelectedTraceJson = detail is null ? string.Empty : _store.ExportJson(detail);
        SelectedModelCall = detail?.ModelCalls.FirstOrDefault();
    }

    [RelayCommand]
    private void Refresh()
    {
        Load(SelectedTrace?.TraceId);
    }

    [RelayCommand]
    private void CopyCurrent()
    {
        if (string.IsNullOrEmpty(SelectedTraceJson))
        {
            return;
        }

        try
        {
            Clipboard.SetText(SelectedTraceJson);
            StatusMessage = "当前 trace JSON 已复制到剪贴板。";
        }
        catch (Exception ex)
        {
            StatusMessage = $"复制失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private void ExportJson()
    {
        var detail = SelectedTraceDetail;
        if (detail is null)
        {
            return;
        }

        try
        {
            var dialog = new SaveFileDialog
            {
                Title = "导出调试 JSON",
                Filter = "JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*",
                FileName = $"rackagent-debug-{detail.StartedAt.ToLocalTime():yyyyMMdd-HHmmss}-{detail.TraceId}.json",
                DefaultExt = ".json",
            };

            if (dialog.ShowDialog() != true)
            {
                return;
            }

            File.WriteAllText(dialog.FileName, SelectedTraceJson, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            StatusMessage = $"已导出到：{dialog.FileName}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"导出失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ClearAsync()
    {
        if (Traces.Count == 0)
        {
            return;
        }

        if (_dialogService is not null)
        {
            var confirmed = await _dialogService.ConfirmAsync(
                "清空调试数据",
                "确定清空当前进程内存中的全部调试 trace 吗？此操作不可恢复。");
            if (!confirmed)
            {
                return;
            }
        }

        _store.Clear();
        Load();
        StatusMessage = "已清空调试数据。";
    }
}
