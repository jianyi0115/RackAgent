using System.Globalization;
using System.IO;
using System.Windows.Data;
using System.Windows.Media.Imaging;
using RackAgent.KnowledgeQa;

namespace RackAgent.Views;

/// <summary>把相对 knowledge 根保存的图片路径转为缩略图；文件缺失返回 null 由界面显示占位。</summary>
public sealed class KnowledgeQaImageConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string relativePath || string.IsNullOrWhiteSpace(relativePath))
        {
            return null;
        }

        try
        {
            var absolutePath = KnowledgeQaPaths.ToAbsolute(relativePath);
            if (!File.Exists(absolutePath))
            {
                return null;
            }

            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            bitmap.UriSource = new Uri(absolutePath, UriKind.Absolute);
            bitmap.DecodePixelWidth = 220;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
