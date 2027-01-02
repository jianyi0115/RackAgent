namespace RackAgent.Abstractions;

/// <summary>
/// 工具调用的异步上下文：传递当前调用是否允许访问工作区外的本地文件，
/// 以及可选的图片引用解析器（用于解析知识库图片等非文件路径引用）。
/// 使用 AsyncLocal，避免全局状态和并发调用串扰；调用方通过 Use 设置并在释放时恢复原值。
/// </summary>
public static class ToolInvocationContext
{
    private static readonly AsyncLocal<bool> AllowExternalFileAccessValue = new();
    private static readonly AsyncLocal<IToolImageResolver?> ImageResolverValue = new();

    public static bool AllowExternalFileAccess => AllowExternalFileAccessValue.Value;

    public static IToolImageResolver? ImageResolver => ImageResolverValue.Value;

    public static IDisposable Use(bool allowExternalFileAccess, IToolImageResolver? imageResolver = null)
    {
        var previousAllow = AllowExternalFileAccessValue.Value;
        var previousResolver = ImageResolverValue.Value;
        AllowExternalFileAccessValue.Value = allowExternalFileAccess;
        ImageResolverValue.Value = imageResolver;
        return new Scope(previousAllow, previousResolver);
    }

    public static IDisposable UseImageResolver(IToolImageResolver? imageResolver)
    {
        return Use(AllowExternalFileAccess, imageResolver);
    }

    public static bool TryResolveImageReference(string reference, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(reference))
        {
            return false;
        }

        var resolver = ImageResolverValue.Value;
        return resolver is not null && resolver.TryResolve(reference.Trim(), out fullPath!) &&
               !string.IsNullOrWhiteSpace(fullPath);
    }

    private sealed class Scope : IDisposable
    {
        private readonly bool _previousAllow;
        private readonly IToolImageResolver? _previousResolver;
        private bool _disposed;

        public Scope(bool previousAllow, IToolImageResolver? previousResolver)
        {
            _previousAllow = previousAllow;
            _previousResolver = previousResolver;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            AllowExternalFileAccessValue.Value = _previousAllow;
            ImageResolverValue.Value = _previousResolver;
        }
    }
}
