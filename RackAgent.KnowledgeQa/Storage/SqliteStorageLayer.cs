using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace RackAgent.KnowledgeQa.Storage;

public sealed record SqliteIndexValidation(bool IsValid, string? Reason);

/// <summary>层二：SQLite 派生索引。只从 bundle 写入，可随时从 JSON 重建。</summary>
public sealed class SqliteStorageLayer : IStorageLayer, IKnowledgeQaRepository
{
    private readonly string? _databasePath;
    private readonly ILogger? _logger;

    public SqliteStorageLayer(string? databasePath = null, ILogger? logger = null)
    {
        _databasePath = databasePath;
        _logger = logger;
    }

    public string Name => "sqlite";

    public string DatabasePath => _databasePath ?? KnowledgeQaPaths.DatabaseFile;

    public SqliteConnection OpenConnection(bool readOnly = false)
    {
        if (!readOnly)
        {
            var directory = Path.GetDirectoryName(DatabasePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true,
            Pooling = false,
        };
        var connection = new SqliteConnection(builder.ToString());
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;";
            command.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public void EnsureSchema()
    {
        using var connection = OpenConnection();
        EnsureSchema(connection);
    }

    private static void EnsureSchema(SqliteConnection connection)
    {
        using (var journal = connection.CreateCommand())
        {
            journal.CommandText = "PRAGMA journal_mode = WAL;";
            journal.ExecuteNonQuery();
        }

        var existingVersion = TryReadSchemaVersion(connection);
        if (existingVersion != KnowledgeQaConstants.SchemaVersion)
        {
            using var drop = connection.CreateCommand();
            drop.CommandText = """
                DROP TABLE IF EXISTS docs_fts;
                DROP TABLE IF EXISTS chunks;
                DROP TABLE IF EXISTS images;
                DROP TABLE IF EXISTS trees;
                DROP TABLE IF EXISTS docs;
                DROP TABLE IF EXISTS meta;
                """;
            drop.ExecuteNonQuery();
            CreateSchema(connection);
        }
        else
        {
            CreateSchema(connection);
        }
    }

    private static int? TryReadSchemaVersion(SqliteConnection connection)
    {
        using var exists = connection.CreateCommand();
        exists.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='meta';";
        var count = Convert.ToInt64(exists.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (count == 0)
        {
            return null;
        }

        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT value FROM meta WHERE key = 'schema_version';";
            var value = command.ExecuteScalar() as string;
            return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var version) ? version : null;
        }
        catch
        {
            return null;
        }
    }

    private static void CreateSchema(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS meta (
                key   TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS docs (
                doc_id        TEXT PRIMARY KEY,
                doc_key       TEXT NOT NULL,
                title         TEXT NOT NULL,
                module_name   TEXT,
                doc_type      TEXT,
                version       TEXT NOT NULL,
                summary       TEXT,
                source_file   TEXT NOT NULL,
                source_sha256 TEXT NOT NULL,
                locator_kind  TEXT NOT NULL CHECK (locator_kind IN ('page','paragraph')),
                is_active     INTEGER NOT NULL DEFAULT 1 CHECK (is_active IN (0,1)),
                indexed_at    TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_docs_candidates ON docs(is_active, doc_key);

            CREATE TABLE IF NOT EXISTS trees (
                doc_id          TEXT NOT NULL REFERENCES docs(doc_id) ON DELETE CASCADE,
                node_id         TEXT NOT NULL,
                parent_node_id  TEXT,
                ordinal         INTEGER NOT NULL,
                title           TEXT NOT NULL,
                section_path    TEXT NOT NULL,
                locator_start   INTEGER NOT NULL,
                locator_end     INTEGER NOT NULL,
                summary         TEXT NOT NULL DEFAULT '',
                image_ids_json  TEXT NOT NULL DEFAULT '[]',
                PRIMARY KEY (doc_id, node_id)
            );

            CREATE TABLE IF NOT EXISTS images (
                image_id      TEXT PRIMARY KEY,
                doc_id        TEXT NOT NULL REFERENCES docs(doc_id) ON DELETE CASCADE,
                page_no       INTEGER,
                section_path  TEXT,
                bbox_json     TEXT,
                width         INTEGER NOT NULL,
                height        INTEGER NOT NULL,
                format        TEXT NOT NULL,
                sha256        TEXT NOT NULL,
                storage_path  TEXT NOT NULL,
                caption       TEXT,
                caption_model TEXT,
                UNIQUE (doc_id, sha256)
            );
            CREATE INDEX IF NOT EXISTS ix_images_doc_page ON images(doc_id, page_no);

            CREATE TABLE IF NOT EXISTS chunks (
                chunk_id        TEXT PRIMARY KEY,
                parent_id       TEXT REFERENCES chunks(chunk_id) ON DELETE CASCADE,
                doc_id          TEXT NOT NULL REFERENCES docs(doc_id) ON DELETE CASCADE,
                node_id         TEXT NOT NULL,
                chunk_kind      TEXT NOT NULL CHECK (chunk_kind IN ('parent','child')),
                ordinal         INTEGER NOT NULL,
                section_path    TEXT NOT NULL,
                locator_start   INTEGER NOT NULL,
                locator_end     INTEGER NOT NULL,
                text            TEXT NOT NULL,
                image_ids_json  TEXT NOT NULL DEFAULT '[]',
                UNIQUE (doc_id, node_id, chunk_kind, ordinal)
            );
            CREATE INDEX IF NOT EXISTS ix_chunks_node ON chunks(doc_id, node_id);

            INSERT INTO meta(key, value) VALUES ('schema_version', '1')
                ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        command.ExecuteNonQuery();
    }

    public async Task WriteAsync(DocumentBundle bundle, CancellationToken ct = default)
    {
        try
        {
            await Task.Run(() =>
            {
                using var connection = OpenConnection();
                EnsureSchema(connection);
                using var transaction = connection.BeginTransaction(deferred: false);
                try
                {
                    WriteBundle(connection, transaction, bundle);
                    transaction.Commit();
                }
                catch
                {
                    transaction.Rollback();
                    throw;
                }
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (KnowledgeQaStorageException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new KnowledgeQaStorageException($"写入 SQLite 索引失败：{ex.Message}", ex);
        }
    }

    public async Task DeleteAsync(string docId, CancellationToken ct = default)
    {
        await Task.Run(() =>
        {
            if (!File.Exists(DatabasePath))
            {
                return;
            }

            using var connection = OpenConnection();
            EnsureSchema(connection);
            using var transaction = connection.BeginTransaction(deferred: false);
            try
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "DELETE FROM docs WHERE doc_id = $docId;";
                command.Parameters.AddWithValue("$docId", docId);
                command.ExecuteNonQuery();
                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }, ct).ConfigureAwait(false);
    }

    public async Task RebuildAsync(IEnumerable<DocumentBundle> bundles, CancellationToken ct = default)
    {
        var list = bundles.ToList();
        await Task.Run(() =>
        {
            using var connection = OpenConnection();
            EnsureSchema(connection);
            using var transaction = connection.BeginTransaction(deferred: false);
            try
            {
                using (var clear = connection.CreateCommand())
                {
                    clear.Transaction = transaction;
                    clear.CommandText = "DELETE FROM docs;";
                    clear.ExecuteNonQuery();
                }

                foreach (var bundle in list)
                {
                    ct.ThrowIfCancellationRequested();
                    WriteBundle(connection, transaction, bundle);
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

    /// <summary>替换版本时把同一 docKey 的其它版本标记为非活动（BM25 查询 join docs.is_active 过滤）。</summary>
    public async Task DeactivateOtherVersionsAsync(string docKey, string exceptDocId, CancellationToken ct = default)
    {
        await Task.Run(() =>
        {
            if (!File.Exists(DatabasePath))
            {
                return;
            }

            using var connection = OpenConnection();
            EnsureSchema(connection);
            using var transaction = connection.BeginTransaction(deferred: false);
            try
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "UPDATE docs SET is_active = 0 WHERE doc_key = $docKey AND doc_id <> $exceptDocId;";
                command.Parameters.AddWithValue("$docKey", docKey);
                command.Parameters.AddWithValue("$exceptDocId", exceptDocId);
                command.ExecuteNonQuery();
                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }, ct).ConfigureAwait(false);
    }

    private static void WriteBundle(SqliteConnection connection, SqliteTransaction transaction, DocumentBundle bundle)
    {
        var info = bundle.Info;
        using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM docs WHERE doc_id = $docId;";
            delete.Parameters.AddWithValue("$docId", info.DocId);
            delete.ExecuteNonQuery();
        }

        using (var doc = connection.CreateCommand())
        {
            doc.Transaction = transaction;
            doc.CommandText = """
                INSERT INTO docs(doc_id, doc_key, title, module_name, doc_type, version, summary,
                                 source_file, source_sha256, locator_kind, is_active, indexed_at)
                VALUES ($docId, $docKey, $title, $moduleName, $docType, $version, $summary,
                        $sourceFile, $sourceSha256, $locatorKind, $isActive, $indexedAt);
                """;
            doc.Parameters.AddWithValue("$docId", info.DocId);
            doc.Parameters.AddWithValue("$docKey", info.DocKey);
            doc.Parameters.AddWithValue("$title", info.Title);
            doc.Parameters.AddWithValue("$moduleName", (object?)info.ModuleName ?? DBNull.Value);
            doc.Parameters.AddWithValue("$docType", (object?)info.DocType ?? DBNull.Value);
            doc.Parameters.AddWithValue("$version", info.Version);
            doc.Parameters.AddWithValue("$summary", (object?)info.Summary ?? DBNull.Value);
            doc.Parameters.AddWithValue("$sourceFile", info.SourceFile);
            doc.Parameters.AddWithValue("$sourceSha256", info.SourceSha256);
            doc.Parameters.AddWithValue("$locatorKind", info.LocatorKind);
            doc.Parameters.AddWithValue("$isActive", info.IsActive ? 1 : 0);
            doc.Parameters.AddWithValue("$indexedAt", (info.IndexedAt ?? DateTimeOffset.UtcNow).ToString("O"));
            doc.ExecuteNonQuery();
        }

        using (var tree = connection.CreateCommand())
        {
            tree.Transaction = transaction;
            tree.CommandText = """
                INSERT INTO trees(doc_id, node_id, parent_node_id, ordinal, title, section_path,
                                  locator_start, locator_end, summary, image_ids_json)
                VALUES ($docId, $nodeId, $parentId, $ordinal, $title, $sectionPath,
                        $start, $end, $summary, $imageIds);
                """;
            var pDoc = tree.Parameters.Add("$docId", SqliteType.Text);
            var pNode = tree.Parameters.Add("$nodeId", SqliteType.Text);
            var pParent = tree.Parameters.Add("$parentId", SqliteType.Text);
            var pOrdinal = tree.Parameters.Add("$ordinal", SqliteType.Integer);
            var pTitle = tree.Parameters.Add("$title", SqliteType.Text);
            var pPath = tree.Parameters.Add("$sectionPath", SqliteType.Text);
            var pStart = tree.Parameters.Add("$start", SqliteType.Integer);
            var pEnd = tree.Parameters.Add("$end", SqliteType.Integer);
            var pSummary = tree.Parameters.Add("$summary", SqliteType.Text);
            var pImages = tree.Parameters.Add("$imageIds", SqliteType.Text);

            void InsertNode(TreeNode node, string? parentNodeId, int ordinal)
            {
                pDoc.Value = info.DocId;
                pNode.Value = node.NodeId;
                pParent.Value = (object?)parentNodeId ?? DBNull.Value;
                pOrdinal.Value = ordinal;
                pTitle.Value = node.Title;
                pPath.Value = node.SectionPath;
                pStart.Value = node.Locator.Start;
                pEnd.Value = node.Locator.End;
                pSummary.Value = node.Summary ?? string.Empty;
                pImages.Value = JsonSerializer.Serialize(node.ImageIds ?? new List<string>());
                tree.ExecuteNonQuery();

                for (var i = 0; i < node.Children.Count; i++)
                {
                    InsertNode(node.Children[i], node.NodeId, i);
                }
            }

            for (var i = 0; i < bundle.Tree.Roots.Count; i++)
            {
                InsertNode(bundle.Tree.Roots[i], null, i);
            }
        }

        using (var image = connection.CreateCommand())
        {
            image.Transaction = transaction;
            image.CommandText = """
                INSERT INTO images(image_id, doc_id, page_no, section_path, bbox_json, width, height,
                                   format, sha256, storage_path, caption, caption_model)
                VALUES ($imageId, $docId, $pageNo, $sectionPath, $bbox, $width, $height,
                        $format, $sha256, $storagePath, $caption, $captionModel);
                """;
            var pImageId = image.Parameters.Add("$imageId", SqliteType.Text);
            var pDocId = image.Parameters.Add("$docId", SqliteType.Text);
            var pPage = image.Parameters.Add("$pageNo", SqliteType.Integer);
            var pSection = image.Parameters.Add("$sectionPath", SqliteType.Text);
            var pBbox = image.Parameters.Add("$bbox", SqliteType.Text);
            var pWidth = image.Parameters.Add("$width", SqliteType.Integer);
            var pHeight = image.Parameters.Add("$height", SqliteType.Integer);
            var pFormat = image.Parameters.Add("$format", SqliteType.Text);
            var pSha = image.Parameters.Add("$sha256", SqliteType.Text);
            var pStorage = image.Parameters.Add("$storagePath", SqliteType.Text);
            var pCaption = image.Parameters.Add("$caption", SqliteType.Text);
            var pCaptionModel = image.Parameters.Add("$captionModel", SqliteType.Text);

            foreach (var item in bundle.Images.Images)
            {
                pImageId.Value = item.ImageId;
                pDocId.Value = info.DocId;
                pPage.Value = (object?)item.PageNo ?? DBNull.Value;
                pSection.Value = (object?)item.SectionPath ?? DBNull.Value;
                pBbox.Value = item.Bbox is null ? DBNull.Value : JsonSerializer.Serialize(item.Bbox);
                pWidth.Value = item.Width;
                pHeight.Value = item.Height;
                pFormat.Value = item.Format;
                pSha.Value = item.Sha256;
                pStorage.Value = item.StoragePath;
                pCaption.Value = (object?)item.Caption ?? DBNull.Value;
                pCaptionModel.Value = (object?)item.CaptionModel ?? DBNull.Value;
                image.ExecuteNonQuery();
            }
        }

        using (var chunk = connection.CreateCommand())
        {
            chunk.Transaction = transaction;
            chunk.CommandText = """
                INSERT INTO chunks(chunk_id, parent_id, doc_id, node_id, chunk_kind, ordinal, section_path,
                                   locator_start, locator_end, text, image_ids_json)
                VALUES ($chunkId, $parentId, $docId, $nodeId, $chunkKind, $ordinal, $sectionPath,
                        $start, $end, $text, $imageIds);
                """;
            var pChunkId = chunk.Parameters.Add("$chunkId", SqliteType.Text);
            var pParentId = chunk.Parameters.Add("$parentId", SqliteType.Text);
            var pDocId = chunk.Parameters.Add("$docId", SqliteType.Text);
            var pNodeId = chunk.Parameters.Add("$nodeId", SqliteType.Text);
            var pKind = chunk.Parameters.Add("$chunkKind", SqliteType.Text);
            var pOrdinal = chunk.Parameters.Add("$ordinal", SqliteType.Integer);
            var pPath = chunk.Parameters.Add("$sectionPath", SqliteType.Text);
            var pStart = chunk.Parameters.Add("$start", SqliteType.Integer);
            var pEnd = chunk.Parameters.Add("$end", SqliteType.Integer);
            var pText = chunk.Parameters.Add("$text", SqliteType.Text);
            var pImages = chunk.Parameters.Add("$imageIds", SqliteType.Text);

            void InsertChunk(Chunk item)
            {
                pChunkId.Value = item.ChunkId;
                pParentId.Value = (object?)item.ParentId ?? DBNull.Value;
                pDocId.Value = info.DocId;
                pNodeId.Value = item.NodeId;
                pKind.Value = item.ChunkKind;
                pOrdinal.Value = item.Ordinal;
                pPath.Value = item.SectionPath;
                pStart.Value = item.LocatorStart;
                pEnd.Value = item.LocatorEnd;
                pText.Value = item.Text;
                pImages.Value = JsonSerializer.Serialize(item.ImageIds ?? new List<string>());
                chunk.ExecuteNonQuery();
            }

            foreach (var item in bundle.Chunks.Chunks.Where(c => string.Equals(c.ChunkKind, "parent", StringComparison.OrdinalIgnoreCase)))
            {
                InsertChunk(item);
            }

            foreach (var item in bundle.Chunks.Chunks.Where(c => !string.Equals(c.ChunkKind, "parent", StringComparison.OrdinalIgnoreCase)))
            {
                InsertChunk(item);
            }
        }
    }

    public IReadOnlyList<string> ListDocumentIds()
    {
        var result = new List<string>();
        if (!File.Exists(DatabasePath))
        {
            return result;
        }

        using var connection = OpenConnection(readOnly: true);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT doc_id FROM docs;";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }

    public async Task<SqliteIndexValidation> ValidateAsync(
        IReadOnlyCollection<string> expectedDocumentIds,
        CancellationToken ct = default)
    {
        try
        {
            return await Task.Run(() =>
            {
                if (!File.Exists(DatabasePath))
                {
                    return new SqliteIndexValidation(false, "SQLite 数据库不存在");
                }

                using var connection = OpenConnection(readOnly: true);
                var version = TryReadSchemaVersion(connection);
                if (version != KnowledgeQaConstants.SchemaVersion)
                {
                    return new SqliteIndexValidation(false, "SQLite schema 版本不一致");
                }

                var actual = new HashSet<string>(StringComparer.Ordinal);
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT doc_id FROM docs;";
                    using var reader = command.ExecuteReader();
                    while (reader.Read())
                    {
                        actual.Add(reader.GetString(0));
                    }
                }

                var expected = new HashSet<string>(expectedDocumentIds, StringComparer.Ordinal);
                if (!expected.SetEquals(actual))
                {
                    return new SqliteIndexValidation(false, "catalog 与 SQLite 文档集合不一致");
                }

                return new SqliteIndexValidation(true, null);
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "校验 SQLite 索引失败");
            return new SqliteIndexValidation(false, ex.Message);
        }
    }

    public TreeDocument? GetTree(string docId)
    {
        if (!File.Exists(DatabasePath))
        {
            return null;
        }

        using var connection = OpenConnection(readOnly: true);
        var locatorKind = "page";
        using (var docCommand = connection.CreateCommand())
        {
            docCommand.CommandText = "SELECT locator_kind FROM docs WHERE doc_id = $docId;";
            docCommand.Parameters.AddWithValue("$docId", docId);
            if (docCommand.ExecuteScalar() is not string kind)
            {
                return null;
            }

            locatorKind = kind;
        }

        var rows = new List<TreeRow>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT node_id, parent_node_id, ordinal, title, section_path,
                       locator_start, locator_end, summary, image_ids_json
                FROM trees WHERE doc_id = $docId;
                """;
            command.Parameters.AddWithValue("$docId", docId);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                rows.Add(new TreeRow
                {
                    NodeId = reader.GetString(0),
                    ParentNodeId = reader.IsDBNull(1) ? null : reader.GetString(1),
                    Ordinal = reader.GetInt32(2),
                    Title = reader.GetString(3),
                    SectionPath = reader.GetString(4),
                    LocatorStart = reader.GetInt32(5),
                    LocatorEnd = reader.GetInt32(6),
                    Summary = reader.GetString(7),
                    ImageIdsJson = reader.IsDBNull(8) ? "[]" : reader.GetString(8),
                });
            }
        }

        if (rows.Count == 0)
        {
            return null;
        }

        var nodes = rows.ToDictionary(row => row.NodeId, row => new TreeNode
        {
            NodeId = row.NodeId,
            Title = row.Title,
            SectionPath = row.SectionPath,
            Locator = new Locator { Start = row.LocatorStart, End = row.LocatorEnd },
            Summary = row.Summary,
            ImageIds = DeserializeStringList(row.ImageIdsJson),
        }, StringComparer.Ordinal);

        var childrenLookup = rows
            .Where(row => row.ParentNodeId is not null)
            .GroupBy(row => row.ParentNodeId!, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.OrderBy(row => row.Ordinal).Select(row => nodes[row.NodeId]).ToList(),
                StringComparer.Ordinal);

        foreach (var node in nodes.Values)
        {
            if (childrenLookup.TryGetValue(node.NodeId, out var children))
            {
                node.Children = children;
            }
        }

        var roots = rows
            .Where(row => row.ParentNodeId is null)
            .OrderBy(row => row.Ordinal)
            .Select(row => nodes[row.NodeId])
            .ToList();

        return new TreeDocument
        {
            SchemaVersion = KnowledgeQaConstants.SchemaVersion,
            DocId = docId,
            LocatorKind = locatorKind,
            Roots = roots,
        };
    }

    public Chunk? GetParentChunk(string docId, string nodeId)
    {
        if (!File.Exists(DatabasePath))
        {
            return null;
        }

        using var connection = OpenConnection(readOnly: true);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT chunk_id, parent_id, doc_id, node_id, chunk_kind, ordinal, section_path,
                   locator_start, locator_end, text, image_ids_json
            FROM chunks
            WHERE doc_id = $docId AND node_id = $nodeId AND chunk_kind = 'parent'
            ORDER BY ordinal
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$docId", docId);
        command.Parameters.AddWithValue("$nodeId", nodeId);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        return new Chunk
        {
            ChunkId = reader.GetString(0),
            ParentId = reader.IsDBNull(1) ? null : reader.GetString(1),
            DocId = reader.GetString(2),
            NodeId = reader.GetString(3),
            ChunkKind = reader.GetString(4),
            Ordinal = reader.GetInt32(5),
            SectionPath = reader.GetString(6),
            LocatorStart = reader.GetInt32(7),
            LocatorEnd = reader.GetInt32(8),
            Text = reader.GetString(9),
            ImageIds = DeserializeStringList(reader.IsDBNull(10) ? "[]" : reader.GetString(10)),
        };
    }

    public ImagesDocument? GetImages(string docId)
    {
        if (!File.Exists(DatabasePath))
        {
            return null;
        }

        using var connection = OpenConnection(readOnly: true);
        var images = new List<ImageMetadata>();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT image_id, doc_id, page_no, section_path, bbox_json, width, height,
                   format, sha256, storage_path, caption, caption_model
            FROM images WHERE doc_id = $docId ORDER BY rowid;
            """;
        command.Parameters.AddWithValue("$docId", docId);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            images.Add(new ImageMetadata
            {
                ImageId = reader.GetString(0),
                DocId = reader.GetString(1),
                PageNo = reader.IsDBNull(2) ? null : reader.GetInt32(2),
                SectionPath = reader.IsDBNull(3) ? null : reader.GetString(3),
                Bbox = reader.IsDBNull(4) ? null : JsonSerializer.Deserialize<double[]>(reader.GetString(4)),
                Width = reader.GetInt32(5),
                Height = reader.GetInt32(6),
                Format = reader.GetString(7),
                Sha256 = reader.GetString(8),
                StoragePath = reader.GetString(9),
                Caption = reader.IsDBNull(10) ? null : reader.GetString(10),
                CaptionModel = reader.IsDBNull(11) ? null : reader.GetString(11),
            });
        }

        return new ImagesDocument
        {
            SchemaVersion = KnowledgeQaConstants.SchemaVersion,
            DocId = docId,
            Images = images,
        };
    }

    public IReadOnlyList<KnowledgeQaDocumentInfo> ListDocuments()
    {
        var result = new List<KnowledgeQaDocumentInfo>();
        if (!File.Exists(DatabasePath))
        {
            return result;
        }

        using var connection = OpenConnection(readOnly: true);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT doc_id, doc_key, title, module_name, doc_type, version, summary,
                   source_file, source_sha256, locator_kind, is_active, indexed_at
            FROM docs;
            """;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var indexedAt = DateTimeOffset.TryParse(reader.GetString(11), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : DateTimeOffset.UtcNow;
            result.Add(new KnowledgeQaDocumentInfo
            {
                DocId = reader.GetString(0),
                DocKey = reader.GetString(1),
                Title = reader.GetString(2),
                ModuleName = reader.IsDBNull(3) ? null : reader.GetString(3),
                DocType = reader.IsDBNull(4) ? null : reader.GetString(4),
                Version = reader.GetString(5),
                Summary = reader.IsDBNull(6) ? null : reader.GetString(6),
                SourceFile = reader.GetString(7),
                SourceSha256 = reader.GetString(8),
                LocatorKind = reader.GetString(9),
                IsActive = reader.GetInt32(10) != 0,
                IndexedAt = indexedAt,
                CreatedAt = indexedAt,
                Status = KnowledgeQaConstants.StatusReady,
            });
        }

        return result;
    }

    private static List<string> DeserializeStringList(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? new List<string>();
        }
        catch
        {
            return new List<string>();
        }
    }

    private sealed class TreeRow
    {
        public string NodeId { get; set; } = string.Empty;
        public string? ParentNodeId { get; set; }
        public int Ordinal { get; set; }
        public string Title { get; set; } = string.Empty;
        public string SectionPath { get; set; } = string.Empty;
        public int LocatorStart { get; set; }
        public int LocatorEnd { get; set; }
        public string Summary { get; set; } = string.Empty;
        public string ImageIdsJson { get; set; } = "[]";
    }
}
