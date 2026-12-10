using System.IO;
using System.Reflection;
using RackAgent.Abstractions;
using RackAgent.Models;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace RackAgent.Services;

public sealed class ToolSetLoader : IToolSetLoader
{
    private readonly ILogger<ToolSetLoader> _logger;

    public ToolSetLoader(ILogger<ToolSetLoader> logger)
    {
        _logger = logger;
    }

    public IReadOnlyList<ToolSetDescriptor> Load(IEnumerable<ToolSetDefinition> definitions)
    {
        var descriptors = new List<ToolSetDescriptor>();
        foreach (var definition in definitions)
        {
            descriptors.Add(LoadOne(definition));
        }

        return descriptors;
    }

    private ToolSetDescriptor LoadOne(ToolSetDefinition definition)
    {
        try
        {
            var assembly = ResolveAssembly(definition.Assembly);
            var functions = new List<AIFunction>();

            foreach (var type in GetLoadableTypes(assembly))
            {
                if (!type.IsPublic || type.IsAbstract)
                {
                    continue;
                }

                if (!typeof(RackAgent.Abstractions.IToolProvider).IsAssignableFrom(type))
                {
                    continue;
                }

                if (type.GetConstructor(Type.EmptyTypes) is null)
                {
                    continue;
                }

                if (Activator.CreateInstance(type) is RackAgent.Abstractions.IToolProvider provider)
                {
                    functions.AddRange(provider.CreateTools());
                }
            }

            var tools = functions
                .Select(function => new ToolInfo(function.Name, function.Description ?? string.Empty))
                .ToList();

            var attribute = assembly.GetCustomAttribute<RackAgent.Abstractions.ToolSetAttribute>();
            var displayName = !string.IsNullOrWhiteSpace(definition.DisplayName)
                ? definition.DisplayName
                : !string.IsNullOrWhiteSpace(attribute?.DisplayName)
                    ? attribute!.DisplayName
                    : assembly.GetName().Name ?? definition.Id;
            var description = !string.IsNullOrWhiteSpace(definition.Description)
                ? definition.Description
                : attribute?.Description ?? string.Empty;

            var status = functions.Count > 0 ? ToolSetStatus.Loaded : ToolSetStatus.Empty;

            return new ToolSetDescriptor
            {
                Id = definition.Id,
                AssemblyName = assembly.GetName().Name ?? definition.Assembly,
                AssemblyLocation = string.IsNullOrWhiteSpace(assembly.Location) ? definition.Assembly : assembly.Location,
                DisplayName = displayName,
                Description = description,
                Enabled = definition.Enabled,
                RequireConfirmation = definition.RequireConfirmation,
                Status = status,
                Tools = tools,
                Functions = functions,
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "加载工具集 {Id} 失败", definition.Id);
            return new ToolSetDescriptor
            {
                Id = definition.Id,
                Enabled = definition.Enabled,
                RequireConfirmation = definition.RequireConfirmation,
                Status = ToolSetStatus.Failed,
                Error = ex.Message,
            };
        }
    }

    private IEnumerable<Type> GetLoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            _logger.LogWarning(ex, "部分工具集类型加载失败");
            return ex.Types.Where(type => type is not null).Cast<Type>();
        }
    }

    private Assembly ResolveAssembly(string reference)
    {
        if (reference.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
            reference.Contains(Path.DirectorySeparatorChar) ||
            reference.Contains(Path.AltDirectorySeparatorChar) ||
            reference.Contains('/'))
        {
            var baseDir = AppContext.BaseDirectory;
            var full = Path.GetFullPath(Path.Combine(baseDir, reference));
            var root = Path.GetFullPath(baseDir);
            if (!string.Equals(full, root, StringComparison.OrdinalIgnoreCase) &&
                !full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                throw new UnauthorizedAccessException("不允许加载应用目录之外的工具集程序集。");
            }

            return Assembly.LoadFrom(full);
        }

        return Assembly.Load(new AssemblyName(reference));
    }
}
