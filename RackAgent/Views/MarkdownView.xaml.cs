using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using RackAgent.Rendering;

namespace RackAgent.Views;

public partial class MarkdownView : UserControl
{
    public static readonly DependencyProperty MarkdownProperty =
        DependencyProperty.Register(
            nameof(Markdown),
            typeof(string),
            typeof(MarkdownView),
            new PropertyMetadata(string.Empty, OnMarkdownChanged));

    private readonly DispatcherTimer _timer;

    public MarkdownView()
    {
        _timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(100)
        };
        _timer.Tick += OnTimerTick;

        InitializeComponent();

        Loaded += (_, _) => RenderNow();
        Unloaded += (_, _) => _timer.Stop();

        RenderNow();
    }

    public string Markdown
    {
        get => (string)GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    private static void OnMarkdownChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MarkdownView view)
        {
            view._timer.Stop();
            view._timer.Start();
        }
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        _timer.Stop();
        RenderNow();
    }

    private void RenderNow()
    {
        Viewer.Document = MarkdownFlowDocumentRenderer.Render(Markdown ?? string.Empty);
    }
}
