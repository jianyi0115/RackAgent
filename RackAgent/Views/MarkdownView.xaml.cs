using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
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

    public IEnumerable<KnowledgeQaSource>? Sources
    {
        get => (IEnumerable<KnowledgeQaSource>?)GetValue(SourcesProperty);
        set => SetValue(SourcesProperty, value);
    }

    private static void OnContentChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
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
        var resolver = new KnowledgeQaImageResolver(Sources);
        Viewer.Document = MarkdownFlowDocumentRenderer.Render(Markdown ?? string.Empty, resolver.Resolve);
    }
}
