namespace RackAgent.Services;

public interface IDialogService
{
    Task<bool> ShowSettingsAsync();

    Task<bool> ConfirmToolCallAsync(string toolName, string argumentsSummary);

    void ShowError(string title, string message);
}
