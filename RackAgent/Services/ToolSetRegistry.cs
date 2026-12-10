using RackAgent.Models;
using Microsoft.Extensions.AI;

namespace RackAgent.Services;

public sealed class ToolSetRegistry : IToolSetRegistry
{
    private readonly object _gate = new();
    private readonly List<ToolSetDescriptor> _sets = new();

    public event EventHandler? Changed;

    public IReadOnlyList<ToolSetDescriptor> ToolSets
    {
        get
        {
            lock (_gate)
            {
                return _sets.ToList();
            }
        }
    }

    public void Load(IEnumerable<ToolSetDescriptor> sets)
    {
        lock (_gate)
        {
            _sets.Clear();
            _sets.AddRange(sets);
        }

        RaiseChanged();
    }

    public void SetEnabled(string id, bool enabled)
    {
        bool updated = false;
        lock (_gate)
        {
            foreach (var set in _sets)
            {
                if (string.Equals(set.Id, id, StringComparison.OrdinalIgnoreCase))
                {
                    set.Enabled = enabled;
                    updated = true;
                    break;
                }
            }
        }

        if (updated)
        {
            RaiseChanged();
        }
    }

    public void SetRequireConfirmation(string id, bool requireConfirmation)
    {
        bool updated = false;
        lock (_gate)
        {
            foreach (var set in _sets)
            {
                if (string.Equals(set.Id, id, StringComparison.OrdinalIgnoreCase))
                {
                    set.RequireConfirmation = requireConfirmation;
                    updated = true;
                    break;
                }
            }
        }

        if (updated)
        {
            RaiseChanged();
        }
    }

    public IReadOnlyList<AIFunction> GetEnabledTools()
    {
        lock (_gate)
        {
            var tools = new List<AIFunction>();
            foreach (var set in _sets)
            {
                if (set.Enabled && set.Status == ToolSetStatus.Loaded)
                {
                    tools.AddRange(set.Functions);
                }
            }

            return tools;
        }
    }

    private void RaiseChanged()
    {
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
