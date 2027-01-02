using System.Collections.Concurrent;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RackAgent.KnowledgeQa;
using RackAgent.Models;
using RackAgent.Rendering;

namespace RackAgent.Views;

/// <summary>
/// 只允许解析当前助手消息 Sources 中存在的图片 ID（knowledgeqa-image://{ImageId}），
/// 防止模型输出任意路径或伪造 URL。
/// </summary>
public sealed class KnowledgeQaImageResolver
{
    public const string SchemePrefix = "knowledgeqa-image://";

    // 流式渲染会反复重建 FlowDocument，缓存已解码的冻结位图，避免每 100ms 重复读盘/解码同一图片。
    private static readonly ConcurrentDictionary<string, (long Stamp, BitmapImage Bitmap)> BitmapCache =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, KnowledgeQaSourceImage> _images = new(StringComparer.OrdinalIgnoreCase);
    private readonly Action<string>? _openAction;

    public KnowledgeQaImageResolver(IEnumerable<KnowledgeQaSource>? sources, Action<string>? openAction = null)
    {
        _openAction = openAction;
        if (sources is null)
        {
            return;
        }

        foreach (var source in sources)
        {
            foreach (var image in source.Images)
            {
                if (string.IsNullOrWhiteSpace(image.ImageId))
                {
                    continue;
                }

                _images[image.ImageId] = image;
                if (!string.IsNullOrWhiteSpace(source.DocId))
                {
                    _images[$"{source.DocId}/{image.ImageId}"] = image;
                }
            }
        }
    }

    public MarkdownImage? Resolve(string url, string? altText)
    {
        if (!url.StartsWith(SchemePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var key = Uri.UnescapeDataString(url[SchemePrefix.Length..]).Trim().Trim('/');
        if (string.IsNullOrWhiteSpace(key) || !_images.TryGetValue(key, out var image))
        {
            return null;
        }

        var tooltip = string.IsNullOrWhiteSpace(image.Caption) ? altText : image.Caption;
        try
        {
            var absolutePath = KnowledgeQaPaths.ToAbsolute(image.Path);
            if (!File.Exists(absolutePath))
            {
                return new MarkdownImage(null, tooltip, null, "原图已不可用");
            }

            var bitmap = LoadBitmap(absolutePath);
            return new MarkdownImage(bitmap, tooltip, absolutePath, null, _openAction);
        }
        catch
        {
            return new MarkdownImage(null, tooltip, null, "原图已不可用");
        }
    }

    private static BitmapImage LoadBitmap(string absolutePath)
    {
        var fileInfo = new FileInfo(absolutePath);
        var stamp = fileInfo.LastWriteTimeUtc.Ticks ^ fileInfo.Length;
        if (BitmapCache.TryGetValue(absolutePath, out var cached) && cached.Stamp == stamp)
        {
            return cached.Bitmap;
        }

        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
        bitmap.UriSource = new Uri(absolutePath, UriKind.Absolute);
        bitmap.DecodePixelWidth = 1040;
        bitmap.EndInit();
        bitmap.Freeze();

        BitmapCache[absolutePath] = (stamp, bitmap);
        return bitmap;
    }
}
