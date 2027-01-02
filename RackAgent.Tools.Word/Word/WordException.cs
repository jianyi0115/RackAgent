using System;

namespace RackAgent.Tools.Word
{
    /// <summary>可向模型返回的 Word 工具预期错误（消息为中文、不含堆栈）。</summary>
    internal sealed class WordDocumentException : Exception
    {
        public WordDocumentException(string message)
            : base(message)
        {
        }

        public WordDocumentException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }
}
