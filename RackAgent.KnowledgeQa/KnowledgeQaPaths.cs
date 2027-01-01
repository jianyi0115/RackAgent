namespace RackAgent.KnowledgeQa;

/// <summary>知识库文件系统布局。知识库根固定在 exe 目录的 knowledge 下，可用 RackAGENT_KNOWLEDGE_DIR 覆盖。</summary>
public static class KnowledgeQaPaths
{
    private const string OverrideVariable = "RackAGENT_KNOWLEDGE_DIR";

    public static string Root
    {
        get
        {
            var overridden = Environment.GetEnvironmentVariable(OverrideVariable);
            if (!string.IsNullOrWhiteSpace(overridden))
            {
                return Path.GetFullPath(overridden.Trim());
            }

            return Path.Combine(AppContext.BaseDirectory, "knowledge");
        }
    }

    public static string LibraryDirectory => Path.Combine(Root, "library");

    public static string CatalogFile => Path.Combine(LibraryDirectory, "catalog.json");

    public static string SourcesDirectory(string docId) => Path.Combine(LibraryDirectory, "sources", docId);

    public static string JsonStorageRoot => Path.Combine(Root, "storage", "json");

    public static string JsonDocumentDirectory(string docId) => Path.Combine(JsonStorageRoot, docId);

    public static string ImagesRoot => Path.Combine(Root, "images");

    public static string ImagesDirectory(string docId) => Path.Combine(ImagesRoot, docId);

    public static string IndexDirectory => Path.Combine(Root, "index");

    public static string DatabaseFile => Path.Combine(IndexDirectory, "knowledge.db");

    public static string StagingRoot => Path.Combine(Root, "staging");

    public static string StagingDirectory(string jobId) => Path.Combine(StagingRoot, jobId);

    public static string ToRelative(string absolutePath)
    {
        var root = Path.GetFullPath(Root);
        var full = Path.GetFullPath(absolutePath);
        var relative = Path.GetRelativePath(root, full);
        return relative.Replace('\\', '/');
    }

    public static string ToAbsolute(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return Root;
        }

        var normalized = relativePath.Replace('/', Path.DirectorySeparatorChar);
        return Path.GetFullPath(Path.Combine(Root, normalized));
    }
}
