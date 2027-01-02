using System;
using System.IO;
using Localization = RackAgent.Tools.Word.Localization;

namespace RackAgent.Tools.Word
{
    internal enum WordImageFormat
    {
        Png,
        Jpeg
    }

    internal sealed class WordImageData
    {
        public byte[] Bytes { get; set; }
        public WordImageFormat Format { get; set; }
        public int PixelWidth { get; set; }
        public int PixelHeight { get; set; }

        public string ContentType
        {
            get { return Format == WordImageFormat.Png ? "image/png" : "image/jpeg"; }
        }

        public long WidthEmu
        {
            get
            {
                long width = (long)PixelWidth * WordLimits.EmuPerPixel;
                return Math.Min(width, WordLimits.MaxImageWidthEmu);
            }
        }

        public long HeightEmu
        {
            get
            {
                long width = (long)PixelWidth * WordLimits.EmuPerPixel;
                long height = (long)PixelHeight * WordLimits.EmuPerPixel;
                if (width > WordLimits.MaxImageWidthEmu)
                {
                    double scale = (double)WordLimits.MaxImageWidthEmu / width;
                    long scaled = (long)Math.Round(height * scale);
                    return Math.Max(1L, scaled);
                }

                return Math.Max(1L, height);
            }
        }
    }

    /// <summary>图片读取与 PNG/JPEG 签名、像素尺寸校验。</summary>
    internal static class WordImage
    {
        public static WordImageData Load(string fullPath)
        {
            byte[] bytes;
            try
            {
                bytes = File.ReadAllBytes(fullPath);
            }
            catch (Exception ex)
            {
                if (ex is IOException || ex is UnauthorizedAccessException)
                {
                    throw new WordDocumentException(Localization.Format("Msg.Tools.Word.Error.ImageReadFailed", Path.GetFileName(fullPath)), ex);
                }

                throw;
            }

            if (bytes.Length == 0)
            {
                throw new WordDocumentException(Localization.Format("Msg.Tools.Word.Error.ImageEmpty", Path.GetFileName(fullPath)));
            }

            if (bytes.Length > WordLimits.MaxImageBytes)
            {
                throw new WordDocumentException(Localization.Format("Msg.Tools.Word.Error.ImageTooLarge", Path.GetFileName(fullPath)));
            }

            WordImageFormat format;
            int width;
            int height;
            if (IsPng(bytes))
            {
                format = WordImageFormat.Png;
                ReadPngSize(bytes, fullPath, out width, out height);
            }
            else if (IsJpeg(bytes))
            {
                format = WordImageFormat.Jpeg;
                ReadJpegSize(bytes, fullPath, out width, out height);
            }
            else
            {
                throw new WordDocumentException(Localization.Format("Msg.Tools.Word.Error.ImageInvalidFormat", Path.GetFileName(fullPath)));
            }

            string extension = Path.GetExtension(fullPath);
            if (format == WordImageFormat.Png &&
                !string.Equals(extension, ".png", StringComparison.OrdinalIgnoreCase))
            {
                throw new WordDocumentException(Localization.Format("Msg.Tools.Word.Error.ImageSignatureMismatch", Path.GetFileName(fullPath)));
            }

            if (format == WordImageFormat.Jpeg &&
                !string.Equals(extension, ".jpg", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(extension, ".jpeg", StringComparison.OrdinalIgnoreCase))
            {
                throw new WordDocumentException(Localization.Format("Msg.Tools.Word.Error.ImageSignatureMismatch", Path.GetFileName(fullPath)));
            }

            if (width <= 0 || height <= 0)
            {
                throw new WordDocumentException(Localization.Format("Msg.Tools.Word.Error.ImageInvalidDimensions", Path.GetFileName(fullPath)));
            }

            return new WordImageData
            {
                Bytes = bytes,
                Format = format,
                PixelWidth = width,
                PixelHeight = height
            };
        }

        public static bool IsPng(byte[] bytes)
        {
            return bytes != null && bytes.Length >= 8 &&
                   bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
                   bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A;
        }

        public static bool IsJpeg(byte[] bytes)
        {
            return bytes != null && bytes.Length >= 3 &&
                   bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF;
        }

        private static void ReadPngSize(byte[] bytes, string fullPath, out int width, out int height)
        {
            width = 0;
            height = 0;
            if (bytes.Length < 24 ||
                bytes[12] != (byte)'I' || bytes[13] != (byte)'H' || bytes[14] != (byte)'D' || bytes[15] != (byte)'R')
            {
                throw new WordDocumentException(Localization.Format("Msg.Tools.Word.Error.InvalidPngHeader", Path.GetFileName(fullPath)));
            }

            width = ReadBigEndianInt32(bytes, 16);
            height = ReadBigEndianInt32(bytes, 20);
        }

        private static void ReadJpegSize(byte[] bytes, string fullPath, out int width, out int height)
        {
            width = 0;
            height = 0;
            int position = 2;
            while (position + 1 < bytes.Length)
            {
                if (bytes[position] != 0xFF)
                {
                    position++;
                    continue;
                }

                while (position < bytes.Length && bytes[position] == 0xFF)
                {
                    position++;
                }

                if (position >= bytes.Length)
                {
                    break;
                }

                byte marker = bytes[position];
                position++;
                if (marker == 0xD8 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
                {
                    continue;
                }

                if (marker == 0xD9 || marker == 0xDA)
                {
                    break;
                }

                if (position + 1 >= bytes.Length)
                {
                    break;
                }

                int segmentLength = (bytes[position] << 8) | bytes[position + 1];
                if (segmentLength < 2 || position + segmentLength > bytes.Length)
                {
                    break;
                }

                bool isStartOfFrame = marker >= 0xC0 && marker <= 0xCF &&
                                      marker != 0xC4 && marker != 0xC8 && marker != 0xCC;
                if (isStartOfFrame)
                {
                    if (segmentLength < 7 || position + 7 > bytes.Length)
                    {
                        break;
                    }

                    height = (bytes[position + 3] << 8) | bytes[position + 4];
                    width = (bytes[position + 5] << 8) | bytes[position + 6];
                    return;
                }

                position += segmentLength;
            }

            throw new WordDocumentException(Localization.Format("Msg.Tools.Word.Error.JpegDimensionsFailed", Path.GetFileName(fullPath)));
        }

        private static int ReadBigEndianInt32(byte[] bytes, int offset)
        {
            return (bytes[offset] << 24) | (bytes[offset + 1] << 16) | (bytes[offset + 2] << 8) | bytes[offset + 3];
        }
    }
}
