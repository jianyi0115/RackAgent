using Microsoft.Extensions.AI;
using RackAgent.KnowledgeQa.Prompts;

namespace RackAgent.KnowledgeQa.Ingestion;

public sealed class ImageCaptioner
{
    private readonly ILogger? _logger;

    public ImageCaptioner(ILogger? logger = null)
    {
        _logger = logger;
    }

    public async Task<int> CaptionAsync(
        IReadOnlyList<ExtractedImage> images,
        IChatClient? captionClient,
        string? captionModelLabel,
        CancellationToken ct = default)
    {
        if (captionClient is null || images.Count == 0)
        {
            return 0;
        }

        var succeeded = 0;
        foreach (var image in images)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var mediaType = MediaTypeFor(image.Metadata.Format);
                if (mediaType is null)
                {
                    _logger?.LogWarning("跳过不支持的 caption 图片格式：{Format}", image.Metadata.Format);
                    continue;
                }

                var message = new ChatMessage(ChatRole.User, new List<AIContent>
                {
                    new TextContent(KnowledgeQaPrompts.CaptionPrompt),
                    new DataContent(image.Data, mediaType),
                });
                var response = await captionClient.GetResponseAsync(new[] { message }, null, ct).ConfigureAwait(false);
                var caption = response.Text?.Trim();
                if (!string.IsNullOrWhiteSpace(caption))
                {
                    image.Metadata.Caption = caption;
                    image.Metadata.CaptionModel = string.IsNullOrWhiteSpace(captionModelLabel) ? "caption" : captionModelLabel;
                    succeeded++;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // caption 是可选增强，失败只记警告并保留图片元数据
                _logger?.LogWarning(ex, "图片描述生成失败，已保留图片但不含 caption：{ImageId}", image.Metadata.ImageId);
            }
        }

        return succeeded;
    }

    private static string? MediaTypeFor(string format) => format.ToLowerInvariant() switch
    {
        "png" => "image/png",
        "jpg" or "jpeg" => "image/jpeg",
        "gif" => "image/gif",
        "bmp" => "image/bmp",
        "webp" => "image/webp",
        _ => null,
    };
}
