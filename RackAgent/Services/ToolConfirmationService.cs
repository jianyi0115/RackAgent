using Microsoft.Extensions.Logging;

namespace RackAgent.Services;

public sealed class ToolConfirmationService(IDialogService dialog, ILogger<ToolConfirmationService> logger) : IToolConfirmationService
{
    public async Task<bool> ConfirmAsync(string toolName, string argumentsSummary, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await dialog.ConfirmToolCallAsync(toolName, argumentsSummary);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "工具调用确认失败");
            return false;
        }
    }
}
