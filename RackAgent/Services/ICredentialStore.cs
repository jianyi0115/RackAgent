namespace RackAgent.Services;

public interface ICredentialStore
{
    bool HasApiKey(string providerId);

    string? GetApiKey(string providerId);

    void SetApiKey(string providerId, string apiKey);

    void ClearApiKey(string providerId);

    void MigrateLegacyApiKey(string providerId);
}
