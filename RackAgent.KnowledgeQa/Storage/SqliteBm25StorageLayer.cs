using Microsoft.Data.Sqlite;

namespace RackAgent.KnowledgeQa.Storage;

/// <summary>层三：SQLite + FTS5 文档级 BM25 初筛（仅 sqlite_bm25 启用）。</summary>
public sealed class SqliteBm25StorageLayer : IStorageLayer
{
    private readonly IKnowledgeQaTokenizer _tokenizer;
    private readonly string? _databasePath;
    private readonly ILogger? _logger;
    private readonly Func<SqliteConnection, bool> _fts5Probe;

    public SqliteBm25StorageLayer(
        IKnowledgeQaTokenizer? tokenizer = null,
        string? databasePath = null,
        ILogger? logger = null,
        Func<SqliteConnection, bool>? fts5Probe = null)
    {
        _tokenizer = tokenizer ?? new KnowledgeQaTokenizer();
        _databasePath = databasePath;
        _logger = logger;
        _fts5Probe = fts5Probe ?? DefaultFts5Probe;
    }

    public string Name => "sqlite_bm25";

    public string DatabasePath => _databasePath ?? KnowledgeQaPaths.DatabaseFile;

    private SqliteStorageLayer Sqlite => new(_databasePath, _logger);

    public static bool DefaultFts5Probe(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT sqlite_compileoption_used('ENABLE_FTS5');";
        var result = command.ExecuteScalar();
        return result is long value ? value == 1 : Convert.ToInt64(result) == 1;
    }

    public bool IsFts5Available()
    {
        using var connection = Sqlite.OpenConnection();
        return _fts5Probe(connection);
    }

    public void EnsureAvailable()
    {
        bool available;
        try
        {
            available = IsFts5Available();
        }
        catch (Exception ex)
        {
            throw new KnowledgeQaStorageException($"检查 SQLite FTS5 支持失败：{ex.Message}", ex);
        }

        if (!available)
        {
            throw new KnowledgeQaStorageException("当前 SQLite 未启用 FTS5，无法进入 sqlite_bm25 模式；请改用 sqlite 或更换构建。");
        }
    }

    private void EnsureFtsTable(SqliteConnection connection)
    {
        if (!_fts5Probe(connection))
        {
            throw new KnowledgeQaStorageException("当前 SQLite 未启用 FTS5，无法进入 sqlite_bm25 模式；请改用 sqlite 或更换构建。");
        }

        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE VIRTUAL TABLE IF NOT EXISTS docs_fts USING fts5(
                doc_id UNINDEXED,
                title,
                module_name,
                summary,
                doc_type,
                tokenize = 'unicode61'
            );
            """;
        command.ExecuteNonQuery();
    }

    public async Task WriteAsync(DocumentBundle bundle, CancellationToken ct = default)
    {
        await Task.Run(() =>
        {
            EnsureAvailable();
            using var connection = Sqlite.OpenConnection();
            EnsureFtsTable(connection);
            using var transaction = connection.BeginTransaction(deferred: false);
            try
            {
                InsertFtsRow(connection, transaction, bundle.Info);
                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }, ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string docId, CancellationToken ct = default)
    {
        await Task.Run(() =>
        {
            if (!File.Exists(DatabasePath))
            {
                return;
            }

            EnsureAvailable();
            using var connection = Sqlite.OpenConnection();
            if (!FtsTableExists(connection))
            {
                return;
            }

            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM docs_fts WHERE doc_id = $docId;";
            command.Parameters.AddWithValue("$docId", docId);
            command.ExecuteNonQuery();
        }, ct).ConfigureAwait(false);
    }

    public async Task RebuildAsync(IEnumerable<DocumentBundle> bundles, CancellationToken ct = default)
    {
        var list = bundles.ToList();
        await Task.Run(() =>
        {
            EnsureAvailable();
            using var connection = Sqlite.OpenConnection();
            EnsureFtsTable(connection);
            using var transaction = connection.BeginTransaction(deferred: false);
            try
            {
                using (var clear = connection.CreateCommand())
                {
                    clear.Transaction = transaction;
                    clear.CommandText = "DELETE FROM docs_fts;";
                    clear.ExecuteNonQuery();
                }

                foreach (var bundle in list)
                {
                    ct.ThrowIfCancellationRequested();
                    InsertFtsRow(connection, transaction, bundle.Info);
                }

                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }, ct).ConfigureAwait(false);
    }

    private void InsertFtsRow(SqliteConnection connection, SqliteTransaction transaction, KnowledgeQaDocumentInfo info)
    {
        using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM docs_fts WHERE doc_id = $docId;";
            delete.Parameters.AddWithValue("$docId", info.DocId);
            delete.ExecuteNonQuery();
        }

        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO docs_fts(doc_id, title, module_name, summary, doc_type)
            VALUES ($docId, $title, $moduleName, $summary, $docType);
            """;
        insert.Parameters.AddWithValue("$docId", info.DocId);
        insert.Parameters.AddWithValue("$title", KnowledgeQaTokenizer.TokenizeForIndexString(info.Title));
        insert.Parameters.AddWithValue("$moduleName", KnowledgeQaTokenizer.TokenizeForIndexString(info.ModuleName));
        insert.Parameters.AddWithValue("$summary", KnowledgeQaTokenizer.TokenizeForIndexString(info.Summary));
        insert.Parameters.AddWithValue("$docType", KnowledgeQaTokenizer.TokenizeForIndexString(info.DocType));
        insert.ExecuteNonQuery();
    }

    /// <summary>文档级 BM25 初筛。用户原文不会进入 MATCH：只使用 tokenizer 产出并逐词加引号。</summary>
    public IReadOnlyList<string> SearchDocumentIds(
        string query,
        int limit,
        string? moduleFilter = null,
        IReadOnlyCollection<string>? allowedDocIds = null)
    {
        var tokens = _tokenizer.TokenizeQuery(query)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (tokens.Count == 0 || limit <= 0)
        {
            return Array.Empty<string>();
        }

        if (allowedDocIds is not null && allowedDocIds.Count == 0)
        {
            return Array.Empty<string>();
        }

        if (!File.Exists(DatabasePath))
        {
            return Array.Empty<string>();
        }

        var matchExpression = string.Join(
            " OR ",
            tokens.Select(token => "\"" + token.Replace("\"", "\"\"") + "\""));
        var normalizedModule = string.IsNullOrWhiteSpace(moduleFilter) ? null : moduleFilter.Trim().ToLowerInvariant();

        try
        {
            using var connection = Sqlite.OpenConnection(readOnly: true);
            if (!FtsTableExists(connection))
            {
                return Array.Empty<string>();
            }

            using var command = connection.CreateCommand();
            var sql = new System.Text.StringBuilder("""
                SELECT d.doc_id
                FROM docs_fts
                JOIN docs d ON d.doc_id = docs_fts.doc_id
                WHERE docs_fts MATCH $q
                  AND d.is_active = 1
                  AND ($module IS NULL OR lower(trim(d.module_name)) = $module)
                """);
            if (allowedDocIds is not null)
            {
                var placeholders = new List<string>();
                var index = 0;
                foreach (var docId in allowedDocIds)
                {
                    var parameterName = "$allowed" + index++;
                    placeholders.Add(parameterName);
                    command.Parameters.AddWithValue(parameterName, docId);
                }

                sql.Append(" AND d.doc_id IN (").Append(string.Join(", ", placeholders)).Append(')');
            }

            sql.Append("\nORDER BY bm25(docs_fts)\nLIMIT $limit;");
            command.CommandText = sql.ToString();
            command.Parameters.AddWithValue("$q", matchExpression);
            command.Parameters.AddWithValue("$limit", limit);
            command.Parameters.AddWithValue("$module", (object?)normalizedModule ?? DBNull.Value);
            var result = new List<string>();
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                result.Add(reader.GetString(0));
            }

            return result;
        }
        catch (SqliteException ex)
        {
            _logger?.LogWarning(ex, "BM25 查询失败");
            return Array.Empty<string>();
        }
    }

    public static async Task DropFtsAsync(string? databasePath = null, CancellationToken ct = default)
    {
        var path = databasePath ?? KnowledgeQaPaths.DatabaseFile;
        if (!File.Exists(path))
        {
            return;
        }

        await Task.Run(() =>
        {
            using var connection = new SqliteStorageLayer(path).OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE IF EXISTS docs_fts;";
            command.ExecuteNonQuery();
        }, ct).ConfigureAwait(false);
    }

    public static bool FtsTableExists(string? databasePath = null)
    {
        var path = databasePath ?? KnowledgeQaPaths.DatabaseFile;
        if (!File.Exists(path))
        {
            return false;
        }

        using var connection = new SqliteStorageLayer(path).OpenConnection(readOnly: true);
        return FtsTableExists(connection);
    }

    private static bool FtsTableExists(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='docs_fts';";
        return Convert.ToInt64(command.ExecuteScalar()) > 0;
    }

    public long CountFtsRows()
    {
        if (!File.Exists(DatabasePath))
        {
            return 0;
        }

        using var connection = Sqlite.OpenConnection(readOnly: true);
        if (!FtsTableExists(connection))
        {
            return 0;
        }

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM docs_fts;";
        return Convert.ToInt64(command.ExecuteScalar());
    }
}
