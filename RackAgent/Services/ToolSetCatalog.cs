using RackAgent.Models;

namespace RackAgent.Services;

public sealed class ToolSetCatalog : IToolSetCatalog
{
    public IReadOnlyList<ToolSetDefinition> Resolve(AppSettings settings)
    {
        var results = new List<ToolSetDefinition>();
        var lookup = new Dictionary<string, ToolSetDefinition>(StringComparer.OrdinalIgnoreCase);

        foreach (var definition in ToolSetDefaults.All)
        {
            var clone = definition.Clone();
            results.Add(clone);
            lookup[clone.Id] = clone;
        }

        foreach (var config in settings.ToolSets)
        {
            if (string.IsNullOrWhiteSpace(config.Id))
            {
                continue;
            }

            var id = config.Id.Trim();
            if (lookup.TryGetValue(id, out var existing))
            {
                if (!string.IsNullOrWhiteSpace(config.Assembly))
                {
                    existing.Assembly = config.Assembly.Trim();
                }

                if (!string.IsNullOrWhiteSpace(config.DisplayName))
                {
                    existing.DisplayName = config.DisplayName;
                }

                if (!string.IsNullOrWhiteSpace(config.Description))
                {
                    existing.Description = config.Description;
                }

                if (config.Enabled.HasValue)
                {
                    existing.Enabled = config.Enabled.Value;
                }

                if (config.RequireConfirmation.HasValue)
                {
                    existing.RequireConfirmation = config.RequireConfirmation.Value;
                }
            }
            else if (!string.IsNullOrWhiteSpace(config.Assembly))
            {
                var definition = new ToolSetDefinition
                {
                    Id = id,
                    Assembly = config.Assembly.Trim(),
                    DisplayName = string.IsNullOrWhiteSpace(config.DisplayName) ? id : config.DisplayName,
                    Description = config.Description ?? string.Empty,
                    Enabled = config.Enabled ?? true,
                    RequireConfirmation = config.RequireConfirmation ?? true,
                };
                results.Add(definition);
                lookup[id] = definition;
            }
        }

        return results;
    }
}
