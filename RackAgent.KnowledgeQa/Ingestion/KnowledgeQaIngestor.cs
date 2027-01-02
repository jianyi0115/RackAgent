using RackAgent.KnowledgeQa.Parsing;
using RackAgent.KnowledgeQa.Storage;

namespace RackAgent.KnowledgeQa.Ingestion;

public sealed class KnowledgeQaIngestor : IKnowledgeQaIngestor
{
    private readonly KnowledgeQaEngine _engine;
    private readonly ILogger? _logger;
    private readonly DocxParser _docxParser;
    private readonly PdfParser _pdfParser;
    private readonly ImageExtractor _imageExtractor;
    private readonly ImageCaptioner _imageCaptioner;
    private readonly TreeBuilder _treeBuilder;
    private readonly Chunker _chunker;

    public KnowledgeQaIngestor(KnowledgeQaEngine engine)
    {
        _engine = engine;
        _logger = engine.Logger;
        _docxParser = new DocxParser(_logger);
        _pdfParser = new PdfParser(_logger);
        _imageExtractor = new ImageExtractor(_logger);
        _imageCaptioner = new ImageCaptioner(_logger);
        _treeBuilder = new TreeBuilder(_logger);
        _chunker = new Chunker(_logger);
    }

    public async Task<KnowledgeQaDocumentInfo> ImportAsync(
        KnowledgeQaImportRequest request,
        IProgress<KnowledgeQaIngestProgress>? progress,
        CancellationToken ct = default)
    {
        Preflight(request);

        var fileName = Path.GetFileName(request.SourcePath);
        var extension = Path.GetExtension(request.SourcePath).ToLowerInvariant();
        var title = string.IsNullOrWhiteSpace(request.Title)
            ? Path.GetFileNameWithoutExtension(request.SourcePath)
            : request.Title.Trim();
        var version = request.Version?.Trim() ?? string.Empty;
        var moduleName = string.IsNullOrWhiteSpace(request.ModuleName) ? null : request.ModuleName.Trim();
        var docType = string.IsNullOrWhiteSpace(request.DocType) ? null : request.DocType.Trim();
        var docKey = KnowledgeQaIdentity.NormalizeKey(title, moduleName);

        await _engine.WriteLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var chatClient = _engine.ChatClient
                ?? throw new InvalidOperationException("尚未配置默认模型，请先在设置中选择。");
            var options = _engine.Options.Clone();
            if (options.RenderPageImages)
            {
                _logger?.LogWarning("RenderPageImages 在本版本中未启用页面渲染，已跳过页面图补充。");
            }

            var catalog = _engine.CatalogStore.Read();
            var sha256 = await Hashing.Sha256HexAsync(request.SourcePath, ct).ConfigureAwait(false);

            var duplicate = catalog.Documents.FirstOrDefault(doc =>
                string.Equals(doc.SourceSha256, sha256, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(doc.Status, KnowledgeQaConstants.StatusFailed, StringComparison.OrdinalIgnoreCase));
            if (duplicate is not null)
            {
                throw new InvalidOperationException("该文件已导入知识库（SHA-256 相同）。");
            }

            var existingActive = catalog.Documents.FirstOrDefault(doc =>
                string.Equals(doc.DocKey, docKey, StringComparison.OrdinalIgnoreCase) &&
                doc.IsActive &&
                !string.Equals(doc.Status, KnowledgeQaConstants.StatusFailed, StringComparison.OrdinalIgnoreCase));
            if (existingActive is not null && !request.ReplaceExistingVersion)
            {
                throw new KnowledgeQaVersionConflictException(
                    existingActive.DocId,
                    "已存在同一文档的另一个版本，是否替换为新的活动版本？旧版本将归档。");
            }

            // 失败记录（同 SHA）允许被重新导入覆盖
            catalog.Documents.RemoveAll(doc =>
                string.Equals(doc.SourceSha256, sha256, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(doc.Status, KnowledgeQaConstants.StatusFailed, StringComparison.OrdinalIgnoreCase));

            var docId = Guid.NewGuid().ToString("N");
            var jobId = docId;
            var now = DateTimeOffset.UtcNow;
            var sourceRelative = $"library/sources/{docId}/{fileName}";
            var info = new KnowledgeQaDocumentInfo
            {
                DocId = docId,
                DocKey = docKey,
                Title = title,
                ModuleName = moduleName,
                DocType = docType,
                Version = version,
                IsActive = false,
                Status = KnowledgeQaConstants.StatusIndexing,
                SourceFile = sourceRelative,
                SourceSha256 = sha256,
                LocatorKind = extension == ".docx" ? KnowledgeQaConstants.LocatorParagraph : KnowledgeQaConstants.LocatorPage,
                CreatedAt = now,
            };

            catalog.Documents.Add(info);
            await _engine.CatalogStore.WriteAsync(catalog, ct).ConfigureAwait(false);

            progress?.Report(new KnowledgeQaIngestProgress(IngestStage.Queued, 0, "已加入导入队列。"));
            var stagingDirectory = KnowledgeQaPaths.StagingDirectory(jobId);
            Directory.CreateDirectory(stagingDirectory);
            var createdFinalJson = false;
            var pipeline = _engine.CreatePipeline();

            try
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(new KnowledgeQaIngestProgress(IngestStage.Parsing, 10, "正在解析文档…"));
                var parsed = extension == ".docx"
                    ? _docxParser.Parse(request.SourcePath)
                    : _pdfParser.Parse(request.SourcePath);
                info.LocatorKind = parsed.LocatorKind;

                ct.ThrowIfCancellationRequested();
                progress?.Report(new KnowledgeQaIngestProgress(IngestStage.ExtractingImages, 30, "正在抽取图片…"));
                var extractedImages = _imageExtractor.Extract(parsed, docId, options.MinImageSide);
                var stagingImages = Path.Combine(stagingDirectory, "images");
                Directory.CreateDirectory(stagingImages);
                foreach (var image in extractedImages)
                {
                    var target = Path.Combine(stagingImages, image.ContentRelativePath.Replace('/', Path.DirectorySeparatorChar));
                    var targetDirectory = Path.GetDirectoryName(target);
                    if (!string.IsNullOrEmpty(targetDirectory))
                    {
                        Directory.CreateDirectory(targetDirectory);
                    }

                    await File.WriteAllBytesAsync(target, image.Data, ct).ConfigureAwait(false);
                }

                ct.ThrowIfCancellationRequested();
                progress?.Report(new KnowledgeQaIngestProgress(IngestStage.BuildingTree, 45, "正在生成树索引…"));
                var tree = await _treeBuilder.BuildAsync(parsed, docId, chatClient, ct).ConfigureAwait(false);
                var summaryParts = tree.Roots
                    .Select(root => root.Summary)
                    .Where(summary => !string.IsNullOrWhiteSpace(summary))
                    .ToList();
                if (summaryParts.Count > 0)
                {
                    info.Summary = string.Join("；", summaryParts);
                }

                ct.ThrowIfCancellationRequested();
                progress?.Report(new KnowledgeQaIngestProgress(IngestStage.Captioning, 60, "正在生成图片描述…"));
                await _imageCaptioner
                    .CaptionAsync(extractedImages, _engine.CaptionClient, options.CaptionModelLabel, ct)
                    .ConfigureAwait(false);

                ct.ThrowIfCancellationRequested();
                progress?.Report(new KnowledgeQaIngestProgress(IngestStage.Chunking, 75, "正在切块与校验…"));
                var chunking = _chunker.Process(docId, parsed, extractedImages, tree);
                var imagesDocument = new ImagesDocument
                {
                    SchemaVersion = KnowledgeQaConstants.SchemaVersion,
                    DocId = docId,
                    Images = extractedImages.Select(image => image.Metadata).ToList(),
                };

                info.IsActive = true;
                info.IndexedAt = DateTimeOffset.UtcNow;
                var bundle = new DocumentBundle
                {
                    Info = info,
                    Tree = chunking.Tree,
                    Chunks = chunking.Chunks,
                    Images = imagesDocument,
                    SourceFilePath = request.SourcePath,
                };

                ct.ThrowIfCancellationRequested();
                progress?.Report(new KnowledgeQaIngestProgress(IngestStage.Writing, 85, "正在写入知识库…"));

                // 1) JSON 基础层（事实来源）
                await pipeline.Layers[0].WriteAsync(bundle, ct).ConfigureAwait(false);
                createdFinalJson = true;

                // 2) 图片与源文件
                var finalImagesDirectory = KnowledgeQaPaths.ImagesDirectory(docId);
                var imagesParent = Path.GetDirectoryName(finalImagesDirectory);
                if (!string.IsNullOrEmpty(imagesParent))
                {
                    Directory.CreateDirectory(imagesParent);
                }

                if (Directory.Exists(stagingImages))
                {
                    if (Directory.Exists(finalImagesDirectory))
                    {
                        Directory.Delete(finalImagesDirectory, recursive: true);
                    }

                    Directory.Move(stagingImages, finalImagesDirectory);
                }

                var finalSourceDirectory = KnowledgeQaPaths.SourcesDirectory(docId);
                Directory.CreateDirectory(finalSourceDirectory);
                var finalSourcePath = Path.Combine(finalSourceDirectory, fileName);
                var tempSourcePath = finalSourcePath + ".tmp";
                File.Copy(request.SourcePath, tempSourcePath, overwrite: true);
                File.Move(tempSourcePath, finalSourcePath, overwrite: true);

                // 3) 派生层（SQLite / BM25）
                for (var i = 1; i < pipeline.Layers.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    await pipeline.Layers[i].WriteAsync(bundle, ct).ConfigureAwait(false);
                }

                var sqliteLayer = pipeline.Layers.OfType<SqliteStorageLayer>().FirstOrDefault();
                if (sqliteLayer is not null)
                {
                    await sqliteLayer.DeactivateOtherVersionsAsync(info.DocKey, docId, ct).ConfigureAwait(false);
                }

                // 4) 最后原子更新 catalog：新文档 ready + 旧活动版本归档
                info.Status = KnowledgeQaConstants.StatusReady;
                info.Error = null;
                info.IsActive = true;
                foreach (var other in catalog.Documents)
                {
                    if (!ReferenceEquals(other, info) &&
                        string.Equals(other.DocKey, info.DocKey, StringComparison.OrdinalIgnoreCase))
                    {
                        other.IsActive = false;
                    }
                }

                await _engine.CatalogStore.WriteAsync(catalog, ct).ConfigureAwait(false);
                progress?.Report(new KnowledgeQaIngestProgress(IngestStage.Ready, 100, "文档已入库并可参与检索。"));
                return info;
            }
            catch (OperationCanceledException)
            {
                progress?.Report(new KnowledgeQaIngestProgress(IngestStage.Cancelled, 100, "导入已取消。"));
                try
                {
                    await pipeline.DeleteAsync(docId, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception cleanupEx)
                {
                    _logger?.LogWarning(cleanupEx, "取消导入时清理派生层失败：{DocId}", docId);
                }

                TryDeleteDirectory(KnowledgeQaPaths.ImagesDirectory(docId));
                TryDeleteDirectory(KnowledgeQaPaths.SourcesDirectory(docId));
                TryDeleteDirectory(KnowledgeQaPaths.JsonDocumentDirectory(docId));
                catalog.Documents.RemoveAll(doc => string.Equals(doc.DocId, docId, StringComparison.Ordinal));
                try
                {
                    await _engine.CatalogStore.WriteAsync(catalog, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception cleanupEx)
                {
                    _logger?.LogWarning(cleanupEx, "取消导入时清理 catalog 失败：{DocId}", docId);
                }

                throw;
            }
            catch (Exception ex)
            {
                var message = ex.Message;
                _logger?.LogWarning(ex, "导入文档失败：{SourcePath}", request.SourcePath);
                progress?.Report(new KnowledgeQaIngestProgress(IngestStage.Failed, 100, message));

                if (!createdFinalJson)
                {
                    TryDeleteDirectory(KnowledgeQaPaths.JsonDocumentDirectory(docId));
                    TryDeleteDirectory(KnowledgeQaPaths.ImagesDirectory(docId));
                    TryDeleteDirectory(KnowledgeQaPaths.SourcesDirectory(docId));
                }
                else
                {
                    _logger?.LogInformation("保留已写入的 JSON 基础层与源文件供重试/重建：{DocId}", docId);
                }

                info.Status = KnowledgeQaConstants.StatusFailed;
                info.Error = message;
                info.IsActive = false;
                info.IndexedAt = null;
                try
                {
                    await _engine.CatalogStore.WriteAsync(catalog, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception catalogEx)
                {
                    _logger?.LogWarning(catalogEx, "写入失败状态到 catalog 失败：{DocId}", docId);
                }

                throw;
            }
            finally
            {
                TryDeleteDirectory(stagingDirectory);
            }
        }
        finally
        {
            _engine.WriteLock.Release();
        }
    }

    public async Task<KnowledgeQaDocumentInfo> ReprocessAsync(
        string docId,
        IProgress<KnowledgeQaIngestProgress>? progress,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(docId))
        {
            throw new ArgumentException("文档 id 不能为空。", nameof(docId));
        }

        await _engine.WriteLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var chatClient = _engine.ChatClient
                ?? throw new InvalidOperationException("尚未配置默认模型，请先在设置中选择。");
            var options = _engine.Options.Clone();
            if (options.RenderPageImages)
            {
                _logger?.LogWarning("RenderPageImages 在本版本中未启用页面渲染，已跳过页面图补充。");
            }

            var catalog = _engine.CatalogStore.Read();
            var existing = catalog.Documents.FirstOrDefault(doc =>
                string.Equals(doc.DocId, docId, StringComparison.Ordinal));
            if (existing is null)
            {
                throw new InvalidOperationException("文档不存在或已被删除，请刷新列表。");
            }

            if (string.Equals(existing.Status, KnowledgeQaConstants.StatusIndexing, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("文档正在处理中，请稍后再试。");
            }

            if (string.IsNullOrWhiteSpace(existing.SourceFile))
            {
                throw new FileNotFoundException("源文件缺失，无法重新处理。");
            }

            var sourcePath = KnowledgeQaPaths.ToAbsolute(existing.SourceFile);
            if (!File.Exists(sourcePath))
            {
                throw new FileNotFoundException("源文件缺失，无法重新处理。", sourcePath);
            }

            var extension = Path.GetExtension(sourcePath).ToLowerInvariant();
            if (extension is not (".docx" or ".pdf"))
            {
                throw new InvalidOperationException("源文件类型不受支持，仅支持 .docx 与 PDF。");
            }

            var sourceInfo = new FileInfo(sourcePath);
            if (sourceInfo.Length == 0)
            {
                throw new InvalidOperationException("源文件为空，无法重新处理。");
            }

            if (sourceInfo.Length > KnowledgeQaConstants.MaxImportFileBytes)
            {
                throw new InvalidOperationException("源文件超过 200 MB 上限，无法重新处理。");
            }

            var sourceSha256 = await Hashing.Sha256HexAsync(sourcePath, ct).ConfigureAwait(false);
            var originalWasReady = string.Equals(
                existing.Status,
                KnowledgeQaConstants.StatusReady,
                StringComparison.OrdinalIgnoreCase);
            var hasOtherActive = catalog.Documents.Any(other =>
                !ReferenceEquals(other, existing) &&
                string.Equals(other.DocKey, existing.DocKey, StringComparison.OrdinalIgnoreCase) &&
                other.IsActive &&
                string.Equals(other.Status, KnowledgeQaConstants.StatusReady, StringComparison.OrdinalIgnoreCase));
            var updatedIsActive = originalWasReady ? existing.IsActive : !hasOtherActive;
            var now = DateTimeOffset.UtcNow;
            var updated = new KnowledgeQaDocumentInfo
            {
                DocId = existing.DocId,
                DocKey = existing.DocKey,
                Title = existing.Title,
                ModuleName = existing.ModuleName,
                DocType = existing.DocType,
                Version = existing.Version,
                Summary = existing.Summary,
                IsActive = updatedIsActive,
                IsEnabled = existing.IsEnabled,
                Status = KnowledgeQaConstants.StatusReady,
                Error = null,
                SourceFile = existing.SourceFile,
                SourceSha256 = sourceSha256,
                LocatorKind = existing.LocatorKind,
                CreatedAt = existing.CreatedAt,
                IndexedAt = now,
            };

            progress?.Report(new KnowledgeQaIngestProgress(IngestStage.Queued, 0, "已加入重新处理队列。"));
            var jobId = $"{existing.DocId}-reprocess-{Guid.NewGuid():N}";
            var stagingDirectory = KnowledgeQaPaths.StagingDirectory(jobId);
            Directory.CreateDirectory(stagingDirectory);
            var backupJson = Path.Combine(stagingDirectory, "backup-json");
            var backupImages = Path.Combine(stagingDirectory, "backup-images");
            var finalJson = KnowledgeQaPaths.JsonDocumentDirectory(existing.DocId);
            var finalImages = KnowledgeQaPaths.ImagesDirectory(existing.DocId);
            var hadJsonBackup = false;
            var hadImagesBackup = false;
            var writeStarted = false;
            StoragePipeline? pipeline = null;
            try
            {
                pipeline = _engine.CreatePipeline();
                ct.ThrowIfCancellationRequested();
                progress?.Report(new KnowledgeQaIngestProgress(IngestStage.Parsing, 10, "正在解析文档…"));
                var parsed = extension == ".docx"
                    ? _docxParser.Parse(sourcePath)
                    : _pdfParser.Parse(sourcePath);
                updated.LocatorKind = parsed.LocatorKind;

                ct.ThrowIfCancellationRequested();
                progress?.Report(new KnowledgeQaIngestProgress(IngestStage.ExtractingImages, 30, "正在抽取图片…"));
                var extractedImages = _imageExtractor.Extract(parsed, existing.DocId, options.MinImageSide);
                var stagingImages = Path.Combine(stagingDirectory, "images");
                Directory.CreateDirectory(stagingImages);
                foreach (var image in extractedImages)
                {
                    var target = Path.Combine(
                        stagingImages,
                        image.ContentRelativePath.Replace('/', Path.DirectorySeparatorChar));
                    var targetDirectory = Path.GetDirectoryName(target);
                    if (!string.IsNullOrEmpty(targetDirectory))
                    {
                        Directory.CreateDirectory(targetDirectory);
                    }

                    await File.WriteAllBytesAsync(target, image.Data, ct).ConfigureAwait(false);
                }

                ct.ThrowIfCancellationRequested();
                progress?.Report(new KnowledgeQaIngestProgress(IngestStage.BuildingTree, 45, "正在生成树索引…"));
                var tree = await _treeBuilder.BuildAsync(parsed, existing.DocId, chatClient, ct).ConfigureAwait(false);
                var summaryParts = tree.Roots
                    .Select(root => root.Summary)
                    .Where(summary => !string.IsNullOrWhiteSpace(summary))
                    .ToList();
                if (summaryParts.Count > 0)
                {
                    updated.Summary = string.Join("；", summaryParts);
                }

                ct.ThrowIfCancellationRequested();
                progress?.Report(new KnowledgeQaIngestProgress(IngestStage.Captioning, 60, "正在生成图片描述…"));
                await _imageCaptioner
                    .CaptionAsync(extractedImages, _engine.CaptionClient, options.CaptionModelLabel, ct)
                    .ConfigureAwait(false);

                ct.ThrowIfCancellationRequested();
                progress?.Report(new KnowledgeQaIngestProgress(IngestStage.Chunking, 75, "正在切块与校验…"));
                var chunking = _chunker.Process(existing.DocId, parsed, extractedImages, tree);
                var imagesDocument = new ImagesDocument
                {
                    SchemaVersion = KnowledgeQaConstants.SchemaVersion,
                    DocId = existing.DocId,
                    Images = extractedImages.Select(image => image.Metadata).ToList(),
                };

                ct.ThrowIfCancellationRequested();
                progress?.Report(new KnowledgeQaIngestProgress(IngestStage.Writing, 85, "正在写入知识库…"));

                if (Directory.Exists(finalJson))
                {
                    CopyDirectory(finalJson, backupJson);
                    hadJsonBackup = true;
                }

                if (Directory.Exists(finalImages))
                {
                    CopyDirectory(finalImages, backupImages);
                    hadImagesBackup = true;
                }

                writeStarted = true;
                var bundle = new DocumentBundle
                {
                    Info = updated,
                    Tree = chunking.Tree,
                    Chunks = chunking.Chunks,
                    Images = imagesDocument,
                    SourceFilePath = sourcePath,
                };

                await pipeline.Layers[0].WriteAsync(bundle, ct).ConfigureAwait(false);

                var imagesParent = Path.GetDirectoryName(finalImages);
                if (!string.IsNullOrEmpty(imagesParent))
                {
                    Directory.CreateDirectory(imagesParent);
                }

                if (Directory.Exists(finalImages))
                {
                    Directory.Delete(finalImages, recursive: true);
                }

                if (Directory.Exists(stagingImages))
                {
                    Directory.Move(stagingImages, finalImages);
                }

                for (var i = 1; i < pipeline.Layers.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    await pipeline.Layers[i].WriteAsync(bundle, ct).ConfigureAwait(false);
                }

                var updatedCatalog = new CatalogDocument
                {
                    SchemaVersion = catalog.SchemaVersion,
                    Documents = catalog.Documents
                        .Select(doc => ReferenceEquals(doc, existing) ? updated : doc)
                        .ToList(),
                };
                await _engine.CatalogStore.WriteAsync(updatedCatalog, ct).ConfigureAwait(false);
                progress?.Report(new KnowledgeQaIngestProgress(IngestStage.Ready, 100, "文档已重新处理并可参与检索。"));
                return updated;
            }
            catch (Exception ex)
            {
                if (writeStarted)
                {
                    RestoreDirectory(backupJson, finalJson, hadJsonBackup, _logger);
                    RestoreDirectory(backupImages, finalImages, hadImagesBackup, _logger);

                    if (originalWasReady && hadJsonBackup && pipeline is not null)
                    {
                        try
                        {
                            var oldBundle = _engine.JsonRepository.LoadBundle(existing);
                            if (oldBundle is not null)
                            {
                                for (var i = 1; i < pipeline.Layers.Count; i++)
                                {
                                    await pipeline.Layers[i].WriteAsync(oldBundle, CancellationToken.None)
                                        .ConfigureAwait(false);
                                }
                            }
                        }
                        catch (Exception restoreEx)
                        {
                            _logger?.LogWarning(restoreEx, "重新处理失败后恢复旧派生索引失败：{DocId}", existing.DocId);
                        }
                    }
                }

                if (!originalWasReady)
                {
                    try
                    {
                        existing.Status = KnowledgeQaConstants.StatusFailed;
                        existing.IsActive = false;
                        existing.Error = ex is OperationCanceledException
                            ? "重新处理已取消。"
                            : ex.Message;
                        await _engine.CatalogStore.WriteAsync(catalog, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception catalogEx)
                    {
                        _logger?.LogWarning(catalogEx, "写入重新处理失败状态失败：{DocId}", existing.DocId);
                    }
                }

                if (ex is OperationCanceledException)
                {
                    progress?.Report(new KnowledgeQaIngestProgress(IngestStage.Cancelled, 100, "重新处理已取消。"));
                }
                else
                {
                    progress?.Report(new KnowledgeQaIngestProgress(IngestStage.Failed, 100, ex.Message));
                }

                throw;
            }
            finally
            {
                TryDeleteDirectory(stagingDirectory);
            }
        }
        finally
        {
            _engine.WriteLock.Release();
        }
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var destination = Path.Combine(target, relative);
            var directory = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.Copy(file, destination, overwrite: true);
        }
    }

    private static void RestoreDirectory(
        string backup,
        string target,
        bool hadBackup,
        ILogger? logger)
    {
        try
        {
            if (Directory.Exists(target))
            {
                Directory.Delete(target, recursive: true);
            }

            if (hadBackup && Directory.Exists(backup))
            {
                CopyDirectory(backup, target);
            }
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "恢复重新处理前的目录失败：{Target}", target);
        }
    }

    private static void Preflight(KnowledgeQaImportRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.SourcePath))
        {
            throw new ArgumentException("请选择要导入的文件。", nameof(request));
        }

        var extension = Path.GetExtension(request.SourcePath).ToLowerInvariant();
        if (extension is not (".docx" or ".pdf"))
        {
            throw new InvalidOperationException("仅支持 .docx 与含文本层的 PDF。");
        }

        var fileInfo = new FileInfo(request.SourcePath);
        if (!fileInfo.Exists)
        {
            throw new FileNotFoundException($"文件不存在：{request.SourcePath}", request.SourcePath);
        }

        if (fileInfo.Length == 0)
        {
            throw new InvalidOperationException("文件为空，无法导入。");
        }

        if (fileInfo.Length > KnowledgeQaConstants.MaxImportFileBytes)
        {
            throw new InvalidOperationException("文件超过 200 MB 上限，无法导入。");
        }

        if (string.IsNullOrWhiteSpace(request.Version))
        {
            throw new InvalidOperationException("版本不能为空。");
        }
    }

    private static void TryDeleteDirectory(string path)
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
