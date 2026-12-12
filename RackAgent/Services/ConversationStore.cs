using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using RackAgent.Models;

namespace RackAgent.Services;

/// <summary>
/// 多会话存储：<c>conversations/index.json</c> 存元数据，<c>conversations/&lt;id&gt;.json</c> 存正文，
/// <c>conversations/trash/&lt;id&gt;.json</c> 为回收站。
/// 布局与语义见 docs/conversation-history-design.md §3 / §3.5 / §7。
/// </summary>
/// <remarks>
/// 写入顺序固定为「先会话文件、后 index」：中途失败最多让 index 的
/// <c>messageCount/updatedAt</c> 落后，不会丢会话正文。
/// 除参数错误外不向调用方抛异常，失败时返回空列表 / <c>null</c> 并记 <see cref="Debug.WriteLine(string)"/>。
/// </remarks>
public sealed class ConversationStore : IConversationStore
{
    private const int IndexVersion = 1;
    private const string IndexFileName = "index.json";
    private const string TrashFolderName = "trash";
    private const string LegacyFileName = "conversation.json";
    private const string LegacyBackupSuffix = ".bak";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,

        // ConversationSummary.IsDeleted 是派生属性，只用于内存判断，不落 index.json。
        IgnoreReadOnlyProperties = true,
    };

    private readonly string _indexFilePath;
    private readonly string _trashDirectory;
    private readonly string _legacyFilePath;

    /// <summary>创建存储并尝试把旧版单文件会话迁移到会话目录。</summary>
    public ConversationStore()
    {
        RootDirectory = Path.Combine(AppDataPaths.Root, "conversations");
        _trashDirectory = Path.Combine(RootDirectory, TrashFolderName);
        _indexFilePath = Path.Combine(RootDirectory, IndexFileName);
        _legacyFilePath = Path.Combine(AppDataPaths.Root, LegacyFileName);

        try
        {
            Directory.CreateDirectory(RootDirectory);
        }
        catch (Exception ex)
        {
            Log("创建会话目录失败", ex);
        }

        MigrateLegacyIfNeeded();
    }

    /// <inheritdoc />
    public string RootDirectory { get; }

    /// <inheritdoc />
    public string? LastActiveId
    {
        get
        {
            try
            {
                return LoadIndex().LastActiveId;
            }
            catch (Exception ex)
            {
                Log("读取 lastActiveId 失败", ex);
                return null;
            }
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<ConversationSummary> List()
    {
        try
        {
            var index = LoadIndex();
            return index.Conversations
                .Where(summary => summary.DeletedAt is null)
                .OrderByDescending(summary => summary.UpdatedAt)
                .ToList();
        }
        catch (Exception ex)
        {
            Log("读取会话列表失败", ex);
            return Array.Empty<ConversationSummary>();
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<ConversationSummary> ListDeleted()
    {
        try
        {
            var index = LoadIndex();
            return index.Conversations
                .Where(summary => summary.DeletedAt is not null)
                .OrderByDescending(summary => summary.DeletedAt)
                .ToList();
        }
        catch (Exception ex)
        {
            Log("读取回收站列表失败", ex);
            return Array.Empty<ConversationSummary>();
        }
    }

    /// <inheritdoc />
    public ConversationDocument? Load(string id)
    {
        if (!IsValidId(id))
        {
            return null;
        }

        // 只读活动会话文件：已移入回收站的会话不属于活动列表，
        // 返回正文会让「LastActiveId 失效时的兜底」误判为可用会话（设计 §5.1）。
        var document = ReadDocument(ConversationFilePath(id));
        if (document is null)
        {
            return null;
        }

        document.Id = id;
        document.Messages ??= new List<PersistedMessage>();
        return document;
    }

    /// <inheritdoc />
    public ConversationDocument Create(string title)
    {
        var id = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.Now;
        var document = new ConversationDocument
        {
            Id = id,
            Messages = new List<PersistedMessage>(),
        };
        var summary = new ConversationSummary
        {
            Id = id,
            Title = string.IsNullOrWhiteSpace(title) ? ConversationTitles.Default : title.Trim(),
            CreatedAt = now,
            UpdatedAt = now,
            MessageCount = 0,
        };

        try
        {
            WriteDocument(document);
        }
        catch (Exception ex)
        {
            Log("新建会话写入正文失败", ex);
            return document;
        }

        try
        {
            var index = LoadIndex();
            index.Conversations.RemoveAll(item => string.Equals(item.Id, id, StringComparison.Ordinal));
            index.Conversations.Add(summary);
            index.LastActiveId = id;
            WriteIndex(index);
        }
        catch (Exception ex)
        {
            Log("新建会话写入索引失败", ex);
        }

        return document;
    }

    /// <inheritdoc />
    public bool Save(ConversationDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!IsValidId(document.Id))
        {
            throw new ArgumentException("会话 id 无效。", nameof(document));
        }

        ConversationIndex index;
        ConversationSummary? summary;
        try
        {
            index = LoadIndex();
            summary = Find(index, document.Id);
            if (summary is not null && summary.DeletedAt is not null)
            {
                Log($"会话已在回收站，忽略保存：{document.Id}");
                return true;
            }
        }
        catch (Exception ex)
        {
            Log("保存前读取索引失败，已取消保存", ex);
            return false;
        }

        try
        {
            WriteDocument(document);
        }
        catch (Exception ex)
        {
            Log("会话正文写入失败，已跳过索引更新", ex);
            return false;
        }

        var now = DateTimeOffset.Now;
        if (summary is null)
        {
            summary = new ConversationSummary
            {
                Id = document.Id,
                CreatedAt = now,
            };
            index.Conversations.Add(summary);
            if (string.IsNullOrEmpty(index.LastActiveId))
            {
                index.LastActiveId = document.Id;
            }
        }

        // 只有仍是「自动标题」时才重生成，避免覆盖用户手动改过的标题（设计 §4.2）。
        if (ConversationTitles.IsAutoGenerated(summary.Title))
        {
            summary.Title = ConversationTitles.Build(document.Messages);
        }

        // UpdatedAt 表示「最后一次对话活动」，不是「最后一次落盘」：
        // 切换会话时也会保存以持久化会话状态，但消息条数没变就不该刷新时间、也不该重排列表。
        var messageCount = document.Messages?.Count ?? 0;
        if (messageCount != summary.MessageCount)
        {
            summary.UpdatedAt = now;
        }

        summary.MessageCount = messageCount;
        summary.ProviderId = document.ProviderId;
        summary.ModelId = document.ModelId;

        try
        {
            WriteIndex(index);
        }
        catch (Exception ex)
        {
            Log("会话索引写入失败", ex);
            return false;
        }

        return true;
    }

    /// <inheritdoc />
    public void Rename(string id, string title)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (!IsValidId(id))
        {
            throw new ArgumentException("会话 id 无效。", nameof(id));
        }

        var normalized = string.IsNullOrWhiteSpace(title) ? ConversationTitles.Default : title.Trim();
        try
        {
            var index = LoadIndex();
            var summary = Find(index, id);
            if (summary is null)
            {
                Log($"重命名失败，会话不存在：{id}");
                return;
            }

            if (summary.DeletedAt is not null)
            {
                Log($"重命名失败，会话在回收站：{id}");
                return;
            }

            summary.Title = normalized;
            WriteIndex(index);
        }
        catch (Exception ex)
        {
            Log($"重命名会话失败：{id}", ex);
        }
    }

    /// <inheritdoc />
    public void Delete(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (!IsValidId(id))
        {
            throw new ArgumentException("会话 id 无效。", nameof(id));
        }

        try
        {
            var index = LoadIndex();
            var summary = Find(index, id);
            if (summary is null)
            {
                Log($"删除失败，会话不存在：{id}");
                return;
            }

            if (summary.DeletedAt is not null)
            {
                return;
            }

            var activePath = ConversationFilePath(id);
            var trashPath = TrashFilePath(id);
            if (File.Exists(activePath))
            {
                try
                {
                    Directory.CreateDirectory(_trashDirectory);
                    File.Move(activePath, trashPath, overwrite: true);
                }
                catch (Exception ex)
                {
                    Log($"移入回收站失败：{id}", ex);
                    return;
                }
            }
            else if (!File.Exists(trashPath))
            {
                Log($"删除失败，会话文件不存在：{id}");
                return;
            }

            summary.DeletedAt = DateTimeOffset.Now;
            try
            {
                WriteIndex(index);
            }
            catch (Exception ex)
            {
                Log($"删除后写索引失败：{id}", ex);
            }
        }
        catch (Exception ex)
        {
            Log($"删除会话失败：{id}", ex);
        }
    }

    /// <inheritdoc />
    public void Restore(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (!IsValidId(id))
        {
            throw new ArgumentException("会话 id 无效。", nameof(id));
        }

        try
        {
            var index = LoadIndex();
            var summary = Find(index, id);
            if (summary is null)
            {
                Log($"恢复失败，会话不存在：{id}");
                return;
            }

            var activePath = ConversationFilePath(id);
            var trashPath = TrashFilePath(id);
            if (File.Exists(trashPath))
            {
                try
                {
                    File.Move(trashPath, activePath, overwrite: true);
                }
                catch (Exception ex)
                {
                    Log($"从回收站恢复文件失败：{id}", ex);
                    return;
                }
            }
            else if (!File.Exists(activePath))
            {
                Log($"恢复失败，回收站中找不到会话文件：{id}");
                return;
            }

            if (summary.DeletedAt is null)
            {
                return;
            }

            summary.DeletedAt = null;
            try
            {
                WriteIndex(index);
            }
            catch (Exception ex)
            {
                Log($"恢复后写索引失败：{id}", ex);
            }
        }
        catch (Exception ex)
        {
            Log($"恢复会话失败：{id}", ex);
        }
    }

    /// <inheritdoc />
    public void Purge(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (!IsValidId(id))
        {
            throw new ArgumentException("会话 id 无效。", nameof(id));
        }

        try
        {
            var index = LoadIndex();
            var summary = Find(index, id);

            // 两个位置都尝试清理：会话可能因半途失败同时残留在回收站与正文目录。
            var activeDeleted = TryDeleteFile(ConversationFilePath(id));
            var trashDeleted = TryDeleteFile(TrashFilePath(id));
            if (!activeDeleted || !trashDeleted)
            {
                Log($"永久删除失败，文件正被占用：{id}");
                return;
            }

            if (summary is null)
            {
                return;
            }

            index.Conversations.Remove(summary);
            if (string.Equals(index.LastActiveId, id, StringComparison.Ordinal))
            {
                index.LastActiveId = null;
            }

            try
            {
                WriteIndex(index);
            }
            catch (Exception ex)
            {
                Log($"永久删除后写索引失败：{id}", ex);
            }
        }
        catch (Exception ex)
        {
            Log($"永久删除会话失败：{id}", ex);
        }
    }

    /// <inheritdoc />
    public void PurgeExpiredTrash(TimeSpan maxAge)
    {
        if (maxAge < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAge), "回收站保留时长不能为负数。");
        }

        try
        {
            var index = LoadIndex();
            var cutoff = DateTimeOffset.Now - maxAge;
            var expired = index.Conversations
                .Where(summary => summary.DeletedAt is not null && summary.DeletedAt.Value <= cutoff)
                .ToList();
            if (expired.Count == 0)
            {
                return;
            }

            var removed = new List<ConversationSummary>();
            foreach (var summary in expired)
            {
                // 回收站文件是本体；正文目录的同名文件只可能来自异常状态，一并清掉。
                var trashDeleted = TryDeleteFile(TrashFilePath(summary.Id));
                var activeDeleted = TryDeleteFile(ConversationFilePath(summary.Id));
                if (!trashDeleted || !activeDeleted)
                {
                    Log($"清理过期回收站条目失败，文件正被占用：{summary.Id}");
                    continue;
                }

                removed.Add(summary);
            }

            if (removed.Count == 0)
            {
                return;
            }

            foreach (var summary in removed)
            {
                index.Conversations.Remove(summary);
                if (string.Equals(index.LastActiveId, summary.Id, StringComparison.Ordinal))
                {
                    index.LastActiveId = null;
                }
            }

            try
            {
                WriteIndex(index);
            }
            catch (Exception ex)
            {
                Log("清理过期回收站后写索引失败", ex);
            }
        }
        catch (Exception ex)
        {
            Log("清理过期回收站失败", ex);
        }
    }

    /// <inheritdoc />
    public void SetActive(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (!IsValidId(id))
        {
            throw new ArgumentException("会话 id 无效。", nameof(id));
        }

        try
        {
            var index = LoadIndex();
            var summary = Find(index, id);
            if (summary is null || summary.DeletedAt is not null)
            {
                Log($"无法设为当前会话：{id}");
                return;
            }

            if (string.Equals(index.LastActiveId, id, StringComparison.Ordinal))
            {
                return;
            }

            index.LastActiveId = id;
            WriteIndex(index);
        }
        catch (Exception ex)
        {
            Log($"设置当前会话失败：{id}", ex);
        }
    }

    private static ConversationSummary? Find(ConversationIndex index, string id) =>
        index.Conversations.FirstOrDefault(
            summary => string.Equals(summary.Id, id, StringComparison.Ordinal));

    /// <summary>读取索引；缺失或损坏时扫描会话目录重建（设计 §3.4 / §7）。</summary>
    private ConversationIndex LoadIndex()
    {
        if (TryReadIndex(out var index))
        {
            NormalizeIndex(index);
            return index;
        }

        Debug.WriteLine($"[ConversationStore] 索引缺失或损坏，开始从会话文件重建：{_indexFilePath}");
        return RebuildIndex();
    }

    private bool TryReadIndex(out ConversationIndex index)
    {
        index = new ConversationIndex();
        try
        {
            if (!File.Exists(_indexFilePath))
            {
                return false;
            }

            var json = File.ReadAllText(_indexFilePath);
            var loaded = JsonSerializer.Deserialize<ConversationIndex>(json, SerializerOptions);
            if (loaded is null)
            {
                Log("索引内容为空，将从会话文件重建");
                return false;
            }

            index = loaded;
            return true;
        }
        catch (Exception ex)
        {
            Log("索引读取/解析失败，将从会话文件重建", ex);
            return false;
        }
    }

    private static void NormalizeIndex(ConversationIndex index)
    {
        if (index.Version <= 0)
        {
            index.Version = IndexVersion;
        }

        index.Conversations ??= new List<ConversationSummary>();
        index.Conversations.RemoveAll(summary => summary is null || string.IsNullOrWhiteSpace(summary.Id));

        foreach (var summary in index.Conversations)
        {
            if (string.IsNullOrWhiteSpace(summary.Title))
            {
                summary.Title = ConversationTitles.Default;
            }
        }
    }

    /// <summary>
    /// 扫描 <c>conversations\*.json</c>（含 trash）重建索引：标题取首条用户消息，
    /// 条数取消息数，时间优先取消息时间戳，缺失时退回文件写入时间。
    /// 重建后会尽力写回 <c>index.json</c>，写失败不影响本次调用。
    /// </summary>
    private ConversationIndex RebuildIndex()
    {
        var index = new ConversationIndex { Version = IndexVersion };
        try
        {
            foreach (var path in EnumerateSessionFiles(RootDirectory))
            {
                var id = Path.GetFileNameWithoutExtension(path);
                if (!IsValidId(id))
                {
                    Log($"跳过文件名非法的会话文件：{path}");
                    continue;
                }

                var document = ReadDocument(path);
                if (document is null)
                {
                    Log($"跳过损坏的会话文件：{path}");
                    continue;
                }

                index.Conversations.Add(CreateSummary(id, document, GetLastWriteTime(path), null));
            }

            foreach (var path in EnumerateSessionFiles(_trashDirectory))
            {
                var id = Path.GetFileNameWithoutExtension(path);
                if (!IsValidId(id))
                {
                    Log($"跳过文件名非法的回收站文件：{path}");
                    continue;
                }

                if (index.Conversations.Any(summary => string.Equals(summary.Id, id, StringComparison.Ordinal)))
                {
                    continue;
                }

                var document = ReadDocument(path);
                if (document is null)
                {
                    Log($"跳过损坏的回收站文件：{path}");
                    continue;
                }

                // 回收站文件没有额外时间戳，用文件写入时间近似 deletedAt。
                var deletedAt = GetLastWriteTime(path);
                index.Conversations.Add(CreateSummary(id, document, deletedAt, deletedAt));
            }

            index.LastActiveId = index.Conversations
                .Where(summary => summary.DeletedAt is null)
                .OrderByDescending(summary => summary.UpdatedAt)
                .Select(summary => summary.Id)
                .FirstOrDefault();

            try
            {
                WriteIndex(index);
            }
            catch (Exception ex)
            {
                Log("重建后的索引写入失败（本次仍在内存中可用）", ex);
            }
        }
        catch (Exception ex)
        {
            Log("重建会话索引失败", ex);
        }

        return index;
    }

    private static ConversationSummary CreateSummary(
        string id,
        ConversationDocument document,
        DateTimeOffset fallbackTime,
        DateTimeOffset? deletedAt)
    {
        var messages = document.Messages;
        var createdAt = messages.Count > 0 ? EffectiveTime(messages[0].Timestamp, fallbackTime) : fallbackTime;
        var updatedAt = messages.Count > 0 ? EffectiveTime(messages[^1].Timestamp, fallbackTime) : fallbackTime;
        if (updatedAt < createdAt)
        {
            updatedAt = createdAt;
        }

        return new ConversationSummary
        {
            Id = id,
            Title = ConversationTitles.Build(messages),
            CreatedAt = createdAt,
            UpdatedAt = updatedAt,
            DeletedAt = deletedAt,
            MessageCount = messages.Count,
            ProviderId = document.ProviderId,
            ModelId = document.ModelId,
        };
    }

    /// <summary>旧文件缺时间戳时，<see cref="DateTimeOffset"/> 的默认值没有意义，退回文件时间。</summary>
    private static DateTimeOffset EffectiveTime(DateTimeOffset value, DateTimeOffset fallback) =>
        value == default ? fallback : value;

    /// <summary>会话文件：先写 <c>.tmp</c> 再原子替换（设计 §3.4）。</summary>
    private void WriteDocument(ConversationDocument document)
    {
        var json = JsonSerializer.Serialize(document, SerializerOptions);
        WriteAtomic(ConversationFilePath(document.Id), json);
    }

    /// <summary>索引：同样原子替换；调用方保证在会话文件之后写。</summary>
    private void WriteIndex(ConversationIndex index)
    {
        index.Version = IndexVersion;
        NormalizeIndex(index);
        var json = JsonSerializer.Serialize(index, SerializerOptions);
        WriteAtomic(_indexFilePath, json);
    }

    private ConversationDocument? ReadDocument(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var json = File.ReadAllText(path);
            var document = JsonSerializer.Deserialize<ConversationDocument>(json, SerializerOptions);
            if (document is null)
            {
                return null;
            }

            document.Messages ??= new List<PersistedMessage>();
            return document;
        }
        catch (Exception ex)
        {
            Log($"会话文件读取/解析失败：{path}", ex);
            return null;
        }
    }

    private static string[] EnumerateSessionFiles(string directory)
    {
        try
        {
            if (!Directory.Exists(directory))
            {
                return Array.Empty<string>();
            }

            return Directory
                .EnumerateFiles(directory, "*.json", SearchOption.TopDirectoryOnly)
                .Where(path => !string.Equals(Path.GetFileName(path), IndexFileName, StringComparison.OrdinalIgnoreCase))
                .ToArray();
        }
        catch (Exception ex)
        {
            Log($"枚举会话文件失败：{directory}", ex);
            return Array.Empty<string>();
        }
    }

    private static DateTimeOffset GetLastWriteTime(string path)
    {
        try
        {
            return new DateTimeOffset(File.GetLastWriteTime(path));
        }
        catch (Exception ex)
        {
            Log($"读取文件时间失败：{path}", ex);
            return DateTimeOffset.Now;
        }
    }

    private static bool TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }

            return true;
        }
        catch (Exception ex)
        {
            Log($"删除文件失败：{path}", ex);
            return false;
        }
    }

    private static void WriteAtomic(string path, string content)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = path + ".tmp";
        File.WriteAllText(tempPath, content);
        File.Move(tempPath, path, overwrite: true);
    }

    private string ConversationFilePath(string id) => Path.Combine(RootDirectory, id + ".json");

    private string TrashFilePath(string id) => Path.Combine(_trashDirectory, id + ".json");

    /// <summary>id 同时是文件名，必须拒绝路径分隔符等非法字符（防止越出会话目录）。</summary>
    private static bool IsValidId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        return id != "." &&
               id != ".." &&
               id.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
               !id.EndsWith(' ') &&
               !id.EndsWith('.');
    }

    /// <summary>迁移旧版单文件会话（设计 §7）；任何失败都只记日志，不影响启动。</summary>
    private void MigrateLegacyIfNeeded()
    {
        try
        {
            if (!File.Exists(_legacyFilePath) || File.Exists(_indexFilePath))
            {
                return;
            }

            ConversationSnapshot? snapshot;
            try
            {
                var json = File.ReadAllText(_legacyFilePath);
                snapshot = JsonSerializer.Deserialize<ConversationSnapshot>(json, SerializerOptions);
            }
            catch (Exception ex)
            {
                Log("旧版会话文件解析失败，跳过迁移", ex);
                return;
            }

            if (snapshot is null)
            {
                Log("旧版会话文件内容为空，跳过迁移");
                return;
            }

            var timestamp = GetLastWriteTime(_legacyFilePath);
            var id = Guid.NewGuid().ToString("N");
            var document = new ConversationDocument
            {
                Id = id,
                Messages = snapshot.Messages ?? new List<PersistedMessage>(),
                SessionJson = snapshot.SessionJson,
            };
            var summary = new ConversationSummary
            {
                Id = id,
                Title = ConversationTitles.Build(document.Messages),
                CreatedAt = timestamp,
                UpdatedAt = timestamp,
                MessageCount = document.Messages.Count,
            };
            var index = new ConversationIndex
            {
                Version = IndexVersion,
                LastActiveId = id,
            };
            index.Conversations.Add(summary);

            try
            {
                WriteDocument(document);
                WriteIndex(index);
            }
            catch (Exception ex)
            {
                // 迁移写盘失败时清掉半成品，保留旧文件，下次启动重试。
                TryDeleteFile(ConversationFilePath(id));
                Log("旧版会话迁移写盘失败，跳过迁移", ex);
                return;
            }

            try
            {
                File.Move(_legacyFilePath, _legacyFilePath + LegacyBackupSuffix, overwrite: true);
            }
            catch (Exception ex)
            {
                // 数据已迁移完成；.bak 只是保留副本，改不动不影响使用。
                Log("旧版会话文件改名为 .bak 失败", ex);
            }
        }
        catch (Exception ex)
        {
            Log("旧版会话迁移失败，按无历史启动", ex);
        }
    }

    private static void Log(string message, Exception? exception = null)
    {
        Debug.WriteLine(exception is null
            ? $"[ConversationStore] {message}"
            : $"[ConversationStore] {message}：{exception.Message}");
    }

    /// <summary><c>index.json</c> 的结构（设计 §3.2）。</summary>
    private sealed class ConversationIndex
    {
        public int Version { get; set; } = IndexVersion;

        public string? LastActiveId { get; set; }

        public List<ConversationSummary> Conversations { get; set; } = new();
    }
}
