namespace RackAgent.Services;

public static class AppDataPaths
{
    private const string OverrideVariable = "RackAGENT_DATA_DIR";
    private const string LegacyOverrideVariable = "GCA_AGENT_DATA_DIR";
    private const string AppFolder = "RackAgent";
    private const string LegacyFolder = "GcAgent";

    public static string Root
    {
        get
        {
            var overridden = Environment.GetEnvironmentVariable(OverrideVariable);
            if (string.IsNullOrWhiteSpace(overridden))
            {
                overridden = Environment.GetEnvironmentVariable(LegacyOverrideVariable);
            }

            if (!string.IsNullOrWhiteSpace(overridden))
            {
                return overridden;
            }

            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                AppFolder);
        }
    }

    public static void MigrateLegacyIfNeeded()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(OverrideVariable)) ||
                !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(LegacyOverrideVariable)))
            {
                return;
            }

            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var legacy = Path.Combine(appData, LegacyFolder);
            var target = Path.Combine(appData, AppFolder);
            if (!Directory.Exists(legacy))
            {
                return;
            }

            Directory.CreateDirectory(target);
            foreach (var name in new[] { "settings.json", "credential.dat", "conversation.json" })
            {
                var source = Path.Combine(legacy, name);
                var destination = Path.Combine(target, name);
                if (File.Exists(source) && !File.Exists(destination))
                {
                    File.Copy(source, destination);
                }
            }
        }
        catch
        {
        }
    }
}
