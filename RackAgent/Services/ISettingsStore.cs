using RackAgent.Models;

namespace RackAgent.Services;

public interface ISettingsStore
{
    string SettingsFilePath { get; }

    AppSettings Load();

    void Save(AppSettings settings);
}
