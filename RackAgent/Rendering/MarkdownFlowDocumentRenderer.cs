using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Navigation;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using MdBlock = Markdig.Syntax.Block;
using MdInline = Markdig.Syntax.Inlines.Inline;
using WpfList = System.Windows.Documents.List;

namespace RackAgent.Rendering;

public static class MarkdownFlowDocumentRenderer
{
    private static readonly FontFamily BodyFont = new("Segoe UI");
    private static readonly FontFamily MonoFont = new("Consolas");
    private static readonly Brush DefaultForeground = ToBrush("#0F172A");
    private static readonly Brush CodeBackground = ToBrush("#F1F5F9");
    private static readonly Brush InlineCodeBackground = ToBrush("#E2E8F0");
    private static readonly Brush QuoteBorder = ToBrush("#CBD5E1");
    private static readonly Brush MutedForeground = ToBrush("#64748B");

    public static FlowDocument Render(string markdown)
    {
        try
        {
            var parsed = Markdown.Parse(markdown ?? string.Empty);
            var doc = CreateDocument();
            RenderBlocks(parsed, doc.Blocks);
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

    private static void RenderBlocks(IEnumerable<MdBlock> blocks, BlockCollection target)
    {
        foreach (var block in blocks)
        {
            try
            {
                RenderBlock(block, target);
            }
            catch
            {
            }
        }
    }

    private static void RenderBlock(MdBlock block, BlockCollection target)
    {
        switch (block)
        {
            case ParagraphBlock paragraph:
                RenderParagraph(paragraph, target);
                break;
            case HeadingBlock heading:
                RenderHeading(heading, target);
                break;
            case ListBlock list:
                RenderList(list, target);
                break;
            case CodeBlock code:
                RenderCode(code, target);
                break;
            case QuoteBlock quote:
                RenderQuote(quote, target);
                break;
            case ThematicBreakBlock _:
                RenderThematicBreak(target);
                break;
            case HtmlBlock html:
                RenderHtml(html, target);
                break;
            default:
                RenderFallbackBlock(block, target);
                break;
        }
    }

    private static void RenderParagraph(ParagraphBlock block, BlockCollection target)
    {
        var paragraph = new Paragraph
        {
            Margin = new Thickness(0, 0, 0, 6)
        };

        if (block.Inline is not null)
        {
            RenderInlines(block.Inline, paragraph.Inlines);
        }
        else
        {
            paragraph.Inlines.Add(new Run(GetLines(block)));
        }

        target.Add(paragraph);
    }

    private static void RenderHeading(HeadingBlock block, BlockCollection target)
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
            RenderInlines(block.Inline, paragraph.Inlines);
        }
        else
        {
            paragraph.Inlines.Add(new Run(GetLines(block)));
        }

        target.Add(paragraph);
    }

    private static void RenderList(ListBlock block, BlockCollection target)
    {
        var list = new WpfList
        {
            MarkerStyle = block.IsOrdered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
            Margin = new Thickness(0, 0, 0, 6),
            Padding = new Thickness(20, 0, 0, 0)
        };

        foreach (var child in block)
        {
            if (child is ListItemBlock item)
            {
                var listItem = new ListItem();
                RenderBlocks(item, listItem.Blocks);
                list.ListItems.Add(listItem);
            }
        }

        target.Add(list);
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

    private static void RenderQuote(QuoteBlock block, BlockCollection target)
    {
        var section = new Section
        {
            BorderThickness = new Thickness(3, 0, 0, 0),
            BorderBrush = QuoteBorder,
            Padding = new Thickness(10, 0, 0, 0),
            Margin = new Thickness(0, 4, 0, 8)
        };

        RenderBlocks(block, section.Blocks);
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

    private static void RenderFallbackBlock(MdBlock block, BlockCollection target)
    {
        if (block is ContainerBlock container)
        {
            RenderBlocks(container, target);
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
                RenderInlines(leaf.Inline, paragraph.Inlines);
            }
            else
            {
                paragraph.Inlines.Add(new Run(GetLines(leaf)));
            }

            target.Add(paragraph);
        }
    }

    private static void RenderInlines(ContainerInline container, InlineCollection target)
    {
        foreach (var inline in container)
        {
            try
            {
                RenderInline(inline, target);
            }
            catch
            {
            }
        }
    }

    private static void RenderInline(MdInline inline, InlineCollection target)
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
                RenderEmphasis(emphasis, target);
                break;
            case LinkInline link:
                RenderLink(link, target);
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
                RenderInlines(container, span.Inlines);
                target.Add(span);
                break;
            default:
                target.Add(new Run(inline.ToString()));
                break;
        }
    }

    private static void RenderEmphasis(EmphasisInline emphasis, InlineCollection target)
    {
        if (emphasis.DelimiterChar is not ('*' or '_'))
        {
            var plain = new Span();
            RenderInlines(emphasis, plain.Inlines);
            target.Add(plain);
            return;
        }

        if (emphasis.DelimiterCount >= 3)
        {
            var bold = new Bold();
            var italic = new Italic();
            RenderInlines(emphasis, italic.Inlines);
            bold.Inlines.Add(italic);
            target.Add(bold);
        }
        else if (emphasis.DelimiterCount == 2)
        {
            var bold = new Bold();
            RenderInlines(emphasis, bold.Inlines);
            target.Add(bold);
        }
        else
        {
            var italic = new Italic();
            RenderInlines(emphasis, italic.Inlines);
            target.Add(italic);
        }
    }

    private static void RenderLink(LinkInline link, InlineCollection target)
    {
        var hyperlink = new Hyperlink();

        if (!string.IsNullOrWhiteSpace(link.Url)
            && Uri.TryCreate(link.Url, UriKind.RelativeOrAbsolute, out var uri))
        {
            hyperlink.NavigateUri = uri;
        }

        hyperlink.RequestNavigate += OnRequestNavigate;

        if (link.IsImage)
        {
            hyperlink.Inlines.Add(new Run("[图片] "));
        }

        RenderInlines(link, hyperlink.Inlines);
        target.Add(hyperlink);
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
