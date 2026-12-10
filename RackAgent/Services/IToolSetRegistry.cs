using RackAgent.Models;
using Microsoft.Extensions.AI;

namespace RackAgent.Services;

public interface IToolSetRegistry
{
    IReadOnlyList<ToolSetDescriptor> ToolSets { get; }

    void Load(IEnumerable<ToolSetDescriptor> sets);

    void SetEnabled(string id, bool enabled);

    void SetRequireConfirmation(string id, bool requireConfirmation);

    IReadOnlyList<AIFunction> GetEnabledTools();

    event EventHandler? Changed;
}
