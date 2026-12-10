using RackAgent.Models;

namespace RackAgent.Services;

public interface IToolSetLoader
{
    IReadOnlyList<ToolSetDescriptor> Load(IEnumerable<ToolSetDefinition> definitions);
}
