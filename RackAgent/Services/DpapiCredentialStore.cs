using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RackAgent.Services;

public sealed class DpapiCredentialStore : ICredentialStore
{
    private const string EnvironmentVariableName = "RackAGENT_API_KEY";
    private const string EnvironmentVariablePrefix = "RackAGENT_API_KEY_";
    private const string LegacyEnvironmentVariableName = "GCA_AGENT_API_KEY";

    private static string CredentialFilePath => Path.Combine(AppDataPaths.Root, "credentials.json");
    private static string LegacyCredentialFilePath => Path.Combine(AppDataPaths.Root, "credential.dat");

    public bool HasApiKey(string providerId) => !string.IsNullOrWhiteSpace(GetApiKey(providerId));

    public string? GetApiKey(string providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId))
        {
            return null;
        }

        var fromEnv = ReadProviderEnvironment(providerId);
        if (!string.IsNullOrWhiteSpace(fromEnv))
        {
            return fromEnv;
        }

        var global = Environment.GetEnvironmentVariable(EnvironmentVariableName);
        if (string.IsNullOrWhiteSpace(global))
        {
            global = Environment.GetEnvironmentVariable(LegacyEnvironmentVariableName);
        }

        if (!string.IsNullOrWhiteSpace(global))
        {
            return global;
        }

        try
        {
            if (LoadCredentials().TryGetValue(providerId, out var encrypted))
            {
                return Decrypt(encrypted);
            }
        }
        catch
        {
        }

        return null;
    }

    public void SetApiKey(string providerId, string apiKey)
    {
        if (string.IsNullOrWhiteSpace(providerId))
        {
            throw new ArgumentException("提供商 ID 不能为空。", nameof(providerId));
        }

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new ArgumentException("API Key 不能为空。", nameof(apiKey));
        }

        var credentials = LoadCredentials();
        credentials[providerId] = Encrypt(apiKey);
        SaveCredentials(credentials);
    }

    public void ClearApiKey(string providerId)
    {
        try
        {
            var credentials = LoadCredentials();
            if (credentials.Remove(providerId))
            {
                SaveCredentials(credentials);
            }
        }
        catch
        {
        }
    }

    public void MigrateLegacyApiKey(string providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId))
        {
            return;
        }

        try
        {
            var credentials = LoadCredentials();
            if (credentials.ContainsKey(providerId))
            {
                return;
            }

            var legacyKey = ReadLegacyKey();
            if (string.IsNullOrWhiteSpace(legacyKey))
            {
                return;
            }

            credentials[providerId] = Encrypt(legacyKey);
            SaveCredentials(credentials);
            DeleteLegacyFile();
        }
        catch
        {
        }
    }

    private static string? ReadProviderEnvironment(string providerId)
    {
        var sanitized = new StringBuilder(providerId.Length);
        foreach (var ch in providerId)
        {
            sanitized.Append(char.IsLetterOrDigit(ch) ? char.ToUpperInvariant(ch) : '_');
        }

        return Environment.GetEnvironmentVariable(EnvironmentVariablePrefix + sanitized);
    }

    private static Dictionary<string, string> LoadCredentials()
    {
        var path = CredentialFilePath;
        if (!File.Exists(path))
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        var json = File.ReadAllText(path);
        var data = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
        return data is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(data, StringComparer.OrdinalIgnoreCase);
    }

    private static void SaveCredentials(Dictionary<string, string> credentials)
    {
        var path = CredentialFilePath;
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var json = JsonSerializer.Serialize(credentials, new JsonSerializerOptions { WriteIndented = true });
        var tempPath = path + ".tmp";
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, path, overwrite: true);
    }

    private static string? ReadLegacyKey()
    {
        var path = LegacyCredentialFilePath;
        if (!File.Exists(path))
        {
            return null;
        }

        var base64 = File.ReadAllText(path);
        return Decrypt(base64);
    }

    private static void DeleteLegacyFile()
    {
        try
        {
            if (File.Exists(LegacyCredentialFilePath))
            {
                File.Delete(LegacyCredentialFilePath);
            }
        }
        catch
        {
        }
    }

    private static string Encrypt(string apiKey)
    {
        var bytes = Encoding.UTF8.GetBytes(apiKey);
        var encrypted = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(encrypted);
    }

    private static string Decrypt(string base64Encrypted)
    {
        var encrypted = Convert.FromBase64String(base64Encrypted);
        var decrypted = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
        return Encoding.UTF8.GetString(decrypted);
    }
}
