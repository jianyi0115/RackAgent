namespace RackAgent.Markdown
{
    /// <summary>与输出格式无关的 Markdown 内容类限制常量（设计文档第 5.4 节）。</summary>
    public static class MarkdownLimits
    {
        public const int MaxMarkdownChars = 200000;
        public const int MaxTableRows = 500;
        public const int MaxTableColumns = 50;
    }
}
