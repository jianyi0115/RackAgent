using System;

namespace RackAgent.Tools.Pdf
{
    /// <summary>PDF 工具集的集中限制与文档标记常量（设计文档第 5.4 节）。</summary>
    internal static class PdfLimits
    {
        public const int MaxSourceChars = 500000;
        public const long MaxPdfBytes = 50L * 1024L * 1024L;
        public const long MaxSidecarBytes = 5L * 1024L * 1024L;
        public const long MaxImageBytes = 10L * 1024L * 1024L;
        public const int MaxImagesPerDocument = 32;
        public const int MaxWarningsShown = 20;
        public const int MaxPathLength = 260;

        public const double MaxImageWidthCm = 15.0;
        public const double DefaultImageDpi = 96.0;

        public const string DocumentMarker = "RackAgent.Tools.Pdf";
        public const string Producer = "RackAgent.Tools.Pdf";
        public const string Author = "RackAgent";
        public const string SourceHashPrefix = "src=sha256:";

        public static string BuildKeywords(string sourceHash)
        {
            return DocumentMarker + ";" + SourceHashPrefix + (sourceHash ?? string.Empty);
        }

        public static bool HasDocumentMarker(string keywords)
        {
            return !string.IsNullOrEmpty(keywords) &&
                   keywords.IndexOf(DocumentMarker, StringComparison.Ordinal) >= 0;
        }

        public static bool TryGetSourceHash(string keywords, out string hash)
        {
            hash = null;
            if (!HasDocumentMarker(keywords))
            {
                return false;
            }

            int index = keywords.IndexOf(SourceHashPrefix, StringComparison.Ordinal);
            if (index < 0)
            {
                return false;
            }

            int start = index + SourceHashPrefix.Length;
            int end = keywords.IndexOf(';', start);
            string value = (end >= 0 ? keywords.Substring(start, end - start) : keywords.Substring(start)).Trim();
            if (value.Length != 64)
            {
                return false;
            }

            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!isHex)
                {
                    return false;
                }
            }

            hash = value;
            return true;
        }
    }
}
