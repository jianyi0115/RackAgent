using System;
using System.Collections.Generic;
using System.IO;
using RackAgent.Abstractions;
using Localization = RackAgent.Tools.Word.Localization;

namespace RackAgent.Tools.Word
{
    /// <summary>
    /// Word 工具集的工作区：根目录解析、路径归一化与穿越防护、图片源根、临时文件与原子替换。
    /// 构造失败不抛异常（供 ToolSetLoader 实例化）；具体错误在调用工具时报告。
    /// </summary>
    public sealed class WordWorkspace
    {
        public const string WorkspaceEnvironmentVariable = "WORKFLOW_WORD_WORKSPACE";
        public const string ImageRootsEnvironmentVariable = "WORKFLOW_WORD_IMAGE_ROOTS";
        public const string KnowledgeImageScheme = "knowledgeqa-image://";
        public const string KnowledgeRootEnvironmentVariable = "RackAGENT_KNOWLEDGE_DIR";

        private readonly string _root;
        private readonly List<string> _imageRoots;
        private readonly string _initializationError;

        private WordWorkspace(string root, List<string> imageRoots, string initializationError)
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

        /// <summary>默认根目录：%Documents%\RackAgentWorkspace\word；WORKFLOW_WORD_WORKSPACE 可覆盖。</summary>
        public static WordWorkspace CreateDefault()
        {
            string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (string.IsNullOrWhiteSpace(documents))
            {
                documents = AppContext.BaseDirectory;
            }

            string root = Path.Combine(documents, "RackAgentWorkspace", "word");
            string error = null;
            string overrideRoot = Environment.GetEnvironmentVariable(WorkspaceEnvironmentVariable);
            if (!string.IsNullOrWhiteSpace(overrideRoot))
            {
                string trimmed = overrideRoot.Trim();
                if (!Path.IsPathRooted(trimmed))
                {
                    error = Localization.Format("Msg.Tools.Word.Error.EnvVarMustBeAbsolute", WorkspaceEnvironmentVariable);
                }
                else
                {
                    try
                    {
                        root = NormalizeRoot(trimmed);
                    }
                    catch (Exception)
                    {
                        error = Localization.Format("Msg.Tools.Word.Error.EnvVarInvalidPath", WorkspaceEnvironmentVariable);
                    }
                }
            }

            List<string> imageRoots = ReadImageRootsFromEnvironment();
            AddKnowledgeImagesRoot(imageRoots);
            return new WordWorkspace(root, imageRoots, error);
        }

        public WordWorkspace(string rootPath)
            : this(rootPath, null)
        {
        }

        public WordWorkspace(string rootPath, IEnumerable<string> imageRoots)
        {
            if (string.IsNullOrWhiteSpace(rootPath))
            {
                throw new ArgumentException(Localization.Get("Msg.Tools.Word.Error.WorkspaceRootRequired"), "rootPath");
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
                    throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.WorkspaceRootIsFile"));
                }

                Directory.CreateDirectory(_root);
            }
            catch (WordDocumentException)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException ||
                    ex is NotSupportedException)
                {
                    throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.CreateWorkspaceFailed"), ex);
                }

                throw;
            }
        }

        internal string ResolveDocumentPath(string path, bool allowExternalFileAccess = false)
        {
            ThrowIfInvalidConfiguration();
            string fullPath = ResolveContainedPath(path, new[] { ".docx" }, false, allowExternalFileAccess);
            if (!allowExternalFileAccess || IsUnderRoot(fullPath, _root))
            {
                EnsureRoot();
            }

            if (Directory.Exists(fullPath))
            {
                throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.PathIsDirectory"));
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
                    throw new WordDocumentException(Localization.Format("Msg.Tools.Word.Error.ImageNotFound", reference));
                }

                if (string.IsNullOrWhiteSpace(resolvedPath) || !Path.IsPathRooted(resolvedPath))
                {
                    throw new WordDocumentException(Localization.Format("Msg.Tools.Word.Error.ImageNotFound", reference));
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
                    throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.ImageExtensionsOnly"));
                }
            }

            FileAttributes attributes;
            if (!TryGetAttributes(fullPath, out attributes))
            {
                throw new WordDocumentException(Localization.Format("Msg.Tools.Word.Error.ImageNotFound", displayName));
            }

            if ((attributes & FileAttributes.Directory) != 0)
            {
                throw new WordDocumentException(Localization.Format("Msg.Tools.Word.Error.ImagePathIsDirectory", displayName));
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
                    throw new WordDocumentException(Localization.Format("Msg.Tools.Word.Error.ImageReadFailed", displayName), ex);
                }

                throw;
            }

            if (length == 0)
            {
                throw new WordDocumentException(Localization.Format("Msg.Tools.Word.Error.ImageEmpty", displayName));
            }

            if (length > WordLimits.MaxImageBytes)
            {
                throw new WordDocumentException(Localization.Format("Msg.Tools.Word.Error.ImageTooLarge", displayName));
            }

            return fullPath;
        }

        internal string CreateTempFileFor(string targetPath, bool allowExternalFileAccess = false)
        {
            PrepareParentDirectory(targetPath, allowExternalFileAccess);
            return CreateTempPathFor(targetPath, "word");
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
                throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.TargetPathInvalid"));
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
                    throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.CreateTargetDirectoryFailed"), ex);
                }

                throw;
            }

            if (!allowExternalFileAccess || underWorkspace)
            {
                ValidateNoReparsePoints(_root, targetPath);
            }
        }

        internal void EnsureDocumentSize(string path)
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
                    throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.CheckSizeFailed"), ex);
                }

                throw;
            }

            if (length > WordLimits.MaxDocumentBytes)
            {
                throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.OutputTooLarge"));
            }
        }

        internal void CommitTempFile(string tempPath, string targetPath, bool overwrite)
        {
            try
            {
                if (!overwrite && File.Exists(targetPath))
                {
                    throw new WordDocumentException(Localization.Format("Msg.Tools.Word.Error.TargetExists", ToDisplayPath(targetPath)));
                }

                if (overwrite && File.Exists(targetPath))
                {
                    try
                    {
                        File.Replace(tempPath, targetPath, null, true);
                    }
                    catch (PlatformNotSupportedException)
                    {
                        File.Delete(targetPath);
                        File.Move(tempPath, targetPath);
                    }
                    catch (IOException)
                    {
                        if (!File.Exists(targetPath) && File.Exists(tempPath))
                        {
                            File.Move(tempPath, targetPath);
                        }
                        else
                        {
                            throw;
                        }
                    }
                }
                else
                {
                    File.Move(tempPath, targetPath);
                }
            }
            catch (WordDocumentException)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (ex is IOException || ex is UnauthorizedAccessException)
                {
                    throw MapIoSaveException(ex, targetPath, overwrite);
                }

                throw;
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
                throw new WordDocumentException(_initializationError);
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
                throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.PathEmpty"));
            }

            string trimmed = path.Trim();
            if (trimmed.EndsWith("\\", StringComparison.Ordinal) || trimmed.EndsWith("/", StringComparison.Ordinal))
            {
                throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.PathMustBeFile"));
            }

            string normalized = trimmed.Replace('/', '\\');
            if (normalized.StartsWith("\\\\", StringComparison.Ordinal) ||
                normalized.StartsWith("\\", StringComparison.Ordinal))
            {
                throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.UncNotSupported"));
            }

            bool isAbsolute = Path.IsPathRooted(normalized);
            if (isAbsolute)
            {
                if (normalized.Length < 3 || !char.IsLetter(normalized[0]) || normalized[1] != ':' ||
                    normalized[2] != '\\')
                {
                    throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.AbsolutePathFormat"));
                }

                if (normalized.IndexOf(':', 2) >= 0)
                {
                    throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.InvalidPathCharacters"));
                }
            }
            else if (normalized.IndexOf(':') >= 0)
            {
                throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.InvalidPathCharacters"));
            }

            string[] segments = normalized.Split('\\');
            for (int i = 0; i < segments.Length; i++)
            {
                string segment = segments[i];
                if (isAbsolute && i == 0)
                {
                    if (segment.Length != 2 || segment[1] != ':' || !char.IsLetter(segment[0]))
                    {
                        throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.AbsolutePathFormat"));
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

                    throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.ParentTraversal"));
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
                    throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.InvalidPath"), ex);
                }

                throw;
            }

            if (full.Length > WordLimits.MaxPathLength)
            {
                throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.PathTooLong"));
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
                throw new WordDocumentException(allowImageRoots
                    ? Localization.Get("Msg.Tools.Word.Error.ImageOutsideAllowedRoots")
                    : Localization.Get("Msg.Tools.Word.Error.OutsideWorkspace"));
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
                throw new WordDocumentException(allowImageRoots
                    ? Localization.Get("Msg.Tools.Word.Error.ImageExtensionsOnly")
                    : Localization.Get("Msg.Tools.Word.Error.DocxOnly"));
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
                throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.InvalidPathCharacters"));
            }

            if (segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.InvalidPathCharacters"));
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
                throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.WindowsReservedName"));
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
                throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.OutsideAllowedRoot"));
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
                    throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.ReparsePointRejected"));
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

        private WordDocumentException MapIoSaveException(Exception exception, string targetPath, bool overwrite)
        {
            var io = exception as IOException;
            if (io != null)
            {
                int code = io.HResult & 0xFFFF;
                if (code == 0x20 || code == 0x21)
                {
                    return new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.Locked"), exception);
                }

                if (code == 0x70)
                {
                    return new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.DiskFull"), exception);
                }

                if (!overwrite && File.Exists(targetPath))
                {
                    return new WordDocumentException(Localization.Format("Msg.Tools.Word.Error.TargetExists", ToDisplayPath(targetPath)), exception);
                }
            }

            if (exception is UnauthorizedAccessException)
            {
                return new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.NoWritePermission"), exception);
            }

            return new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.SaveFailed"), exception);
        }
    }
}
