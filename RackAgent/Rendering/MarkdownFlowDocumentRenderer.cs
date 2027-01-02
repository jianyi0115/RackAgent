using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Navigation;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using MdBlock = Markdig.Syntax.Block;
using MdInline = Markdig.Syntax.Inlines.Inline;
using WpfList = System.Windows.Documents.List;

namespace RackAgent.Rendering;

/// <summary>Markdown 图片解析结果。Source 为 null 时显示 Placeholder。</summary>
public sealed record MarkdownImage(
    ImageSource? Source,
    string? ToolTip = null,
    string? OpenPath = null,
    string? Placeholder = null,
    Action<string>? OpenAction = null);

public static class MarkdownFlowDocumentRenderer
{
    private static readonly FontFamily BodyFont = new("Segoe UI");
    private static readonly FontFamily MonoFont = new("Consolas");
    private static readonly Brush DefaultForeground = ToBrush("#0F172A");
    private static readonly Brush CodeBackground = ToBrush("#F1F5F9");
    private static readonly Brush InlineCodeBackground = ToBrush("#E2E8F0");
    private static readonly Brush QuoteBorder = ToBrush("#CBD5E1");
    private static readonly Brush MutedForeground = ToBrush("#64748B");

    public static FlowDocument Render(string markdown, Func<string, string?, MarkdownImage?>? imageResolver = null)
    {
        try
        {
            var source = markdown ?? string.Empty;
            var parsed = Markdown.Parse(source);
            var doc = CreateDocument();
            var sourceLines = source.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            RenderBlocks(parsed, doc.Blocks, imageResolver, sourceLines);
            return doc;
        }
        catch
        {
            var fallback = CreateDocument();
            fallback.Blocks.Add(new Paragraph(new Run(markdown ?? string.Empty))
            {
                Margin = new Thickness(0, 0, 0, 6)
            });
            return fallback;
        }
    }

    private static FlowDocument CreateDocument()
    {
        return new FlowDocument
        {
            PagePadding = new Thickness(0),
            ColumnWidth = double.PositiveInfinity,
            FontFamily = BodyFont,
            FontSize = 14,
            Foreground = DefaultForeground,
            Background = Brushes.Transparent
        };
    }

    private static void RenderBlocks(
        IEnumerable<MdBlock> blocks,
        BlockCollection target,
        Func<string, string?, MarkdownImage?>? imageResolver,
        IReadOnlyList<string> sourceLines)
    {
        foreach (var block in blocks)
        {
            try
            {
                RenderBlock(block, target, imageResolver, sourceLines);
            }
            catch
            {
            }
        }
    }

    private static void RenderBlock(
        MdBlock block,
        BlockCollection target,
        Func<string, string?, MarkdownImage?>? imageResolver,
        IReadOnlyList<string> sourceLines)
    {
        switch (block)
        {
            case ParagraphBlock paragraph:
                RenderParagraph(paragraph, target, imageResolver);
                break;
            case HeadingBlock heading:
                RenderHeading(heading, target, imageResolver);
                break;
            case ListBlock list:
                RenderList(list, target, imageResolver, sourceLines);
                break;
            case CodeBlock code:
                RenderCode(code, target);
                break;
            case QuoteBlock quote:
                RenderQuote(quote, target, imageResolver, sourceLines);
                break;
            case ThematicBreakBlock _:
                RenderThematicBreak(target);
                break;
            case HtmlBlock html:
                RenderHtml(html, target);
                break;
            default:
                RenderFallbackBlock(block, target, imageResolver, sourceLines);
                break;
        }
    }

    private static void RenderParagraph(ParagraphBlock block, BlockCollection target, Func<string, string?, MarkdownImage?>? imageResolver)
    {
        var paragraph = new Paragraph
        {
            Margin = new Thickness(0, 0, 0, 6)
        };

        if (block.Inline is not null)
        {
            RenderInlines(block.Inline, paragraph.Inlines, imageResolver);
        }
        else
        {
            paragraph.Inlines.Add(new Run(GetLines(block)));
        }

        target.Add(paragraph);
    }

    private static void RenderHeading(HeadingBlock block, BlockCollection target, Func<string, string?, MarkdownImage?>? imageResolver)
    {
        var size = block.Level switch
        {
            1 => 24d,
            2 => 21d,
            3 => 18d,
            4 => 16d,
            _ => 14d
        };

        var paragraph = new Paragraph
        {
            FontWeight = FontWeights.Bold,
            FontSize = size,
            Margin = new Thickness(0, block.Level <= 2 ? 12 : 10, 0, 6)
        };

        if (block.Inline is not null)
        {
            RenderInlines(block.Inline, paragraph.Inlines, imageResolver);
        }
        else
        {
            paragraph.Inlines.Add(new Run(GetLines(block)));
        }

        target.Add(paragraph);
    }

    private static void RenderList(
        ListBlock block,
        BlockCollection target,
        Func<string, string?, MarkdownImage?>? imageResolver,
        IReadOnlyList<string> sourceLines)
    {
        if (block.IsOrdered)
        {
            RenderOrderedList(block, target, imageResolver, sourceLines);
            return;
        }

        var list = new WpfList
        {
            MarkerStyle = TextMarkerStyle.Disc,
            Margin = new Thickness(0, 0, 0, 6),
            Padding = new Thickness(20, 0, 0, 0)
        };

        foreach (var child in block)
        {
            if (child is ListItemBlock item)
            {
                var listItem = new ListItem();
                RenderBlocks(item, listItem.Blocks, imageResolver, sourceLines);
                list.ListItems.Add(listItem);
            }
        }

        target.Add(list);
    }

    private static void RenderOrderedList(
        ListBlock block,
        BlockCollection target,
        Func<string, string?, MarkdownImage?>? imageResolver,
        IReadOnlyList<string> sourceLines)
    {
        // 模型输出中本身已经带有步骤编号（例如 PDF 原文的 10. / 11. / 13.）。
        // 不能交给 WPF List 重新编号，否则会出现 13 变成 3、10 变成 0 等错位；
        // 这里直接从 Markdown 源行提取原始编号，并作为普通正文前缀渲染。
        var fallbackStart = int.TryParse(block.OrderedStart, out var parsedStart) && parsedStart > 0
            ? parsedStart
            : 1;
        var itemIndex = 0;
        foreach (var child in block)
        {
            if (child is not ListItemBlock item)
            {
                continue;
            }

            var marker = ExtractOrderedMarker(item, fallbackStart + itemIndex, sourceLines);
            itemIndex++;
            var section = new Section
            {
                Margin = new Thickness(0, 0, 0, 2)
            };
            RenderBlocks(item, section.Blocks, imageResolver, sourceLines);
            if (section.Blocks.FirstBlock is Paragraph firstParagraph)
            {
                firstParagraph.Inlines.InsertBefore(
                    firstParagraph.Inlines.FirstInline,
                    new Run(marker + " "));
                firstParagraph.Margin = new Thickness(20, 0, 0, 4);
                firstParagraph.TextIndent = -20;
            }
            else
            {
                var markerParagraph = new Paragraph(new Run(marker + " "))
                {
                    Margin = new Thickness(20, 0, 0, 4),
                    TextIndent = -20
                };
                if (section.Blocks.FirstBlock is not null)
                {
                    section.Blocks.InsertBefore(section.Blocks.FirstBlock, markerParagraph);
                }
                else
                {
                    section.Blocks.Add(markerParagraph);
                }
            }

            target.Add(section);
        }
    }

    private static string ExtractOrderedMarker(
        ListItemBlock item,
        int fallbackNumber,
        IReadOnlyList<string> sourceLines)
    {
        if (item.Line >= 0 && item.Line < sourceLines.Count)
        {
            var match = Regex.Match(sourceLines[item.Line], @"^\s*(\d+)([.)])(?:\s+|$)");
            if (match.Success)
            {
                return match.Groups[1].Value + match.Groups[2].Value;
            }
        }

        return $"{fallbackNumber}.";
    }

    private static void RenderCode(CodeBlock block, BlockCollection target)
    {
        var paragraph = new Paragraph(new Run(GetLines(block)))
        {
            FontFamily = MonoFont,
            FontSize = 13,
            Background = CodeBackground,
            Padding = new Thickness(8),
            Margin = new Thickness(0, 4, 0, 8)
        };

        target.Add(paragraph);
    }

    private static void RenderQuote(
        QuoteBlock block,
        BlockCollection target,
        Func<string, string?, MarkdownImage?>? imageResolver,
        IReadOnlyList<string> sourceLines)
    {
        var section = new Section
        {
            BorderThickness = new Thickness(3, 0, 0, 0),
            BorderBrush = QuoteBorder,
            Padding = new Thickness(10, 0, 0, 0),
            Margin = new Thickness(0, 4, 0, 8)
        };

        RenderBlocks(block, section.Blocks, imageResolver, sourceLines);
        target.Add(section);
    }

    private static void RenderThematicBreak(BlockCollection target)
    {
        var paragraph = new Paragraph(new Run(" "))
        {
            FontSize = 1,
            BorderBrush = QuoteBorder,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Margin = new Thickness(0, 8, 0, 8)
        };

        target.Add(paragraph);
    }

    private static void RenderHtml(HtmlBlock block, BlockCollection target)
    {
        var paragraph = new Paragraph(new Run(GetLines(block)))
        {
            FontFamily = MonoFont,
            FontSize = 13,
            Foreground = MutedForeground,
            Margin = new Thickness(0, 4, 0, 8)
        };

        target.Add(paragraph);
    }

    private static void RenderFallbackBlock(
        MdBlock block,
        BlockCollection target,
        Func<string, string?, MarkdownImage?>? imageResolver,
        IReadOnlyList<string> sourceLines)
    {
        if (block is ContainerBlock container)
        {
            RenderBlocks(container, target, imageResolver, sourceLines);
            return;
        }

        if (block is LeafBlock leaf)
        {
            var paragraph = new Paragraph
            {
                Margin = new Thickness(0, 0, 0, 6)
            };

            if (leaf.Inline is not null)
            {
                RenderInlines(leaf.Inline, paragraph.Inlines, imageResolver);
            }
            else
            {
                paragraph.Inlines.Add(new Run(GetLines(leaf)));
            }

            target.Add(paragraph);
        }
    }

    private static void RenderInlines(ContainerInline container, InlineCollection target, Func<string, string?, MarkdownImage?>? imageResolver)
    {
        var inlines = container.ToList();
        for (var i = 0; i < inlines.Count; i++)
        {
            var inline = inlines[i];
            try
            {
                // 图片单独占一行时（常见于模型输出紧跟在列表项/正文下一行），
                // Markdown 软换行默认会渲染成空格，导致图片紧贴在上一段文字后面。
                // 这里对紧邻图片的换行强制渲染为 LineBreak，让图片出现在新行。
                if (inline is LineBreakInline lineBreak &&
                    IsAdjacentToImage(inlines, i))
                {
                    target.Add(new LineBreak());
                    continue;
                }

                RenderInline(inline, target, imageResolver);
            }
            catch
            {
            }
        }
    }

    private static bool IsAdjacentToImage(IReadOnlyList<MdInline> inlines, int lineBreakIndex)
    {
        static bool IsImage(MdInline inline) => inline is LinkInline { IsImage: true };

        for (var i = lineBreakIndex - 1; i >= 0; i--)
        {
            if (inlines[i] is LiteralInline literal &&
                string.IsNullOrWhiteSpace(literal.Content.ToString()))
            {
                continue;
            }

            if (IsImage(inlines[i]))
            {
                return true;
            }

            break;
        }

        for (var i = lineBreakIndex + 1; i < inlines.Count; i++)
        {
            if (inlines[i] is LiteralInline literal &&
                string.IsNullOrWhiteSpace(literal.Content.ToString()))
            {
                continue;
            }

            if (IsImage(inlines[i]))
            {
                return true;
            }

            break;
        }

        return false;
    }

    private static void RenderInline(MdInline inline, InlineCollection target, Func<string, string?, MarkdownImage?>? imageResolver)
    {
        switch (inline)
        {
            case LiteralInline literal:
                target.Add(new Run(literal.Content.ToString()));
                break;
            case CodeInline code:
                target.Add(new Run(code.Content)
                {
                    FontFamily = MonoFont,
                    Background = InlineCodeBackground
                });
                break;
            case EmphasisInline emphasis:
                RenderEmphasis(emphasis, target, imageResolver);
                break;
            case LinkInline link:
                RenderLink(link, target, imageResolver);
                break;
            case AutolinkInline autolink:
                RenderAutolink(autolink, target);
                break;
            case LineBreakInline lineBreak:
                target.Add(lineBreak.IsHard ? new LineBreak() : new Run(" "));
                break;
            case HtmlInline html:
                target.Add(new Run(html.Tag.ToString()));
                break;
            case HtmlEntityInline entity:
                target.Add(new Run(entity.Transcoded.ToString()));
                break;
            case ContainerInline container:
                var span = new Span();
                RenderInlines(container, span.Inlines, imageResolver);
                target.Add(span);
                break;
            default:
                target.Add(new Run(inline.ToString()));
                break;
        }
    }

    private static void RenderEmphasis(EmphasisInline emphasis, InlineCollection target, Func<string, string?, MarkdownImage?>? imageResolver)
    {
        if (emphasis.DelimiterChar is not ('*' or '_'))
        {
            var plain = new Span();
            RenderInlines(emphasis, plain.Inlines, imageResolver);
            target.Add(plain);
            return;
        }

        if (emphasis.DelimiterCount >= 3)
        {
            var bold = new Bold();
            var italic = new Italic();
            RenderInlines(emphasis, italic.Inlines, imageResolver);
            bold.Inlines.Add(italic);
            target.Add(bold);
        }
        else if (emphasis.DelimiterCount == 2)
        {
            var bold = new Bold();
            RenderInlines(emphasis, bold.Inlines, imageResolver);
            target.Add(bold);
        }
        else
        {
            var italic = new Italic();
            RenderInlines(emphasis, italic.Inlines, imageResolver);
            target.Add(italic);
        }
    }

    private static void RenderLink(LinkInline link, InlineCollection target, Func<string, string?, MarkdownImage?>? imageResolver)
    {
        if (link.IsImage)
        {
            var altText = ExtractInlineText(link);
            var resolved = imageResolver?.Invoke(link.Url ?? string.Empty, altText);
            if (resolved is not null)
            {
                if (resolved.Source is not null)
                {
                    target.Add(new InlineUIContainer(CreateImageElement(resolved, altText))
                    {
                        BaselineAlignment = BaselineAlignment.Bottom,
                    });
                }
                else
                {
                    target.Add(new Run(resolved.Placeholder ?? "原图已不可用")
                    {
                        Foreground = MutedForeground,
                    });
                }

                return;
            }

            target.Add(new Run(string.IsNullOrWhiteSpace(altText) ? "[图片]" : $"[图片：{altText}]")
            {
                Foreground = MutedForeground,
            });
            return;
        }

        var hyperlink = new Hyperlink();

        if (!string.IsNullOrWhiteSpace(link.Url)
            && Uri.TryCreate(link.Url, UriKind.RelativeOrAbsolute, out var uri))
        {
            hyperlink.NavigateUri = uri;
        }

        hyperlink.RequestNavigate += OnRequestNavigate;
        RenderInlines(link, hyperlink.Inlines, imageResolver);
        target.Add(hyperlink);
    }

    private static Image CreateImageElement(MarkdownImage resolved, string altText)
    {
        var image = new Image
        {
            Source = resolved.Source,
            MaxWidth = 520,
            MaxHeight = 420,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Cursor = Cursors.Hand,
            ToolTip = string.IsNullOrWhiteSpace(resolved.ToolTip) ? altText : resolved.ToolTip,
            Margin = new Thickness(0, 4, 0, 4),
        };

        if (!string.IsNullOrWhiteSpace(resolved.OpenPath) || resolved.OpenAction is not null)
        {
            var openPath = resolved.OpenPath ?? string.Empty;
            var openAction = resolved.OpenAction;
            image.MouseLeftButtonUp += (_, e) =>
            {
                try
                {
                    if (openAction is not null)
                    {
                        openAction(openPath);
                    }
                    else
                    {
                        Process.Start(new ProcessStartInfo(openPath) { UseShellExecute = true });
                    }
                }
                catch
                {
                }
                finally
                {
                    e.Handled = true;
                }
            };
        }

        return image;
    }

    private static string ExtractInlineText(ContainerInline container)
    {
        var builder = new StringBuilder();
        AppendInlineText(container, builder);
        return builder.ToString().Trim();
    }

    private static void AppendInlineText(ContainerInline container, StringBuilder builder)
    {
        foreach (var inline in container)
        {
            switch (inline)
            {
                case LiteralInline literal:
                    builder.Append(literal.Content.ToString());
                    break;
                case CodeInline code:
                    builder.Append(code.Content);
                    break;
                case HtmlEntityInline entity:
                    builder.Append(entity.Transcoded.ToString());
                    break;
                case LineBreakInline:
                    builder.Append(' ');
                    break;
                case ContainerInline child:
                    AppendInlineText(child, builder);
                    break;
            }
        }
    }

    private static void RenderAutolink(AutolinkInline autolink, InlineCollection target)
    {
        var hyperlink = new Hyperlink();

        if (!string.IsNullOrWhiteSpace(autolink.Url)
            && Uri.TryCreate(autolink.Url, UriKind.RelativeOrAbsolute, out var uri))
        {
            hyperlink.NavigateUri = uri;
        }

        hyperlink.RequestNavigate += OnRequestNavigate;
        hyperlink.Inlines.Add(new Run(autolink.Url ?? string.Empty));
        target.Add(hyperlink);
    }

    private static void OnRequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        try
        {
            var uri = e.Uri;
            if (uri is not null)
            {
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            }
        }
        catch
        {
        }
        finally
        {
            e.Handled = true;
        }
    }

    private static string GetLines(LeafBlock block)
    {
        var builder = new StringBuilder();
        var lines = block.Lines;

        for (var i = 0; i < lines.Count; i++)
        {
            if (i > 0)
            {
                builder.Append('\n');
            }

            builder.Append(lines.Lines[i].ToString());
        }

        return builder.ToString();
    }

    private static Brush ToBrush(string hex)
    {
        return (Brush)new BrushConverter().ConvertFromString(hex)!;
    }
}
