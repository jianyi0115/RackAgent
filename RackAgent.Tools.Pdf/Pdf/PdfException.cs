using System;

namespace RackAgent.Tools.Pdf
{
    /// <summary>可向模型返回的 PDF 工具预期错误（消息为本地化文本、不含堆栈）。</summary>
    internal sealed class PdfDocumentException : Exception
    {
        public PdfDocumentException(string message)
            : base(message)
        {
        }

        public PdfDocumentException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }
}
