using System.Collections.Generic;

namespace RackAgent.Markdown
{
    /// <summary>段内文本/格式片段；<see cref="IsLineBreak"/> 表示段落内换行。</summary>
    public sealed class InlineRun
    {
        public string Text { get; set; }
        public bool Bold { get; set; }
        public bool Italic { get; set; }
        public bool IsLineBreak { get; set; }
    }

    /// <summary>与 Word 无关的文档块基类。</summary>
    public abstract class DocumentBlock
    {
        /// <summary>源 Markdown 起始行号（1 起）。</summary>
        public int Line { get; set; }
    }

    public sealed class HeadingBlock : DocumentBlock
    {
        public int Level { get; set; }
        public List<InlineRun> Inlines { get; set; }
    }

    public sealed class ParagraphBlock : DocumentBlock
    {
        public List<InlineRun> Inlines { get; set; }
    }

    public sealed class ListBlock : DocumentBlock
    {
        public bool Ordered { get; set; }
        public List<List<InlineRun>> Items { get; private set; }

        public ListBlock()
        {
            Items = new List<List<InlineRun>>();
        }
    }

    public sealed class TableBlock : DocumentBlock
    {
        /// <summary>第一行为表头。</summary>
        public List<TableRowBlock> Rows { get; private set; }

        public TableBlock()
        {
            Rows = new List<TableRowBlock>();
        }
    }

    public sealed class TableRowBlock
    {
        public int Line { get; set; }
        public List<TableCellBlock> Cells { get; set; }
    }

    public sealed class TableCellBlock
    {
        public List<InlineRun> Inlines { get; set; }
    }

    public sealed class ImageBlock : DocumentBlock
    {
        public string ImagePath { get; set; }
        public string Caption { get; set; }
    }

    public sealed class MarkdownParseResult
    {
        public List<DocumentBlock> Blocks { get; private set; }
        public List<string> Warnings { get; private set; }

        public MarkdownParseResult()
        {
            Blocks = new List<DocumentBlock>();
            Warnings = new List<string>();
        }
    }
}
