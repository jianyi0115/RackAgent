using Microsoft.Extensions.AI;

namespace RackAgent.Abstractions;

public interface IToolProvider
{
    IEnumerable<AIFunction> CreateTools();
}
