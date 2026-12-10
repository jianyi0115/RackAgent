using RackAgent.Models;

namespace RackAgent.Services;

public interface IToolSetCatalog
{
    IReadOnlyList<ToolSetDefinition> Resolve(AppSettings settings);
}
