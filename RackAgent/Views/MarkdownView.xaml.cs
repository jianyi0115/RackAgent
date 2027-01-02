using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using RackAgent.Models;
using RackAgent.Rendering;

namespace RackAgent.Views;

public partial class MarkdownView : UserControl
{
    public static readonly DependencyProperty MarkdownProperty =
        DependencyProperty.Register(
            nameof(Markdown),
            typeof(string),
            typeof(MarkdownView),
            new PropertyMetadata(string.Empty, OnContentChanged));

    public static readonly DependencyProperty SourcesProperty =
        DependencyProperty.Register(
            nameof(Sources),
            typeof(IEnumerable<KnowledgeQaSource>),
            typeof(MarkdownView),
            new PropertyMetadata(null, OnContentChanged));

    public static readonly DependencyProperty IsStreamingProperty =
        DependencyProperty.Register(
            nameof(IsStreaming),
            typeof(bool),
            typeof(MarkdownView),
            new PropertyMetadata(false, OnStreamingChanged));

    private readonly DispatcherTimer _timer;
    private bool _isDirty;

    public MarkdownView()
    {
        _timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(100)
        };
        _timer.Tick += OnTimerTick;

        InitializeComponent();

        // FlowDocumentScrollViewer 会吞掉滚轮事件，导致鼠标停在回答区域时外层消息列表无法滚动。
        PreviewMouseWheel += OnPreviewMouseWheel;

        // 在 Preview 阶段处理图片点击，避免 FlowDocumentScrollViewer 的文本选择逻辑拦截图片点击。
        AddHandler(
            Mouse.PreviewMouseDownEvent,
            new MouseButtonEventHandler(OnPreviewMouseDown),
            handledEventsToo: true);

        Loaded += (_, _) => RenderNow();
        Unloaded += (_, _) => _timer.Stop();

        ApplyStreamingState();
        RenderNow();
    }

    public string Markdown
    {
        get => (string)GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    public IEnumerable<KnowledgeQaSource>? Sources
    {
        get => (IEnumerable<KnowledgeQaSource>?)GetValue(SourcesProperty);
        set => SetValue(SourcesProperty, value);
    }

    public bool IsStreaming
    {
        get => (bool)GetValue(IsStreamingProperty);
        set => SetValue(IsStreamingProperty, value);
    }

    private static void OnContentChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not MarkdownView view)
        {
            return;
        }

        view._isDirty = true;
        if (!view.IsStreaming)
        {
            // 非流式（历史消息或输出完成）：立即渲染。
            view._timer.Stop();
            view.RenderNow();
            return;
        }

        // 流式阶段节流刷新：定时器已在运行时不重置，保证持续输出时也会按固定间隔刷新，
        // 不会因为 token 不断到来而一直等到输出结束才渲染。
        if (!view._timer.IsEnabled)
        {
            view._timer.Start();
        }
    }

    private static void OnStreamingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MarkdownView view)
        {
            view.ApplyStreamingState();

            if (!view.IsStreaming)
            {
                view._timer.Stop();
                // 输出完成时无条件重渲染一次：Sources 可能刚在流式结束前同步写入，
                // 且集合引用未变时不会再次触发 Sources 的依赖属性变更回调。
                view.RenderNow();
            }
        }
    }

    private void ApplyStreamingState()
    {
        if (Viewer is null)
        {
            return;
        }

        // 流式期间禁止聚焦与文本选择，避免高频重渲染时点击回答区域触发选区/焦点问题。
        Viewer.Focusable = !IsStreaming;
        Viewer.IsSelectionEnabled = !IsStreaming;
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        _timer.Stop();
        if (_isDirty)
        {
            RenderNow();
        }
    }

    private void RenderNow()
    {
        _isDirty = false;
        var resolver = new KnowledgeQaImageResolver(Sources);
        Viewer.Document = MarkdownFlowDocumentRenderer.Render(Markdown ?? string.Empty, resolver.Resolve);
    }

    private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        var hit = VisualTreeHelper.HitTest(Viewer, e.GetPosition(Viewer))?.VisualHit;
        var image = FindAncestorImage(hit) ?? FindAncestorImage(e.OriginalSource as DependencyObject);
        if (image?.Tag is not string path || string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        e.Handled = true;
        OpenImage(path);
    }

    private void OpenImage(string path)
    {
        var mainWindow = Window.GetWindow(this) as MainWindow ?? Application.Current?.MainWindow as MainWindow;
        if (mainWindow is not null)
        {
            mainWindow.OpenImage(path);
            return;
        }

        if (!string.IsNullOrWhiteSpace(path))
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
    }

    private static Image? FindAncestorImage(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is Image image)
            {
                return image;
            }

            if (source is not Visual)
            {
                return null;
            }

            source = VisualTreeHelper.GetParent(source);
        }

        return null;
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        if (Viewer.Document is not null)
        {
            Viewer.Selection.Select(Viewer.Document.ContentStart, Viewer.Document.ContentEnd);
        }

        Viewer.Focus();
        e.Handled = true;
    }

    private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled)
        {
            return;
        }

        var scrollViewer = FindAncestorScrollViewer(this);
        if (scrollViewer is null)
        {
            return;
        }

        e.Handled = true;
        var forwarded = new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = UIElement.MouseWheelEvent,
            Source = scrollViewer,
        };
        scrollViewer.RaiseEvent(forwarded);
    }

    private static ScrollViewer? FindAncestorScrollViewer(DependencyObject start)
    {
        var current = VisualTreeHelper.GetParent(start);
        while (current is not null)
        {
            if (current is ScrollViewer scrollViewer)
            {
                return scrollViewer;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }
}
