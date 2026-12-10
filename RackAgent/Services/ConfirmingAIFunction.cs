using System.Text;
using Microsoft.Extensions.AI;

namespace RackAgent.Services;

public sealed class ConfirmingAIFunction : DelegatingAIFunction
{
    private readonly IToolConfirmationService _confirmation;
    private readonly string _toolName;

    public ConfirmingAIFunction(AIFunction inner, IToolConfirmationService confirmation) : base(inner)
    {
        _confirmation = confirmation;
        _toolName = inner.Name;
    }

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        var approved = await _confirmation.ConfirmAsync(_toolName, BuildSummary(arguments), cancellationToken);
        if (!approved)
        {
            return $"用户拒绝执行工具 {_toolName}。请不要重复调用该工具，改为向用户说明原因并给出替代方案。";
        }

        return await base.InvokeCoreAsync(arguments, cancellationToken);
    }

    private static string BuildSummary(AIFunctionArguments arguments)
    {
        if (arguments.Count == 0)
        {
            return "（无参数）";
        }

        var builder = new StringBuilder();
        foreach (var argument in arguments)
        {
            if (builder.Length > 0)
            {
                builder.Append(", ");
            }

            builder.Append(argument.Key).Append('=').Append(FormatValue(argument.Value));
        }

        var summary = builder.ToString();
        if (summary.Length > 500)
        {
            summary = summary.Substring(0, 500) + "…";
        }

        return summary;
    }

    private static string FormatValue(object? value)
    {
        return value switch
        {
            null => "null",
            string text => $"\"{text}\"",
            _ => value.ToString() ?? "null",
        };
    }
}
