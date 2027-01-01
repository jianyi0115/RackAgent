using System.Buffers.Binary;

namespace RackAgent.KnowledgeQa.Parsing;

internal static class ImageDimensions
{
    public static string? DetectFormat(byte[] data)
    {
        if (data.Length >= 8 &&
            data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47)
        {
            return "png";
        }

        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
        {
            return "jpg";
        }

        if (data.Length >= 6 &&
            data[0] == 'G' && data[1] == 'I' && data[2] == 'F')
        {
            return "gif";
        }

        if (data.Length >= 2 && data[0] == 'B' && data[1] == 'M')
        {
            return "bmp";
        }

        if (data.Length >= 45 && data[0] == 0x01 && data[1] == 0x00 && data[2] == 0x00 && data[3] == 0x00 &&
            data[40] == ' ' && data[41] == 'E' && data[42] == 'M' && data[43] == 'F')
        {
            return "emf";
        }

        if (data.Length >= 4 && data[0] == 0xD7 && data[1] == 0xCD && data[2] == 0xC6 && data[3] == 0x9A)
        {
            return "wmf";
        }

        return null;
    }

    public static bool TryRead(byte[] data, string? format, out int width, out int height)
    {
        width = 0;
        height = 0;
        format ??= DetectFormat(data);
        if (format is null)
        {
            return false;
        }

        return format switch
        {
            "png" => TryPng(data, out width, out height),
            "jpg" => TryJpeg(data, out width, out height),
            "gif" => TryGif(data, out width, out height),
            "bmp" => TryBmp(data, out width, out height),
            "emf" => TryEmf(data, out width, out height),
            _ => false,
        };
    }

    private static bool TryPng(byte[] data, out int width, out int height)
    {
        width = height = 0;
        if (data.Length < 24 || data[12] != 'I' || data[13] != 'H' || data[14] != 'D' || data[15] != 'R')
        {
            return false;
        }

        width = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(16, 4));
        height = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(20, 4));
        return width > 0 && height > 0;
    }

    private static bool TryGif(byte[] data, out int width, out int height)
    {
        width = height = 0;
        if (data.Length < 10)
        {
            return false;
        }

        width = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(6, 2));
        height = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(8, 2));
        return width > 0 && height > 0;
    }

    private static bool TryBmp(byte[] data, out int width, out int height)
    {
        width = height = 0;
        if (data.Length < 26)
        {
            return false;
        }

        width = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(18, 4)));
        height = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(22, 4)));
        return width > 0 && height > 0;
    }

    private static bool TryJpeg(byte[] data, out int width, out int height)
    {
        width = height = 0;
        var index = 2;
        while (index + 9 < data.Length)
        {
            if (data[index] != 0xFF)
            {
                index++;
                continue;
            }

            var marker = data[index + 1];
            index += 2;
            if (marker is 0xD8 or 0xD9 || marker is >= 0xD0 and <= 0xD7)
            {
                continue;
            }

            if (index + 1 >= data.Length)
            {
                return false;
            }

            var length = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(index, 2));
            if (length < 2)
            {
                return false;
            }

            if (marker is 0xC0 or 0xC1 or 0xC2 or 0xC3 or 0xC5 or 0xC6 or 0xC7 or 0xC9 or 0xCA or 0xCB or 0xCD or 0xCE or 0xCF)
            {
                if (index + 7 >= data.Length)
                {
                    return false;
                }

                height = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(index + 3, 2));
                width = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(index + 5, 2));
                return width > 0 && height > 0;
            }

            index += length;
        }

        return false;
    }

    private static bool TryEmf(byte[] data, out int width, out int height)
    {
        width = height = 0;
        if (data.Length < 24)
        {
            return false;
        }

        var left = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(8, 4));
        var top = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(12, 4));
        var right = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(16, 4));
        var bottom = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(20, 4));
        width = Math.Abs(right - left);
        height = Math.Abs(bottom - top);
        if (width == 0 || height == 0)
        {
            // 部分 EMF 的边界框为空，用设备像素字段兜底
            if (data.Length >= 36)
            {
                width = Math.Max(width, Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(24, 4))));
                height = Math.Max(height, Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(28, 4))));
            }
        }

        return width > 0 && height > 0;
    }
}
