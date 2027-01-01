using System.IO;

namespace RackAgent.Tests;

internal static class TestPaths
{
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void InitializeTempDirectory()
    {
        try
        {
            var tempRoot = Path.Combine(AppContext.BaseDirectory, "tmp");
            Directory.CreateDirectory(tempRoot);
            Environment.SetEnvironmentVariable("TMP", tempRoot);
            Environment.SetEnvironmentVariable("TEMP", tempRoot);
            Directory.CreateDirectory(Path.Combine(tempRoot, "opencode", "RackAgentTests"));
        }
        catch
        {
        }
    }

    public static string CreateTempDirectory(string prefix)
    {
        var candidates = new List<string>();
        var overridden = Environment.GetEnvironmentVariable("RACKAGENT_TEST_TEMP");
        if (!string.IsNullOrWhiteSpace(overridden))
        {
            candidates.Add(overridden);
        }

        candidates.Add(Path.Combine(Path.GetTempPath(), "opencode", "RackAgentTests"));
        candidates.Add(Path.Combine(Path.GetTempPath(), "RackAgentTests"));
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "testdata"));

        foreach (var root in candidates)
        {
            try
            {
                var path = Path.Combine(root, prefix, Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(path);
                return path;
            }
            catch
            {
            }
        }

        throw new InvalidOperationException("无法创建测试临时目录。");
    }

    public static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }
}
