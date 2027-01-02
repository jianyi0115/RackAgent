using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Xml;
using ICSharpCode.AvalonEdit.Folding;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Highlighting.Xshd;

namespace RackAgent.Controls;

/// <summary>基于 AvalonEdit 的只读 JSON 查看器：语法高亮、自动折叠、全部展开/折叠、原生复制。</summary>
public partial class JsonViewer : UserControl
{
    public static readonly DependencyProperty JsonProperty = DependencyProperty.Register(
        nameof(Json),
        typeof(string),
        typeof(JsonViewer),
        new PropertyMetadata(string.Empty, OnJsonChanged));

    private static readonly System.Reflection.MethodInfo? IsFoldedSetter = typeof(FoldingSection)
        .GetProperty("IsFolded", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
        ?.GetSetMethod(nonPublic: true);

    private static IHighlightingDefinition? _cachedHighlighting;
    private FoldingManager? _foldingManager;
    private readonly JsonFoldingStrategy _foldingStrategy = new();
    private bool _initialized;

    public JsonViewer()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        JsonEditor.TextChanged += OnEditorTextChanged;
    }

    public string? Json
    {
        get => (string?)GetValue(JsonProperty);
        set => SetValue(JsonProperty, value);
    }

    private static void OnJsonChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is JsonViewer viewer)
        {
            viewer.SetJsonText(e.NewValue as string);
        }
    }

    private void SetJsonText(string? json)
    {
        var text = json ?? string.Empty;
        if (!string.Equals(JsonEditor.Text, text, StringComparison.Ordinal))
        {
            JsonEditor.Text = text;
        }
        else if (_initialized && _foldingManager is not null)
        {
            UpdateFoldings();
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_initialized)
        {
            UpdateFoldings();
            return;
        }

        _initialized = true;
        LoadJsonHighlighting();
        _foldingManager = FoldingManager.Install(JsonEditor.TextArea);
        SetJsonText(Json);
        UpdateFoldings();
    }

    private void OnEditorTextChanged(object? sender, EventArgs e)
    {
        if (_initialized && _foldingManager is not null)
        {
            UpdateFoldings();
        }
    }

    private void UpdateFoldings()
    {
        if (_foldingManager is null)
        {
            return;
        }

        _foldingStrategy.UpdateFoldings(_foldingManager, JsonEditor.Document);
    }

    /// <summary>全部展开。</summary>
    public void ExpandAll() => SetAllFoldings(false);

    /// <summary>折叠对象节点；数组不整体折叠，数组内对象元素逐个折叠。</summary>
    public void CollapseAll() => SetAllFoldings(true);

    private void ExpandAll_Click(object sender, RoutedEventArgs e) => ExpandAll();

    private void CollapseAll_Click(object sender, RoutedEventArgs e) => CollapseAll();

    private void SetAllFoldings(bool folded)
    {
        if (_foldingManager is null)
        {
            return;
        }

        UpdateFoldings();
        if (!folded)
        {
            SetSectionFolded(_foldingManager.AllFoldings, _ => false);
            return;
        }

        var targetOffsets = _foldingStrategy
            .CreateCollapseFoldings(JsonEditor.Document)
            .Select(f => f.StartOffset)
            .ToHashSet();
        SetSectionFolded(_foldingManager.AllFoldings, section => targetOffsets.Contains(section.StartOffset));
    }

    private static void SetSectionFolded(IEnumerable<FoldingSection> sections, Func<FoldingSection, bool> shouldFold)
    {
        foreach (var section in sections)
        {
            var target = shouldFold(section);
            try
            {
                if (IsFoldedSetter is not null)
                {
                    IsFoldedSetter.Invoke(section, new object[] { target });
                }
                else
                {
                    // 极端情况下回退到公开 API（仅能保证全部展开）。
                    typeof(FoldingSection)
                        .GetProperty("IsFolded", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                        ?.SetValue(section, target);
                }
            }
            catch
            {
                // 单个折叠区域刷新失败不影响 JSON 查看。
            }
        }
    }

    private void LoadJsonHighlighting()
    {
        if (_cachedHighlighting is not null)
        {
            JsonEditor.SyntaxHighlighting = _cachedHighlighting;
            return;
        }

        try
        {
            using var stream = Assembly.GetExecutingAssembly()
                .GetManifestResourceStream("RackAgent.Resources.Json.xshd");
            if (stream is null)
            {
                return;
            }

            using var reader = XmlReader.Create(stream);
            _cachedHighlighting = HighlightingLoader.Load(reader, HighlightingManager.Instance);
            JsonEditor.SyntaxHighlighting = _cachedHighlighting;
        }
        catch
        {
            // 高亮资源损坏时仍保持只读文本查看可用。
        }
    }
}
