using RackAgent.Models;

namespace RackAgent.Services;

/// <summary>
/// 多会话存储：索引 + 每会话一个文件 + 回收站。
/// 具体布局与语义见 docs/conversation-history-design.md §3 / §4.1 / §7。
/// </summary>
public interface IConversationStore
{
    /// <summary>会话根目录（<c>%AppData%\RackAgent\conversations</c>），排障用。</summary>
    string RootDirectory { get; }

    /// <summary>上次打开并保存的会话 id。</summary>
    string? LastActiveId { get; }

    /// <summary>未删除的会话，按 <see cref="ConversationSummary.UpdatedAt"/> 倒序。</summary>
    IReadOnlyList<ConversationSummary> List();

    /// <summary>回收站中的会话，按 <see cref="ConversationSummary.DeletedAt"/> 倒序。</summary>
    IReadOnlyList<ConversationSummary> ListDeleted();

    /// <summary>读取会话正文；不存在或损坏时返回 null。</summary>
    ConversationDocument? Load(string id);

    /// <summary>新建会话（生成 id、写文件、写索引），并设为当前。</summary>
    ConversationDocument Create(string title);

    /// <summary>
    /// 保存会话正文并同步索引元数据（标题、时间、条数、模型快照）。
    /// </summary>
    /// <returns>写入成功为 true；写盘失败为 false（内部已记日志，不抛异常）。</returns>
    bool Save(ConversationDocument document);

    void Rename(string id, string title);

    /// <summary>移入回收站（不物理删除）。</summary>
    void Delete(string id);

    /// <summary>从回收站恢复。</summary>
    void Restore(string id);

    /// <summary>永久删除（连同文件）。</summary>
    void Purge(string id);

    /// <summary>清理回收站中超过 <paramref name="maxAge"/> 的条目。</summary>
    void PurgeExpiredTrash(TimeSpan maxAge);

    void SetActive(string id);
}
