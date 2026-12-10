using System.Text.Json;
using RackAgent.Models;

namespace RackAgent.Services;

public sealed class ConversationStore : IConversationStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    public ConversationStore()
    {
        FilePath = Path.Combine(AppDataPaths.Root, "conversation.json");
    }

    public string FilePath { get; }

    public ConversationSnapshot? Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return null;
            }

            var json = File.ReadAllText(FilePath);
            return JsonSerializer.Deserialize<ConversationSnapshot>(json, SerializerOptions);
        }
        catch
        {
            return null;
        }
    }

    public void Save(ConversationSnapshot snapshot)
    {
        var directory = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        snapshot.UpdatedAt = DateTimeOffset.Now;
        var json = JsonSerializer.Serialize(snapshot, SerializerOptions);
        var tempPath = FilePath + ".tmp";
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, FilePath, overwrite: true);
    }

    public void Clear()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                File.Delete(FilePath);
            }
        }
        catch
        {
        }
    }
}
