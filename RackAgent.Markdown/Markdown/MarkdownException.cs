using System;

namespace RackAgent.Markdown
{
    /// <summary>可向模型返回的 Markdown 解析硬错误（消息为本地化文本、不含堆栈）。</summary>
    public sealed class MarkdownException : Exception
    {
        public MarkdownException(string message)
            : base(message)
        {
        }

        public MarkdownException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }
}
