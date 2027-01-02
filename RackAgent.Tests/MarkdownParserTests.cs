using System.Text;
using RackAgent.Markdown;
using Xunit;

namespace RackAgent.Tests;

public class MarkdownParserTests
{
    [Fact]
    public void ParsesSupportedMarkdown()
    {
        var markdown =
            "# 标题一\n\n" +
            "段落第一行\n" +
            "第二行 **加粗** 和 *斜体* 和 ***粗斜体*** 以及 \\*字面\\*\n\n" +
            "## 二级标题\n\n" +
            "- 项一\n" +
            "- 项二\n\n" +
            "1. 第一\n" +
            "2. 第二\n\n" +
            "| 名称 | 值 |\n" +
            "| --- | --- |\n" +
            "| A \\| B | 1 |\n\n" +
            "![图注](images/chart.png)\n";
        var result = MarkdownParser.Parse(markdown);

        Assert.Equal(7, result.Blocks.Count);
        Assert.Empty(result.Warnings);

        var headings = result.Blocks.OfType<HeadingBlock>().ToList();
        Assert.Equal(2, headings.Count);
        Assert.Equal(1, headings[0].Level);
        Assert.Equal("标题一", headings[0].Inlines[0].Text);
        Assert.Equal(2, headings[1].Level);

        var paragraph = result.Blocks.OfType<ParagraphBlock>().First();
        Assert.Contains(paragraph.Inlines, run => run.IsLineBreak);
        Assert.Contains(paragraph.Inlines, run => run.Bold && !run.Italic && run.Text == "加粗");
        Assert.Contains(paragraph.Inlines, run => run.Italic && !run.Bold && run.Text == "斜体");
        Assert.Contains(paragraph.Inlines, run => run.Bold && run.Italic && run.Text == "粗斜体");
        Assert.Contains(paragraph.Inlines, run => !run.Bold && !run.Italic && run.Text != null && run.Text.Contains("*字面*"));

        var lists = result.Blocks.OfType<ListBlock>().ToList();
        Assert.Equal(2, lists.Count);
        Assert.False(lists[0].Ordered);
        Assert.Equal(2, lists[0].Items.Count);
        Assert.True(lists[1].Ordered);
        Assert.Equal(2, lists[1].Items.Count);
        Assert.Equal("第一", lists[1].Items[0][0].Text);

        var table = result.Blocks.OfType<TableBlock>().Single();
        Assert.Equal(2, table.Rows.Count);
        Assert.Equal(2, table.Rows[0].Cells.Count);
        Assert.Equal("名称", table.Rows[0].Cells[0].Inlines[0].Text);
        Assert.Equal("A | B", table.Rows[1].Cells[0].Inlines[0].Text);

        var image = result.Blocks.OfType<ImageBlock>().Single();
        Assert.Equal("图注", image.Caption);
        Assert.Equal("images/chart.png", image.ImagePath);
    }

    [Fact]
    public void WarnsAndDegradesUnsupportedSyntax()
    {
        var markdown =
            "> 引用文本\n\n" +
            "---\n\n" +
            "```\n**代码**\n```\n\n" +
            "  - 嵌套一\n" +
            "- 同级二\n\n" +
            "| A | B |\n" +
            "| 1 | 2 |\n\n" +
            "| A | B |\n" +
            "| --- | --- |\n" +
            "| 1 |\n\n" +
            "<div>html</div>\n";
        var result = MarkdownParser.Parse(markdown);
        var warnings = string.Join("\n", result.Warnings);

        Assert.Contains("引用块", warnings);
        Assert.Contains("水平分隔线", warnings);
        Assert.Contains("代码块", warnings);
        Assert.Contains("嵌套列表", warnings);
        Assert.Contains("表格缺少分隔行", warnings);
        Assert.Contains("表格列数与表头不一致", warnings);
        Assert.Contains("HTML", warnings);
        Assert.Contains("第 ", warnings);

        Assert.DoesNotContain(result.Blocks, block => block is TableBlock);
        var list = result.Blocks.OfType<ListBlock>().Single();
        Assert.Equal(2, list.Items.Count);
        Assert.Equal("嵌套一", list.Items[0][0].Text);
        Assert.Equal("同级二", list.Items[1][0].Text);

        var code = result.Blocks.OfType<ParagraphBlock>()
            .First(block => block.Inlines.Any(run => run.Text == "**代码**"));
        Assert.All(code.Inlines, run => Assert.False(run.Bold));
        Assert.Contains(result.Blocks.OfType<ParagraphBlock>(),
            block => block.Inlines.Any(run => run.Text == "引用文本"));
        Assert.Contains(result.Blocks.OfType<ParagraphBlock>(),
            block => block.Inlines.Any(run => run.Text == "---"));
        Assert.Contains(result.Blocks.OfType<ParagraphBlock>(),
            block => block.Inlines.Any(run => run.Text == "<div>html</div>"));
    }

    [Fact]
    public void RejectsOversizedTables()
    {
        var wideHeader = "| " + string.Join(" | ", Enumerable.Repeat("A", 51)) + " |";
        var wideSeparator = "| " + string.Join(" | ", Enumerable.Repeat("---", 51)) + " |";
        var columns = Assert.Throws<MarkdownException>(() =>
            MarkdownParser.Parse(wideHeader + "\n" + wideSeparator + "\n"));
        Assert.Contains("列数", columns.Message);

        var builder = new StringBuilder();
        builder.AppendLine("| A |");
        builder.AppendLine("| --- |");
        for (var i = 0; i < 500; i++)
        {
            builder.AppendLine("| " + i + " |");
        }

        var rows = Assert.Throws<MarkdownException>(() => MarkdownParser.Parse(builder.ToString()));
        Assert.Contains("行数", rows.Message);
    }

    [Fact]
    public void LimitsExposeContentLimits()
    {
        Assert.Equal(200000, MarkdownLimits.MaxMarkdownChars);
        Assert.Equal(500, MarkdownLimits.MaxTableRows);
        Assert.Equal(50, MarkdownLimits.MaxTableColumns);
    }
}
