#nullable enable

using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using RackAgent.KnowledgeQa;
using RackAgent.Models;
using RackAgent.Services;
using RackAgent.ViewModels;

namespace RackAgent.Views;

public partial class MainWindow : Window
{
    /// <summary>侧栏展开时的最小宽度（设计 §6：860）。</summary>
    private const double ExpandedMinWidth = 860;

    /// <summary>侧栏收起后允许缩回 720。</summary>
    private const double CollapsedMinWidth = 720;

    private readonly MainViewModel _viewModel;
    private readonly IDialogService _dialogService;
    private readonly DispatcherTimer _statusTimer;

    /// <summary>当前已订阅 <see cref="INotifyPropertyChanged.PropertyChanged"/> 的 DataContext。</summary>
    private INotifyPropertyChanged? _observedDataContext;

    /// <summary>是否跟随流式输出自动滚动到底部；用户向上滚动后暂停，回到底部恢复。</summary>
    private bool _autoScroll = true;

    public MainWindow(MainViewModel viewModel, IDialogService dialogService)
    {
        InitializeComponent();

        _viewModel = viewModel;
        _dialogService = dialogService;

        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _statusTimer.Tick += (_, _) =>
        {
            _statusTimer.Stop();
            _viewModel.StatusText = string.Empty;
        };

        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;

        DataContext = viewModel;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_viewModel.Messages is INotifyCollectionChanged collection)
        {
            collection.CollectionChanged += OnMessagesCollectionChanged;
        }

        _viewModel.ContentUpdated += (_, _) => ScrollToEnd();

        // 挂在窗口层并使用 handledEventsToo，避免消息区内部控件把滚轮事件标记为已处理后收不到。
        AddHandler(
            Mouse.PreviewMouseWheelEvent,
            new MouseWheelEventHandler(OnWindowPreviewMouseWheel),
            handledEventsToo: true);

        ScrollToEnd();
    }

    private void OnMessagesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            _autoScroll = true;
        }
        else if (e.Action == NotifyCollectionChangedAction.Add &&
                 _viewModel.Messages.Count > 0 &&
                 _viewModel.Messages[^1].Kind == ChatMessageKind.User)
        {
            // 发送新问题后重新恢复跟随到底部。
            _autoScroll = true;
        }

        ScrollToEnd();
    }

    private void OnWindowPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!IsPointInMessagesScroll(e.GetPosition(MessagesScroll)))
        {
            return;
        }

        if (e.Delta > 0)
        {
            // 用户向上滚动：暂停自动滚动。
            _autoScroll = false;
        }
        else if (e.Delta < 0)
        {
            // 滚动动作在本事件处理完成后生效，再检查是否已滑到底部；
            // 回到底部后恢复自动滚动。
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (IsNearBottom())
                {
                    _autoScroll = true;
                }
            }), DispatcherPriority.Input);
        }
    }

    private bool IsPointInMessagesScroll(Point position) =>
        position.X >= 0 &&
        position.Y >= 0 &&
        position.X <= MessagesScroll.ActualWidth &&
        position.Y <= MessagesScroll.ActualHeight;

    private bool IsNearBottom() =>
        MessagesScroll.VerticalOffset + MessagesScroll.ViewportHeight >= MessagesScroll.ExtentHeight - 2;

    /// <summary>流式输出且正在自动跟随滚动时，禁止打开图片与参考文档。</summary>
    internal bool IsAutoScrolling => _viewModel.IsBusy && _autoScroll;

    internal void OpenImage(string path)
    {
        if (IsAutoScrolling || string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (!File.Exists(path))
        {
            _dialogService.ShowError("无法打开图片", "原图已被删除或移动。");
            return;
        }

        try
        {
            var window = new ImageViewerWindow(path)
            {
                Owner = this,
            };
            window.Show();
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("无法打开图片", ex.Message);
        }
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_observedDataContext is not null)
        {
            _observedDataContext.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _observedDataContext = e.NewValue as INotifyPropertyChanged;
        if (_observedDataContext is not null)
        {
            _observedDataContext.PropertyChanged += OnViewModelPropertyChanged;
        }

        UpdateMinWidth();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 空属性名表示「所有属性都变了」。
        if (string.IsNullOrEmpty(e.PropertyName)
            || e.PropertyName == nameof(MainViewModel.IsSidebarCollapsed))
        {
            UpdateMinWidth();
        }

        if (string.IsNullOrEmpty(e.PropertyName)
            || e.PropertyName == nameof(MainViewModel.StatusText))
        {
            _statusTimer.Stop();
            if (!string.IsNullOrWhiteSpace(_viewModel.StatusText))
            {
                _statusTimer.Start();
            }
        }
    }

    /// <summary>侧栏展开 860，收起后允许缩到 720（设计 §6）。</summary>
    private void UpdateMinWidth()
    {
        MinWidth = _viewModel.IsSidebarCollapsed ? CollapsedMinWidth : ExpandedMinWidth;
    }

    private async void RenameConversation_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ConversationItemViewModel item } || _viewModel.IsBusy)
        {
            return;
        }

        var title = await _dialogService.PromptAsync("重命名会话", "请输入新的会话标题：", item.Title);
        if (title is null)
        {
            return;
        }

        title = title.Trim();
        if (title.Length == 0 || string.Equals(title, item.Title, StringComparison.Ordinal))
        {
            return;
        }

        // 视图模型约定：RenameConversationCommand(item) 以 item.Title 的当前值落库，命令内部不弹框。
        item.Title = title;
        if (_viewModel.RenameConversationCommand.CanExecute(item))
        {
            _viewModel.RenameConversationCommand.Execute(item);
        }
    }

    private async void DeleteConversation_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ConversationItemViewModel item } || _viewModel.IsBusy)
        {
            return;
        }

        var confirmed = await _dialogService.ConfirmAsync(
            "删除会话",
            $"确定删除会话「{item.Title}」吗？\n\n会话会移入回收站，可在 30 天内恢复。");

        if (!confirmed)
        {
            return;
        }

        if (_viewModel.DeleteConversationCommand.CanExecute(item))
        {
            _viewModel.DeleteConversationCommand.Execute(item);
        }
    }

    private void ScrollToEnd()
    {
        if (!_autoScroll)
        {
            return;
        }

        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_autoScroll)
            {
                MessagesScroll.ScrollToEnd();
            }
        }), DispatcherPriority.Background);
    }

    private void MessageText_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled)
        {
            return;
        }

        e.Handled = true;
        var forwarded = new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = UIElement.MouseWheelEvent,
            Source = MessagesScroll,
        };
        MessagesScroll.RaiseEvent(forwarded);
    }

    private void QaSource_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (IsAutoScrolling)
        {
            e.Handled = true;
            return;
        }

        if (sender is FrameworkElement { DataContext: KnowledgeQaSource source } &&
            !string.IsNullOrWhiteSpace(source.SourceFile))
        {
            try
            {
                var absolutePath = KnowledgeQaPaths.ToAbsolute(source.SourceFile);
                if (!File.Exists(absolutePath))
                {
                    _dialogService.ShowError("原文档不可用", "原文档已被删除或移动。");
                }
                else
                {
                    Process.Start(new ProcessStartInfo(absolutePath) { UseShellExecute = true });
                }
            }
            catch (Exception ex)
            {
                _dialogService.ShowError("无法打开文档", ex.Message);
            }

            e.Handled = true;
        }
    }

    private void InputBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            return;
        }

        e.Handled = true;
        if (_viewModel.SendCommand.CanExecute(null))
        {
            _viewModel.SendCommand.Execute(null);
        }
    }
}
