using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using RackAgent.KnowledgeQa;
using RackAgent.Services;

namespace RackAgent.ViewModels;

public partial class KnowledgeDocumentItemViewModel : ObservableObject
{
    private readonly Action? _selectionChanged;

    public KnowledgeDocumentItemViewModel(KnowledgeQaDocumentInfo info, Action? selectionChanged = null)
    {
        Info = info;
        _selectionChanged = selectionChanged;
        HasSourceFile = !string.IsNullOrWhiteSpace(info.SourceFile) &&
                        File.Exists(KnowledgeQaPaths.ToAbsolute(info.SourceFile));
    }

    public KnowledgeQaDocumentInfo Info { get; }

    public bool HasSourceFile { get; }

    [ObservableProperty]
    private bool isSelected;

    partial void OnIsSelectedChanged(bool value) => _selectionChanged?.Invoke();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSelect))]
    [NotifyPropertyChangedFor(nameof(IsActionEnabled))]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    private bool isProcessing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSelect))]
    [NotifyPropertyChangedFor(nameof(IsActionEnabled))]
    private bool isBusy;

    public bool CanSelect => HasSourceFile && !IsProcessing && !IsBusy;

    public bool IsActionEnabled => !IsBusy && !IsProcessing;

    public string ReprocessHint => HasSourceFile ? string.Empty : "源文件缺失，无法重新处理；请删除后重新导入。";

    public string DocId => Info.DocId;

    public string Title => Info.Title;

    public string Version => string.IsNullOrWhiteSpace(Info.Version) ? "-" : Info.Version;

    public string ModuleName => string.IsNullOrWhiteSpace(Info.ModuleName) ? "-" : Info.ModuleName;

    public string DocType => string.IsNullOrWhiteSpace(Info.DocType) ? "-" : Info.DocType!;

    public bool IsFailed => string.Equals(Info.Status, KnowledgeQaConstants.StatusFailed, StringComparison.OrdinalIgnoreCase);

    public bool IsIndexing => string.Equals(Info.Status, KnowledgeQaConstants.StatusIndexing, StringComparison.OrdinalIgnoreCase);

    public bool IsEnabled => Info.IsEnabled;

    public bool CanToggleEnabled => string.Equals(Info.Status, KnowledgeQaConstants.StatusReady, StringComparison.OrdinalIgnoreCase);

    public string ToggleEnabledText => Info.IsEnabled ? "禁用" : "启用";

    public string StatusText
    {
        get
        {
            if (IsProcessing)
            {
                return "… 重新处理中";
            }

            if (IsFailed)
            {
                return $"✕ 失败：{Info.Error ?? "未知错误"}";
            }

            if (IsIndexing)
            {
                return "… 导入中";
            }

            if (!Info.IsEnabled)
            {
                return Info.IsActive ? "⏸ 已禁用" : "⏸ 已禁用（归档）";
            }

            return Info.IsActive ? "● 活动/就绪" : "○ 已归档";
        }
    }
}

public partial class KnowledgeLibraryViewModel : ObservableObject
{
    private readonly IKnowledgeQaLibrary _library;
    private readonly IKnowledgeQaIngestor _ingestor;
    private readonly IDialogService _dialogService;
    private readonly KnowledgeQaEngine _engine;
    private readonly ILogger<KnowledgeLibraryViewModel>? _logger;
    private IReadOnlyList<KnowledgeQaDocumentInfo> _allDocuments = Array.Empty<KnowledgeQaDocumentInfo>();
    private CancellationTokenSource? _operationCts;
    private bool _suppressSelectionChanged;
    private string? _autoTitle;
    private string? _autoDocType;

    public KnowledgeLibraryViewModel(
        IKnowledgeQaLibrary library,
        IKnowledgeQaIngestor ingestor,
        IDialogService dialogService,
        KnowledgeQaEngine engine,
        ILogger<KnowledgeLibraryViewModel>? logger = null)
    {
        _library = library;
        _ingestor = ingestor;
        _dialogService = dialogService;
        _engine = engine;
        _logger = logger;
    }

    public ObservableCollection<KnowledgeDocumentItemViewModel> Documents { get; } = new();

    [ObservableProperty]
    private string statusSummary = string.Empty;

    [ObservableProperty]
    private string statusMessage = string.Empty;

    [ObservableProperty]
    private bool showArchived;

    [ObservableProperty]
    private string importFilePath = string.Empty;

    [ObservableProperty]
    private string title = string.Empty;

    [ObservableProperty]
    private string moduleName = string.Empty;

    [ObservableProperty]
    private string docType = string.Empty;

    [ObservableProperty]
    private string version = "1.0";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ImportCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelImportCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelOperationCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReindexCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReprocessSelectedCommand))]
    [NotifyPropertyChangedFor(nameof(IsOperationActive))]
    private bool isImporting;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ImportCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReindexCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReprocessSelectedCommand))]
    private bool isReindexing;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ImportCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelOperationCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReindexCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReprocessSelectedCommand))]
    [NotifyPropertyChangedFor(nameof(IsOperationActive))]
    private bool isReprocessing;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ReprocessSelectedCommand))]
    [NotifyPropertyChangedFor(nameof(ReprocessSelectedButtonText))]
    private int selectedCount;

    public bool IsOperationActive => IsImporting || IsReprocessing;

    public bool IsBusy => IsImporting || IsReindexing || IsReprocessing;

    public string ReprocessSelectedButtonText => $"重新处理所选 ({SelectedCount})";

    public bool? SelectAllState
    {
        get
        {
            var selectable = Documents.Where(item => item.CanSelect).ToList();
            if (selectable.Count == 0)
            {
                return false;
            }

            var selected = selectable.Count(item => item.IsSelected);
            if (selected == 0)
            {
                return false;
            }

            return selected == selectable.Count ? true : null;
        }
    }

    public bool CanSelectAnyVisible => Documents.Any(item => item.CanSelect);

    [ObservableProperty]
    private double importProgress;

    [ObservableProperty]
    private string importStageText = string.Empty;

    public void Load()
    {
        StatusMessage = string.Empty;
        RefreshDocuments();
    }

    /// <summary>
    /// 选择文件后自动填充标题（默认文件名）与文件类型（扩展名）；
    /// 再次选择其他文件时，若标题/文件类型仍是上一次自动填充的值则同步更新，不覆盖用户手动修改。
    /// </summary>
    public void SelectImportFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        ImportFilePath = path;
        var defaultTitle = Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrWhiteSpace(Title) || string.Equals(Title, _autoTitle, StringComparison.Ordinal))
        {
            Title = defaultTitle;
            _autoTitle = defaultTitle;
        }

        var extension = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        if (!string.IsNullOrEmpty(extension) &&
            (string.IsNullOrWhiteSpace(DocType) || string.Equals(DocType, _autoDocType, StringComparison.OrdinalIgnoreCase)))
        {
            DocType = extension;
            _autoDocType = extension;
        }
    }

    partial void OnShowArchivedChanged(bool value) => ApplyFilter();

    partial void OnIsImportingChanged(bool value) => OnBusyFlagsChanged();

    partial void OnIsReindexingChanged(bool value) => OnBusyFlagsChanged();

    partial void OnIsReprocessingChanged(bool value) => OnBusyFlagsChanged();

    private void OnBusyFlagsChanged()
    {
        var busy = IsBusy;
        foreach (var item in Documents)
        {
            item.IsBusy = busy;
        }

        OnPropertyChanged(nameof(SelectAllState));
        OnPropertyChanged(nameof(CanSelectAnyVisible));
    }

    private void OnItemSelectionChanged()
    {
        if (!_suppressSelectionChanged)
        {
            NotifySelectionStateChanged();
        }
    }

    private void NotifySelectionStateChanged()
    {
        SelectedCount = Documents.Count(item => item.IsSelected);
        OnPropertyChanged(nameof(SelectAllState));
        OnPropertyChanged(nameof(CanSelectAnyVisible));
        ReprocessSelectedCommand.NotifyCanExecuteChanged();
    }

    private void RefreshDocuments()
    {
        try
        {
            _allDocuments = _library.List();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "读取知识库列表失败");
            _allDocuments = Array.Empty<KnowledgeQaDocumentInfo>();
            StatusMessage = $"读取知识库列表失败：{ex.Message}";
        }

        ApplyFilter();
        var active = _allDocuments.Count(doc =>
            doc.IsActive && doc.IsEnabled && string.Equals(doc.Status, KnowledgeQaConstants.StatusReady, StringComparison.OrdinalIgnoreCase));
        var disabled = _allDocuments.Count(doc => !doc.IsEnabled);
        var disabledText = disabled > 0 ? $" · 已禁用 {disabled}" : string.Empty;
        StatusSummary =
            $"存储：{_engine.Options.StorageType}（只读）　文档：{active} 活动 · {_allDocuments.Count} 全部{disabledText}　索引：就绪";
    }

    private void ApplyFilter()
    {
        Documents.Clear();
        foreach (var doc in _allDocuments)
        {
            if (!ShowArchived && !doc.IsActive && !IsFailedOrIndexing(doc))
            {
                continue;
            }

            Documents.Add(new KnowledgeDocumentItemViewModel(doc, OnItemSelectionChanged)
            {
                IsBusy = IsBusy,
            });
        }

        NotifySelectionStateChanged();
    }

    private static bool IsFailedOrIndexing(KnowledgeQaDocumentInfo doc) =>
        string.Equals(doc.Status, KnowledgeQaConstants.StatusFailed, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(doc.Status, KnowledgeQaConstants.StatusIndexing, StringComparison.OrdinalIgnoreCase);

    [RelayCommand]
    private void ToggleSelectAll()
    {
        var selectable = Documents.Where(item => item.CanSelect).ToList();
        if (selectable.Count == 0)
        {
            return;
        }

        var selectAll = !selectable.All(item => item.IsSelected);
        _suppressSelectionChanged = true;
        try
        {
            foreach (var item in selectable)
            {
                item.IsSelected = selectAll;
            }
        }
        finally
        {
            _suppressSelectionChanged = false;
        }

        NotifySelectionStateChanged();
    }

    private bool CanImport() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanImport))]
    private async Task ImportAsync()
    {
        StatusMessage = string.Empty;
        if (string.IsNullOrWhiteSpace(ImportFilePath) || !File.Exists(ImportFilePath.Trim()))
        {
            StatusMessage = "请选择要导入的 .docx 或 PDF 文件。";
            return;
        }

        var resolvedTitle = string.IsNullOrWhiteSpace(Title)
            ? Path.GetFileNameWithoutExtension(ImportFilePath.Trim())
            : Title.Trim();
        if (string.IsNullOrWhiteSpace(Version))
        {
            StatusMessage = "版本不能为空。";
            return;
        }

        IsImporting = true;
        ImportProgress = 0;
        ImportStageText = "准备导入…";
        _operationCts?.Dispose();
        _operationCts = new CancellationTokenSource();
        var progress = new Progress<KnowledgeQaIngestProgress>(p =>
        {
            ImportProgress = p.Percent;
            ImportStageText = $"{p.Message} ({p.Percent}%)";
        });

        try
        {
            var request = new KnowledgeQaImportRequest(
                ImportFilePath.Trim(),
                resolvedTitle,
                string.IsNullOrWhiteSpace(ModuleName) ? null : ModuleName.Trim(),
                string.IsNullOrWhiteSpace(DocType) ? null : DocType.Trim(),
                Version.Trim(),
                ReplaceExistingVersion: false);
            try
            {
                var info = await _ingestor.ImportAsync(request, progress, _operationCts.Token);
                StatusMessage = $"已导入并进入检索：《{info.Title}》v{info.Version}";
            }
            catch (KnowledgeQaVersionConflictException conflict)
            {
                var confirmed = await _dialogService.ConfirmAsync("替换文档版本", conflict.Message);
                if (!confirmed)
                {
                    StatusMessage = "已取消导入：存在同一文档的另一个版本。";
                    return;
                }

                var info = await _ingestor.ImportAsync(request with { ReplaceExistingVersion = true }, progress, _operationCts.Token);
                StatusMessage = $"已导入新版本：《{info.Title}》v{info.Version}，旧版本已归档。";
            }
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "导入已取消。";
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "导入文档失败");
            StatusMessage = ex.Message;
        }
        finally
        {
            IsImporting = false;
            ImportStageText = string.Empty;
            _operationCts?.Dispose();
            _operationCts = null;
            RefreshDocuments();
        }
    }

    private bool CanCancelImport() => IsImporting;

    [RelayCommand(CanExecute = nameof(CanCancelImport))]
    private void CancelImport()
    {
        _operationCts?.Cancel();
        ImportStageText = "正在取消…";
    }

    private bool CanCancelOperation() => IsImporting || IsReprocessing;

    [RelayCommand(CanExecute = nameof(CanCancelOperation))]
    private void CancelOperation()
    {
        _operationCts?.Cancel();
        ImportStageText = "正在取消…";
    }

    private bool CanReprocessSelected() => !IsBusy && SelectedCount > 0;

    [RelayCommand(CanExecute = nameof(CanReprocessSelected))]
    private async Task ReprocessSelectedAsync()
    {
        StatusMessage = string.Empty;
        if (IsBusy)
        {
            return;
        }

        var selectedItems = Documents.Where(item => item.IsSelected).ToList();
        if (selectedItems.Count == 0)
        {
            return;
        }

        var ineligible = selectedItems.Where(item => !item.HasSourceFile).ToList();
        if (ineligible.Count > 0)
        {
            StatusMessage = $"以下文档缺少源文件，无法重新处理：{string.Join("、", ineligible.Select(item => $"《{item.Title}》"))}";
            return;
        }

        var preview = selectedItems.Take(5)
            .Select(item => $"《{item.Title}》v{item.Version}")
            .ToList();
        var confirmMessage = selectedItems.Count == 1
            ? $"确定重新处理{preview[0]}？\n\n将使用当前解析与模型配置重新解析源文件并重建索引，可能调用模型且耗时较长。\n处理失败时会保留原有可用索引，不会影响现有检索。"
            : $"确定重新处理所选的 {selectedItems.Count} 篇文档？\n\n{string.Join("\n", preview)}\n" +
              (selectedItems.Count > preview.Count ? $"… 等 {selectedItems.Count} 篇\n" : string.Empty) +
              "\n将逐篇重新解析源文件并重建索引，可能调用模型且耗时较长。\n处理失败时会保留原有可用索引，不会影响现有检索。";

        if (!await _dialogService.ConfirmAsync("重新处理文档", confirmMessage))
        {
            return;
        }

        var snapshot = selectedItems
            .Select(item => new DocReprocessTarget(item.DocId, item.Title, item.Version))
            .ToList();

        IsReprocessing = true;
        ImportProgress = 0;
        ImportStageText = "准备重新处理…";
        _operationCts?.Dispose();
        _operationCts = new CancellationTokenSource();
        var token = _operationCts.Token;
        var succeeded = new List<string>();
        var failed = new List<(string Title, string Error)>();
        var cancelled = false;

        try
        {
            for (var i = 0; i < snapshot.Count; i++)
            {
                if (token.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }

                var target = snapshot[i];
                var item = Documents.FirstOrDefault(doc =>
                    string.Equals(doc.DocId, target.DocId, StringComparison.Ordinal));
                if (item is not null)
                {
                    item.IsProcessing = true;
                }

                var index = i;
                var total = snapshot.Count;
                ImportProgress = (int)(index * 100.0 / total);
                ImportStageText = $"正在重新处理 {index + 1}/{total} · 《{target.Title}》…";
                var progress = new Progress<KnowledgeQaIngestProgress>(p =>
                {
                    ImportProgress = (int)(((index + p.Percent / 100.0) / total) * 100);
                    ImportStageText =
                        $"正在重新处理 {index + 1}/{total} · 《{target.Title}》 · {p.Message} ({p.Percent}%)";
                });

                try
                {
                    await _ingestor.ReprocessAsync(target.DocId, progress, token);
                    succeeded.Add(target.Title);
                    ImportProgress = (int)((index + 1) * 100.0 / total);
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                    break;
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "重新处理文档失败：{DocId}", target.DocId);
                    failed.Add((target.Title, ex.Message));
                    ImportProgress = (int)((index + 1) * 100.0 / total);
                }
                finally
                {
                    if (item is not null)
                    {
                        item.IsProcessing = false;
                    }
                }
            }
        }
        finally
        {
            IsReprocessing = false;
            ImportStageText = string.Empty;
            _operationCts?.Dispose();
            _operationCts = null;
            RefreshDocuments();

            if (cancelled)
            {
                var remaining = Math.Max(0, snapshot.Count - succeeded.Count - failed.Count);
                StatusMessage =
                    $"已取消重新处理：已完成 {succeeded.Count} 篇，失败 {failed.Count} 篇，剩余 {remaining} 篇未处理。";
            }
            else if (failed.Count > 0)
            {
                var failedPreview = failed.Take(5)
                    .Select(failure => $"《{failure.Title}》：{failure.Error}");
                StatusMessage =
                    $"重新处理完成：成功 {succeeded.Count} 篇，失败 {failed.Count} 篇。\n{string.Join("\n", failedPreview)}" +
                    (failed.Count > 5 ? $"\n… 等 {failed.Count} 篇失败" : string.Empty);
            }
            else
            {
                StatusMessage = $"重新处理完成：成功 {succeeded.Count} 篇。";
            }
        }
    }

    private sealed record DocReprocessTarget(string DocId, string Title, string Version);

    private bool CanReindex() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanReindex))]
    private async Task ReindexAsync()
    {
        IsReindexing = true;
        StatusMessage = "正在重建索引…";
        var progress = new Progress<KnowledgeQaIngestProgress>(p => StatusMessage = p.Message);
        try
        {
            await _library.ReindexAsync(progress, CancellationToken.None);
            StatusMessage = "索引重建完成。";
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "重建索引失败");
            StatusMessage = $"索引重建失败：{ex.Message}";
        }
        finally
        {
            IsReindexing = false;
            RefreshDocuments();
        }
    }

    [RelayCommand]
    private async Task ToggleEnabledAsync(KnowledgeDocumentItemViewModel? item)
    {
        if (item is null || IsBusy || item.IsProcessing)
        {
            return;
        }

        var enabled = !item.Info.IsEnabled;
        try
        {
            await _library.SetEnabledAsync(item.DocId, enabled, CancellationToken.None);
            StatusMessage = enabled
                ? $"已启用《{item.Title}》，重新参与检索。"
                : $"已禁用《{item.Title}》，不再参与检索。";
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "切换文档启用状态失败");
            StatusMessage = $"操作失败：{ex.Message}";
        }
        finally
        {
            RefreshDocuments();
        }
    }

    [RelayCommand]
    private async Task DeleteAsync(KnowledgeDocumentItemViewModel? item)
    {
        if (item is null || IsBusy || item.IsProcessing)
        {
            return;
        }

        var confirmed = await _dialogService.ConfirmAsync(
            "删除文档",
            $"确定从知识库删除《{item.Title}》v{item.Version}？\n\n删除后该文档不再参与检索，旧会话中的来源元数据保留。");
        if (!confirmed)
        {
            return;
        }

        try
        {
            await _library.DeleteAsync(item.DocId, CancellationToken.None);
            StatusMessage = $"已删除《{item.Title}》。";
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "删除文档失败");
            StatusMessage = $"删除失败：{ex.Message}";
        }
        finally
        {
            RefreshDocuments();
        }
    }
}
