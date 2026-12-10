namespace RackAgent.Services;

public interface IToolConfirmationService
{
    Task<bool> ConfirmAsync(string toolName, string argumentsSummary, CancellationToken cancellationToken);
}
