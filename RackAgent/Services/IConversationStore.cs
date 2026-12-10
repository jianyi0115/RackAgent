using RackAgent.Models;

namespace RackAgent.Services;

public interface IConversationStore
{
    string FilePath { get; }

    ConversationSnapshot? Load();

    void Save(ConversationSnapshot snapshot);

    void Clear();
}
