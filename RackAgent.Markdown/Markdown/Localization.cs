using System.Globalization;

namespace RackAgent.Markdown;

internal static class Localization
{
    public static string Get(string key) => key switch
    {
        "Msg.Tools.Markdown.Warning.FencedCode" => "不支持围栏代码块，已按普通段落输出",
        "Msg.Tools.Markdown.Warning.HorizontalRule" => "不支持水平分隔线，已按普通段落输出",
        "Msg.Tools.Markdown.Warning.Blockquote" => "不支持引用块，已按普通段落输出",
        "Msg.Tools.Markdown.Warning.HtmlBlock" => "不支持 HTML 块，已按普通段落输出",
        "Msg.Tools.Markdown.Warning.ImagePathEmpty" => "图片路径为空，已按普通段落输出",
        "Msg.Tools.Markdown.Warning.NestedList" => "不支持嵌套列表，已按同级列表项处理",
        "Msg.Tools.Markdown.Warning.TableMissingCells" => "表格缺少单元格，已按普通段落输出",
        "Msg.Tools.Markdown.Warning.TableMissingSeparator" => "表格缺少分隔行，已按普通段落输出",
        "Msg.Tools.Markdown.Warning.TableSeparatorColumnMismatch" => "表格分隔行列数与表头不一致，已按普通段落输出",
        "Msg.Tools.Markdown.Warning.TableColumnMismatch" => "表格列数与表头不一致，整表已按普通段落输出",
        "Msg.Tools.Markdown.Warning.UnsupportedInlineMarkup" => "不支持的行内标记，已按普通文字处理",
        "Msg.Tools.Markdown.Warning.UnclosedInlineMarkup" => "未闭合的行内标记，已按普通文字处理",
        "Msg.Tools.Markdown.Warning.InlineImageSyntax" => "不支持行内图片语法，已按字面文本输出",
        "Msg.Tools.Markdown.Warning.InlineLinkSyntax" => "不支持行内链接语法，已按字面文本输出",
        "Msg.Tools.Markdown.Warning.InlineCodeSyntax" => "不支持的行内代码语法，已按字面文本输出",
        "Msg.Tools.Markdown.Warning.LineFormat" => "第 {0} 行：{1}",
        "Msg.Tools.Markdown.Error.TableColumnLimit" => "第 {0} 行：表格列数超过上限（{1} 列）。",
        "Msg.Tools.Markdown.Error.TableRowLimit" => "第 {0} 行：表格行数超过上限（{1} 行）。",
        _ => key,
    };

    public static string Format(string key, params object[] args) =>
        string.Format(CultureInfo.CurrentCulture, Get(key), args);
}
