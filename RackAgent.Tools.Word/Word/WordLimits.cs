using System;

namespace RackAgent.Tools.Word
{
    /// <summary>Word 工具集的集中限制常量（设计文档第 5.4 节）。</summary>
    internal static class WordLimits
    {
        public const long MaxDocumentBytes = 50L * 1024L * 1024L;
        public const long MaxImageBytes = 10L * 1024L * 1024L;
        public const int MaxImagesPerDocument = 32;
        public const int MaxReadChars = 20000;
        public const int MaxReadFileBytes = 50 * 1024 * 1024;
        public const int MaxWarningsShown = 20;
        public const int MaxPathLength = 260;
        public const long MaxImageWidthEmu = 15L * 360000L;

        public const int PageWidthTwips = 11906;
        public const int PageHeightTwips = 16838;
        public const int PageMarginTwips = 1440;

        public const string DocumentMarker = "RackAgent.Tools.Word";

        /// <summary>96 DPI 下 1 像素对应的 EMU。</summary>
        public const long EmuPerPixel = 9525L;

        public const int HeadingCount = 6;
    }
}
