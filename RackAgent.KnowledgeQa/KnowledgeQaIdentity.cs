using System.Text;
using System.Text.RegularExpressions;

namespace RackAgent.KnowledgeQa;

public static partial class KnowledgeQaIdentity
{
    /// <summary>规范化文档组键：去首尾空白、合并连续空白、忽略大小写；moduleName 参与避免同名冲突。</summary>
    public static string NormalizeKey(string title, string? moduleName)
    {
        var normalizedTitle = NormalizeText(title);
        var normalizedModule = NormalizeText(moduleName);
        return string.IsNullOrEmpty(normalizedModule)
            ? normalizedTitle
            : normalizedTitle + "\u001f" + normalizedModule;
    }

    public static string NormalizeModule(string? moduleName) => NormalizeText(moduleName);

    private static string NormalizeText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        return MultipleWhitespaceRegex().Replace(text.Trim(), " ").ToLowerInvariant();
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultipleWhitespaceRegex();
}

public static class Hashing
{
    public static string Sha256Hex(byte[] data)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(data);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static async Task<string> Sha256HexAsync(string filePath, CancellationToken ct = default)
    {
        await using var stream = File.OpenRead(filePath);
        var hash = await System.Security.Cryptography.SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
