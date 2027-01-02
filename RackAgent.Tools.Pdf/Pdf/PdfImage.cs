using System;
using System.IO;
using Localization = RackAgent.Tools.Pdf.Localization;

namespace RackAgent.Tools.Pdf
{
    internal enum PdfImageFormat
    {
        Png,
        Jpeg
    }

    internal sealed class PdfImageData
    {
        public byte[] Bytes { get; set; }
        public PdfImageFormat Format { get; set; }
        public int PixelWidth { get; set; }
        public int PixelHeight { get; set; }

        public double WidthCm
        {
            get
            {
                double width = PixelWidth / PdfLimits.DefaultImageDpi * 2.54;
                return Math.Min(width, PdfLimits.MaxImageWidthCm);
            }
        }

        public double HeightCm
        {
            get
            {
                double width = PixelWidth / PdfLimits.DefaultImageDpi * 2.54;
                double height = PixelHeight / PdfLimits.DefaultImageDpi * 2.54;
                if (width > PdfLimits.MaxImageWidthCm && width > 0)
                {
                    double scale = PdfLimits.MaxImageWidthCm / width;
                    return Math.Max(0.01, height * scale);
                }

                return Math.Max(0.01, height);
            }
        }
    }

    /// <summary>图片读取与 PNG/JPEG 签名、像素尺寸校验（与 WordImage 同构副本，变更需两侧同步）。</summary>
    internal static class PdfImage
    {
        public static PdfImageData Load(string fullPath)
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
                    throw new PdfDocumentException(
                        Localization.Format("Msg.Tools.Pdf.Error.ImageReadFailed", Path.GetFileName(fullPath)), ex);
                }

                throw;
            }

            if (bytes.Length == 0)
            {
                throw new PdfDocumentException(
                    Localization.Format("Msg.Tools.Pdf.Error.ImageEmpty", Path.GetFileName(fullPath)));
            }

            if (bytes.Length > PdfLimits.MaxImageBytes)
            {
                throw new PdfDocumentException(
                    Localization.Format("Msg.Tools.Pdf.Error.ImageTooLarge", Path.GetFileName(fullPath)));
            }

            PdfImageFormat format;
            int width;
            int height;
            if (IsPng(bytes))
            {
                format = PdfImageFormat.Png;
                ReadPngSize(bytes, fullPath, out width, out height);
            }
            else if (IsJpeg(bytes))
            {
                format = PdfImageFormat.Jpeg;
                ReadJpegSize(bytes, fullPath, out width, out height);
            }
            else
            {
                throw new PdfDocumentException(
                    Localization.Format("Msg.Tools.Pdf.Error.ImageInvalidFormat", Path.GetFileName(fullPath)));
            }

            string extension = Path.GetExtension(fullPath);
            if (format == PdfImageFormat.Png &&
                !string.Equals(extension, ".png", StringComparison.OrdinalIgnoreCase))
            {
                throw new PdfDocumentException(
                    Localization.Format("Msg.Tools.Pdf.Error.ImageSignatureMismatch", Path.GetFileName(fullPath)));
            }

            if (format == PdfImageFormat.Jpeg &&
                !string.Equals(extension, ".jpg", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(extension, ".jpeg", StringComparison.OrdinalIgnoreCase))
            {
                throw new PdfDocumentException(
                    Localization.Format("Msg.Tools.Pdf.Error.ImageSignatureMismatch", Path.GetFileName(fullPath)));
            }

            if (width <= 0 || height <= 0)
            {
                throw new PdfDocumentException(
                    Localization.Format("Msg.Tools.Pdf.Error.ImageInvalidDimensions", Path.GetFileName(fullPath)));
            }

            return new PdfImageData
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
                throw new PdfDocumentException(
                    Localization.Format("Msg.Tools.Pdf.Error.InvalidPngHeader", Path.GetFileName(fullPath)));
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

            throw new PdfDocumentException(
                Localization.Format("Msg.Tools.Pdf.Error.JpegDimensionsFailed", Path.GetFileName(fullPath)));
        }

        private static int ReadBigEndianInt32(byte[] bytes, int offset)
        {
            return (bytes[offset] << 24) | (bytes[offset + 1] << 16) | (bytes[offset + 2] << 8) | bytes[offset + 3];
        }
    }
}
