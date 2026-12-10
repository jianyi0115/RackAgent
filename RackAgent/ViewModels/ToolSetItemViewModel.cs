using System.Collections.Generic;
using CommunityToolkit.Mvvm.ComponentModel;
using RackAgent.Models;

namespace RackAgent.ViewModels;

public partial class ToolSetItemViewModel : ObservableObject
{
    public ToolSetItemViewModel(ToolSetDescriptor descriptor)
    {
        Id = descriptor.Id;
        DisplayName = descriptor.DisplayName;
        AssemblyName = descriptor.AssemblyName;
        Description = descriptor.Description;
        Tools = descriptor.Tools;
        Status = descriptor.Status;
        Error = descriptor.Error;
        Enabled = descriptor.Enabled;
        RequireConfirmation = descriptor.RequireConfirmation;
    }

    public string Id { get; }

    public string DisplayName { get; }

    public string AssemblyName { get; }

    public string Description { get; }

    public IReadOnlyList<ToolInfo> Tools { get; }

    public ToolSetStatus Status { get; }

    public string? Error { get; }

    [ObservableProperty]
    private bool enabled;

    [ObservableProperty]
    private bool requireConfirmation;

    public bool CanToggle => Status != ToolSetStatus.Failed;

    public string StatusText => Status switch
    {
        ToolSetStatus.Loaded => "已加载",
        ToolSetStatus.Failed => "加载失败",
        ToolSetStatus.Empty => "无工具",
        _ => string.Empty,
    };

    public string ToolCountText => $"{Tools.Count} 个工具";

    public bool HasError => !string.IsNullOrWhiteSpace(Error);
}
