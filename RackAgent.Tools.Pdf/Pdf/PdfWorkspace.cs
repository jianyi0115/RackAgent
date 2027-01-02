using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using RackAgent.Abstractions;
using Localization = RackAgent.Tools.Pdf.Localization;

namespace RackAgent.Tools.Pdf
{
    /// <summary>
    /// PDF 工具集的工作区：根目录解析、路径归一化与穿越防护、图片源根、临时文件、
    /// 边车路径与源哈希、PDF+边车原子提交与回滚。构造失败不抛异常（供 ToolSetLoader 实例化）。
    /// </summary>
    public sealed class PdfWorkspace
    {
        public const string WorkspaceEnvironmentVariable = "WORKFLOW_PDF_WORKSPACE";
        public const string ImageRootsEnvironmentVariable = "WORKFLOW_PDF_IMAGE_ROOTS";
        public const string KnowledgeImageScheme = "knowledgeqa-image://";
        public const string KnowledgeRootEnvironmentVariable = "RackAGENT_KNOWLEDGE_DIR";

        internal static readonly Encoding SourceEncoding = new UTF8Encoding(false);

        private readonly string _root;
        private readonly List<string> _imageRoots;
        private readonly string _initializationError;

        private PdfWorkspace(string root, List<string> imageRoots, string initializationError)
        {
            _root = root;
            _imageRoots = imageRoots ?? new List<string>();
            _initializationError = initializationError;
        }

        public string RootPath
        {
            get { return _root; }
        }

        public IReadOnlyList<string> ImageRoots
        {
            get { return _imageRoots; }
        }

        /// <summary>默认根目录：%Documents%\RackAgentWorkspace\pdf；WORKFLOW_PDF_WORKSPACE 可覆盖。</summary>
        public static PdfWorkspace CreateDefault()
        {
            string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (string.IsNullOrWhiteSpace(documents))
            {
                documents = AppContext.BaseDirectory;
            }

            string root = Path.Combine(documents, "RackAgentWorkspace", "pdf");
            string error = null;
            string overrideRoot = Environment.GetEnvironmentVariable(WorkspaceEnvironmentVariable);
            if (!string.IsNullOrWhiteSpace(overrideRoot))
            {
                string trimmed = overrideRoot.Trim();
                if (!Path.IsPathRooted(trimmed))
                {
                    error = Localization.Format("Msg.Tools.Pdf.Error.EnvVarMustBeAbsolute", WorkspaceEnvironmentVariable);
                }
                else
                {
                    try
                    {
                        root = NormalizeRoot(trimmed);
                    }
                    catch (Exception)
                    {
                        error = Localization.Format("Msg.Tools.Pdf.Error.EnvVarInvalidPath", WorkspaceEnvironmentVariable);
                    }
                }
            }

            List<string> imageRoots = ReadImageRootsFromEnvironment();
            AddKnowledgeImagesRoot(imageRoots);
            return new PdfWorkspace(root, imageRoots, error);
        }

        public PdfWorkspace(string rootPath)
            : this(rootPath, null)
        {
        }

        public PdfWorkspace(string rootPath, IEnumerable<string> imageRoots)
        {
            if (string.IsNullOrWhiteSpace(rootPath))
            {
                throw new ArgumentException(Localization.Get("Msg.Tools.Pdf.Error.WorkspaceRootRequired"), "rootPath");
            }

            _root = NormalizeRoot(rootPath.Trim());
            _imageRoots = new List<string>();
            if (imageRoots != null)
            {
                foreach (string imageRoot in imageRoots)
                {
                    if (string.IsNullOrWhiteSpace(imageRoot) || !Path.IsPathRooted(imageRoot.Trim()))
                    {
                        continue;
                    }

                    try
                    {
                        string normalized = NormalizeRoot(imageRoot.Trim());
                        if (!ContainsIgnoreCase(_imageRoots, normalized))
                        {
                            _imageRoots.Add(normalized);
                        }
                    }
                    catch (Exception)
                    {
                    }
                }
            }

            _initializationError = null;
        }

        internal void EnsureRoot()
        {
            ThrowIfInvalidConfiguration();
            try
            {
                if (File.Exists(_root))
                {
                    throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.WorkspaceRootIsFile"));
                }

                Directory.CreateDirectory(_root);
            }
            catch (PdfDocumentException)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException ||
                    ex is NotSupportedException)
                {
                    throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.CreateWorkspaceFailed"), ex);
                }

                throw;
            }
        }

        internal string ResolveDocumentPath(string path, bool allowExternalFileAccess = false)
        {
            ThrowIfInvalidConfiguration();
            string fullPath = ResolveContainedPath(path, new[] { ".pdf" }, false, allowExternalFileAccess);
            if (!allowExternalFileAccess || IsUnderRoot(fullPath, _root))
            {
                EnsureRoot();
            }

            if (Directory.Exists(fullPath))
            {
                throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.PathIsDirectory"));
            }

            return fullPath;
        }

        internal string ResolveImagePath(string path, bool allowExternalFileAccess = false)
        {
            ThrowIfInvalidConfiguration();
            if (IsKnowledgeImageReference(path))
            {
                string reference = path.Trim();
                string resolvedPath;
                if (!ToolInvocationContext.TryResolveImageReference(reference, out resolvedPath))
                {
                    throw new PdfDocumentException(Localization.Format("Msg.Tools.Pdf.Error.ImageNotFound", reference));
                }

                if (string.IsNullOrWhiteSpace(resolvedPath) || !Path.IsPathRooted(resolvedPath))
                {
                    throw new PdfDocumentException(Localization.Format("Msg.Tools.Pdf.Error.ImageNotFound", reference));
                }

                return ValidateImageFile(resolvedPath, reference, false);
            }

            string fullPath = ResolveContainedPath(path, new[] { ".png", ".jpg", ".jpeg" }, true,
                allowExternalFileAccess);
            return ValidateImageFile(fullPath, ToDisplayPath(fullPath), true);
        }

        private static bool IsKnowledgeImageReference(string path)
        {
            return !string.IsNullOrWhiteSpace(path) &&
                   path.Trim().StartsWith(KnowledgeImageScheme, StringComparison.OrdinalIgnoreCase);
        }

        private string ValidateImageFile(string fullPath, string displayName, bool extensionAlreadyChecked)
        {
            if (!extensionAlreadyChecked)
            {
                string extension = Path.GetExtension(fullPath);
                if (!string.Equals(extension, ".png", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(extension, ".jpg", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(extension, ".jpeg", StringComparison.OrdinalIgnoreCase))
                {
                    throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.ImageExtensionsOnly"));
                }
            }

            FileAttributes attributes;
            if (!TryGetAttributes(fullPath, out attributes))
            {
                throw new PdfDocumentException(Localization.Format("Msg.Tools.Pdf.Error.ImageNotFound", displayName));
            }

            if ((attributes & FileAttributes.Directory) != 0)
            {
                throw new PdfDocumentException(Localization.Format("Msg.Tools.Pdf.Error.ImagePathIsDirectory", displayName));
            }

            long length;
            try
            {
                length = new FileInfo(fullPath).Length;
            }
            catch (Exception ex)
            {
                if (ex is IOException || ex is UnauthorizedAccessException)
                {
                    throw new PdfDocumentException(Localization.Format("Msg.Tools.Pdf.Error.ImageReadFailed", displayName), ex);
                }

                throw;
            }

            if (length == 0)
            {
                throw new PdfDocumentException(Localization.Format("Msg.Tools.Pdf.Error.ImageEmpty", displayName));
            }

            if (length > PdfLimits.MaxImageBytes)
            {
                throw new PdfDocumentException(Localization.Format("Msg.Tools.Pdf.Error.ImageTooLarge", displayName));
            }

            return fullPath;
        }

        internal string CreateTempFileFor(string targetPath, bool allowExternalFileAccess = false)
        {
            PrepareParentDirectory(targetPath, allowExternalFileAccess);
            return CreateTempPathFor(targetPath, "pdf");
        }

        internal static string CreateTempPathFor(string targetPath, string prefix)
        {
            string directory = Path.GetDirectoryName(targetPath);
            if (string.IsNullOrEmpty(directory))
            {
                directory = ".";
            }

            for (int attempt = 0; attempt < 16; attempt++)
            {
                string candidate = Path.Combine(
                    directory, "~" + prefix + "-" + Guid.NewGuid().ToString("N") + ".tmp");
                if (!File.Exists(candidate) && !Directory.Exists(candidate))
                {
                    return candidate;
                }
            }

            return Path.Combine(
                directory, "~" + prefix + "-" + Guid.NewGuid().ToString("N") + ".tmp");
        }

        internal static string CreateBackupPathFor(string targetPath, string prefix)
        {
            string directory = Path.GetDirectoryName(targetPath);
            if (string.IsNullOrEmpty(directory))
            {
                directory = ".";
            }

            return Path.Combine(
                directory, "~" + prefix + "-" + Guid.NewGuid().ToString("N") + ".bak");
        }

        internal static void TryDelete(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception)
            {
            }
        }

        internal static string GetSidecarPath(string pdfFullPath)
        {
            return pdfFullPath + ".md";
        }

        internal void PrepareParentDirectory(string targetPath, bool allowExternalFileAccess = false)
        {
            bool underWorkspace = IsUnderRoot(targetPath, _root);
            if (!allowExternalFileAccess || underWorkspace)
            {
                EnsureRoot();
            }

            string directory = Path.GetDirectoryName(targetPath);
            if (string.IsNullOrEmpty(directory))
            {
                throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.TargetPathInvalid"));
            }

            try
            {
                Directory.CreateDirectory(directory);
            }
            catch (Exception ex)
            {
                if (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException ||
                    ex is NotSupportedException)
                {
                    throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.CreateTargetDirectoryFailed"), ex);
                }

                throw;
            }

            if (underWorkspace)
            {
                ValidateNoReparsePoints(_root, targetPath);
            }
        }

        internal void EnsureDocumentSize(string path)
        {
            EnsureFileSize(path, PdfLimits.MaxPdfBytes, "Msg.Tools.Pdf.Error.OutputTooLarge");
        }

        internal void EnsureSidecarSize(string path)
        {
            EnsureFileSize(path, PdfLimits.MaxSidecarBytes, "Msg.Tools.Pdf.Error.SidecarTooLarge");
        }

        internal void EnsureSourceLength(string source)
        {
            int length = source == null ? 0 : source.Length;
            if (length > PdfLimits.MaxSourceChars)
            {
                throw new PdfDocumentException(
                    Localization.Format("Msg.Tools.Pdf.Error.SourceTooLong", PdfLimits.MaxSourceChars));
            }
        }

        private static void EnsureFileSize(string path, long maxBytes, string errorKey)
        {
            long length;
            try
            {
                length = new FileInfo(path).Length;
            }
            catch (Exception ex)
            {
                if (ex is IOException || ex is UnauthorizedAccessException)
                {
                    throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.CheckSizeFailed"), ex);
                }

                throw;
            }

            if (length > maxBytes)
            {
                throw new PdfDocumentException(Localization.Get(errorKey));
            }
        }

        internal static byte[] EncodeSource(string source)
        {
            return SourceEncoding.GetBytes(source ?? string.Empty);
        }

        internal static string DecodeSource(byte[] bytes)
        {
            return SourceEncoding.GetString(bytes ?? new byte[0]);
        }

        internal static byte[] ReadSourceBytes(string sidecarPath)
        {
            try
            {
                return File.ReadAllBytes(sidecarPath);
            }
            catch (Exception ex)
            {
                if (ex is IOException || ex is UnauthorizedAccessException)
                {
                    throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.SourceReadFailed"), ex);
                }

                throw;
            }
        }

        internal static void WriteSourceFile(string path, string source)
        {
            File.WriteAllBytes(path, EncodeSource(source));
        }

        internal static string ComputeSourceHash(string source)
        {
            return ComputeSourceHash(EncodeSource(source));
        }

        internal static string ComputeSourceHash(byte[] bytes)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(bytes ?? new byte[0]);
                var builder = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                {
                    builder.Append(hash[i].ToString("x2"));
                }

                return builder.ToString();
            }
        }

        internal void CommitTempFile(string tempPath, string targetPath, bool overwrite)
        {
            string backupPath = null;
            bool targetExisted = File.Exists(targetPath);
            try
            {
                if (!overwrite && targetExisted)
                {
                    throw new PdfDocumentException(Localization.Format("Msg.Tools.Pdf.Error.TargetExists", ToDisplayPath(targetPath)));
                }

                if (targetExisted)
                {
                    backupPath = CreateBackupPath(targetPath);
                }

                ReplaceOrMove(tempPath, targetPath, backupPath);
                TryDeleteFile(backupPath);
            }
            catch (Exception ex)
            {
                Exception mapped = MapSaveException(ex, targetPath, overwrite);
                bool restored = true;
                if (targetExisted && backupPath != null && File.Exists(backupPath))
                {
                    restored = TryRestoreFile(targetPath, backupPath, true);
                }

                TryDeleteFile(tempPath);
                if (!restored)
                {
                    throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.RollbackFailed"), mapped);
                }

                TryDeleteFile(backupPath);
                throw mapped;
            }
        }

        /// <summary>
        /// 原子提交 PDF 与同目录边车：先边车、后 PDF，目标存在时 File.Replace 保留备份；
        /// 任一步失败按相反顺序回滚，保证两者保持旧的、互相一致的状态。
        /// </summary>
        internal void CommitDocumentFiles(string tempPdfPath, string tempSidecarPath, string targetPdfPath, bool overwritePdf)
        {
            string targetSidecarPath = GetSidecarPath(targetPdfPath);
            if (!overwritePdf && File.Exists(targetPdfPath))
            {
                TryDeleteFile(tempPdfPath);
                TryDeleteFile(tempSidecarPath);
                throw new PdfDocumentException(
                    Localization.Format("Msg.Tools.Pdf.Error.TargetExists", ToDisplayPath(targetPdfPath)));
            }

            bool sidecarExisted = File.Exists(targetSidecarPath);
            bool pdfExisted = File.Exists(targetPdfPath);
            string sidecarBackup = sidecarExisted ? CreateBackupPath(targetSidecarPath) : null;
            string pdfBackup = pdfExisted ? CreateBackupPath(targetPdfPath) : null;
            bool sidecarCommitted = false;
            bool pdfCommitted = false;

            try
            {
                ReplaceOrMove(tempSidecarPath, targetSidecarPath, sidecarBackup);
                sidecarCommitted = true;

                ReplaceOrMove(tempPdfPath, targetPdfPath, pdfBackup);
                pdfCommitted = true;

                TryDeleteFile(sidecarBackup);
                TryDeleteFile(pdfBackup);
            }
            catch (Exception ex)
            {
                Exception mapped = MapSaveException(ex, targetPdfPath, overwritePdf);
                bool rollbackOk = true;
                if (pdfCommitted)
                {
                    rollbackOk &= TryRestoreFile(targetPdfPath, pdfBackup, pdfExisted);
                }

                if (sidecarCommitted)
                {
                    rollbackOk &= TryRestoreFile(targetSidecarPath, sidecarBackup, sidecarExisted);
                }

                TryDeleteFile(tempPdfPath);
                TryDeleteFile(tempSidecarPath);
                if (rollbackOk)
                {
                    TryDeleteFile(sidecarBackup);
                    TryDeleteFile(pdfBackup);
                }

                if (!rollbackOk)
                {
                    throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.RollbackFailed"), mapped);
                }

                throw mapped;
            }
        }

        internal string ToDisplayPath(string fullPath)
        {
            if (fullPath == null)
            {
                return string.Empty;
            }

            if (fullPath.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return fullPath.Substring(_root.Length + 1);
            }

            return Path.GetFileName(fullPath);
        }

        internal static string NormalizeRoot(string path)
        {
            string full = Path.GetFullPath(path);
            if (full.Length == 2 && full[1] == ':')
            {
                full += Path.DirectorySeparatorChar;
            }
            else if (full.Length > 3)
            {
                full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }

            return full;
        }

        private static string CreateBackupPath(string targetPath)
        {
            return CreateBackupPathFor(targetPath, "pdf");
        }

        private static void ReplaceOrMove(string tempPath, string targetPath, string backupPath)
        {
            if (File.Exists(targetPath))
            {
                try
                {
                    File.Replace(tempPath, targetPath, backupPath, true);
                }
                catch (PlatformNotSupportedException)
                {
                    File.Move(targetPath, backupPath);
                    try
                    {
                        File.Move(tempPath, targetPath);
                    }
                    catch
                    {
                        if (!File.Exists(targetPath) && File.Exists(backupPath))
                        {
                            File.Move(backupPath, targetPath);
                        }

                        throw;
                    }
                }
            }
            else
            {
                File.Move(tempPath, targetPath);
            }
        }

        private static bool TryRestoreFile(string targetPath, string backupPath, bool hadOriginal)
        {
            try
            {
                bool targetExists = File.Exists(targetPath);
                if (hadOriginal)
                {
                    if (string.IsNullOrEmpty(backupPath) || !File.Exists(backupPath))
                    {
                        return false;
                    }

                    if (targetExists)
                    {
                        File.Replace(backupPath, targetPath, null, true);
                    }
                    else
                    {
                        File.Move(backupPath, targetPath);
                    }

                    return true;
                }

                if (targetExists)
                {
                    File.Delete(targetPath);
                }

                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void TryDeleteFile(string path)
        {
            TryDelete(path);
        }

        private Exception MapSaveException(Exception exception, string targetPath, bool overwrite)
        {
            if (exception is PdfDocumentException)
            {
                return exception;
            }

            if (exception is IOException || exception is UnauthorizedAccessException)
            {
                return MapIoSaveException(exception, targetPath, overwrite);
            }

            return exception;
        }

        private PdfDocumentException MapIoSaveException(Exception exception, string targetPath, bool overwrite)
        {
            var io = exception as IOException;
            if (io != null)
            {
                int code = io.HResult & 0xFFFF;
                if (code == 0x20 || code == 0x21)
                {
                    return new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.Locked"), exception);
                }

                if (code == 0x70)
                {
                    return new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.DiskFull"), exception);
                }

                if (!overwrite && File.Exists(targetPath))
                {
                    return new PdfDocumentException(
                        Localization.Format("Msg.Tools.Pdf.Error.TargetExists", ToDisplayPath(targetPath)), exception);
                }
            }

            if (exception is UnauthorizedAccessException)
            {
                return new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.NoWritePermission"), exception);
            }

            if (exception is PathTooLongException)
            {
                return new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.PathTooLong"), exception);
            }

            return new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.SaveFailed"), exception);
        }

        private static List<string> ReadImageRootsFromEnvironment()
        {
            var roots = new List<string>();
            string configured = Environment.GetEnvironmentVariable(ImageRootsEnvironmentVariable);
            if (string.IsNullOrWhiteSpace(configured))
            {
                return roots;
            }

            foreach (string part in configured.Split(';'))
            {
                string trimmed = part.Trim();
                if (trimmed.Length == 0 || !Path.IsPathRooted(trimmed))
                {
                    continue;
                }

                try
                {
                    string normalized = NormalizeRoot(trimmed);
                    if (!ContainsIgnoreCase(roots, normalized))
                    {
                        roots.Add(normalized);
                    }
                }
                catch (Exception)
                {
                }
            }

            return roots;
        }

        private static void AddKnowledgeImagesRoot(List<string> roots)
        {
            try
            {
                string configured = Environment.GetEnvironmentVariable(KnowledgeRootEnvironmentVariable);
                string knowledgeRoot = string.IsNullOrWhiteSpace(configured)
                    ? Path.Combine(AppContext.BaseDirectory, "knowledge")
                    : configured.Trim();
                if (!Path.IsPathRooted(knowledgeRoot))
                {
                    return;
                }

                string imagesRoot = NormalizeRoot(Path.Combine(knowledgeRoot, "images"));
                if (!ContainsIgnoreCase(roots, imagesRoot))
                {
                    roots.Add(imagesRoot);
                }
            }
            catch (Exception)
            {
            }
        }

        private static bool ContainsIgnoreCase(List<string> values, string value)
        {
            foreach (string existing in values)
            {
                if (string.Equals(existing, value, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private void ThrowIfInvalidConfiguration()
        {
            if (_initializationError != null)
            {
                throw new PdfDocumentException(_initializationError);
            }
        }

        private string ResolveContainedPath(
            string path,
            string[] allowedExtensions,
            bool allowImageRoots,
            bool allowExternalFileAccess)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.PathEmpty"));
            }

            string trimmed = path.Trim();
            if (trimmed.EndsWith("\\", StringComparison.Ordinal) || trimmed.EndsWith("/", StringComparison.Ordinal))
            {
                throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.PathMustBeFile"));
            }

            string normalized = trimmed.Replace('/', '\\');
            if (normalized.StartsWith("\\\\", StringComparison.Ordinal) ||
                normalized.StartsWith("\\", StringComparison.Ordinal))
            {
                throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.UncNotSupported"));
            }

            bool isAbsolute = Path.IsPathRooted(normalized);
            if (isAbsolute)
            {
                if (normalized.Length < 3 || !char.IsLetter(normalized[0]) || normalized[1] != ':' ||
                    normalized[2] != '\\')
                {
                    throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.AbsolutePathFormat"));
                }

                if (normalized.IndexOf(':', 2) >= 0)
                {
                    throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.InvalidPathCharacters"));
                }
            }
            else if (normalized.IndexOf(':') >= 0)
            {
                throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.InvalidPathCharacters"));
            }

            string[] segments = normalized.Split('\\');
            for (int i = 0; i < segments.Length; i++)
            {
                string segment = segments[i];
                if (isAbsolute && i == 0)
                {
                    if (segment.Length != 2 || segment[1] != ':' || !char.IsLetter(segment[0]))
                    {
                        throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.AbsolutePathFormat"));
                    }

                    continue;
                }

                if (segment.Length == 0 || segment == ".")
                {
                    continue;
                }

                if (segment == "..")
                {
                    if (allowExternalFileAccess)
                    {
                        continue;
                    }

                    throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.ParentTraversal"));
                }

                ValidateSegment(segment);
            }

            string full;
            try
            {
                full = Path.GetFullPath(isAbsolute ? normalized : Path.Combine(_root, normalized));
            }
            catch (Exception ex)
            {
                if (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException ||
                    ex is IOException || ex is UnauthorizedAccessException)
                {
                    throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.InvalidPath"), ex);
                }

                throw;
            }

            if (full.Length > PdfLimits.MaxPathLength)
            {
                throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.PathTooLong"));
            }

            string matchedRoot = null;
            if (IsUnderRoot(full, _root))
            {
                matchedRoot = _root;
            }
            else if (allowImageRoots)
            {
                foreach (string imageRoot in _imageRoots)
                {
                    if (IsUnderRoot(full, imageRoot))
                    {
                        matchedRoot = imageRoot;
                        break;
                    }
                }
            }

            if (matchedRoot == null && !allowExternalFileAccess)
            {
                throw new PdfDocumentException(allowImageRoots
                    ? Localization.Get("Msg.Tools.Pdf.Error.ImageOutsideAllowedRoots")
                    : Localization.Get("Msg.Tools.Pdf.Error.OutsideWorkspace"));
            }

            string extension = Path.GetExtension(full);
            bool extensionAllowed = false;
            foreach (string allowed in allowedExtensions)
            {
                if (string.Equals(extension, allowed, StringComparison.OrdinalIgnoreCase))
                {
                    extensionAllowed = true;
                    break;
                }
            }

            if (!extensionAllowed)
            {
                throw new PdfDocumentException(allowImageRoots
                    ? Localization.Get("Msg.Tools.Pdf.Error.ImageExtensionsOnly")
                    : Localization.Get("Msg.Tools.Pdf.Error.PdfOnly"));
            }

            if (matchedRoot != null)
            {
                ValidateNoReparsePoints(matchedRoot, full);
            }

            return full;
        }

        private static void ValidateSegment(string segment)
        {
            if (segment.EndsWith(".", StringComparison.Ordinal) || segment.EndsWith(" ", StringComparison.Ordinal))
            {
                throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.InvalidPathCharacters"));
            }

            if (segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.InvalidPathCharacters"));
            }

            string baseName = segment;
            int dot = baseName.IndexOf('.');
            if (dot >= 0)
            {
                baseName = baseName.Substring(0, dot);
            }

            baseName = baseName.TrimEnd(' ');
            if (IsReservedDeviceName(baseName))
            {
                throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.WindowsReservedName"));
            }
        }

        private static bool IsReservedDeviceName(string baseName)
        {
            if (string.IsNullOrEmpty(baseName))
            {
                return false;
            }

            string upper = baseName.ToUpperInvariant();
            switch (upper)
            {
                case "CON":
                case "PRN":
                case "AUX":
                case "NUL":
                    return true;
            }

            if (upper.Length == 4 && (upper.StartsWith("COM", StringComparison.Ordinal) ||
                                      upper.StartsWith("LPT", StringComparison.Ordinal)))
            {
                char digit = upper[3];
                return digit >= '1' && digit <= '9';
            }

            return false;
        }

        private static bool IsUnderRoot(string fullPath, string root)
        {
            string prefix = root.EndsWith("\\", StringComparison.Ordinal) ? root : root + "\\";
            return fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        private static void ValidateNoReparsePoints(string root, string fullPath)
        {
            if (!IsUnderRoot(fullPath, root))
            {
                throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.OutsideAllowedRoot"));
            }

            string relative = fullPath.Substring(root.Length).TrimStart('\\');
            string[] segments = relative.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
            string current = root;
            foreach (string segment in segments)
            {
                current = Path.Combine(current, segment);
                FileAttributes attributes;
                if (!TryGetAttributes(current, out attributes))
                {
                    continue;
                }

                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.ReparsePointRejected"));
                }
            }
        }

        private static bool TryGetAttributes(string path, out FileAttributes attributes)
        {
            try
            {
                attributes = File.GetAttributes(path);
                return true;
            }
            catch (FileNotFoundException)
            {
                attributes = default(FileAttributes);
                return false;
            }
            catch (DirectoryNotFoundException)
            {
                attributes = default(FileAttributes);
                return false;
            }
        }
    }
}
