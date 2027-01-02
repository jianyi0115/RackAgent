using System.IO;
using System.Text;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using DocumentFormat.OpenXml.Wordprocessing;
using Microsoft.Extensions.AI;
using RackAgent.Abstractions;
using RackAgent.Tools;
using RackAgent.Tools.Word;
using Xunit;

namespace RackAgent.Tests;

public class WordToolsTests
{
    private sealed class TestDirectory : IDisposable
    {
        public TestDirectory(string prefix = "rackagent-word-")
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, true);
                }
            }
            catch
            {
            }
        }
    }

    private sealed class MapResolver : IToolImageResolver
    {
        private readonly Dictionary<string, string> _map;

        public MapResolver(Dictionary<string, string> map) => _map = map;

        public bool TryResolve(string reference, out string fullPath) =>
            _map.TryGetValue(reference, out fullPath!);
    }

    private static Dictionary<string, object?> Args(params object?[] pairs)
    {
        var arguments = new Dictionary<string, object?>();
        for (var i = 0; i + 1 < pairs.Length; i += 2)
        {
            arguments[(string)pairs[i]!] = pairs[i + 1];
        }

        return arguments;
    }

    private static string Invoke(AIFunction function, Dictionary<string, object?> arguments)
    {
        var result = function.InvokeAsync(new AIFunctionArguments(arguments), CancellationToken.None)
            .GetAwaiter().GetResult();
        return result?.ToString() ?? string.Empty;
    }

    private static AIFunction Tool(IEnumerable<AIFunction> functions, string name) =>
        functions.First(function => string.Equals(function.Name, name, StringComparison.Ordinal));

    [Fact]
    public void ToolsExposeFourFunctions()
    {
        using var root = new TestDirectory();
        var workspace = new WordWorkspace(root.Path, Array.Empty<string>());
        var names = new WordTools(workspace).CreateTools().Select(f => f.Name).ToList();
        Assert.Equal(4, names.Count);
        Assert.Contains("get_word_workspace_path", names);
        Assert.Contains("create_word_document", names);
        Assert.Contains("append_word_document", names);
        Assert.Contains("read_word_document", names);
    }

    [Fact]
    public void WorkspaceRejectsUnsafePathsAndHonorsImageRoots()
    {
        using var root = new TestDirectory();
        using var outside = new TestDirectory();
        using var imageRoot = new TestDirectory();
        var images = Path.Combine(root.Path, "images");
        Directory.CreateDirectory(images);
        File.WriteAllBytes(Path.Combine(images, "shot.png"), TestFixtures.CreatePng(40, 30));
        var externalImage = Path.Combine(imageRoot.Path, "external.png");
        File.WriteAllBytes(externalImage, TestFixtures.CreatePng(40, 30));

        var workspace = new WordWorkspace(root.Path, new[] { imageRoot.Path });
        Assert.Equal(Path.Combine(root.Path, "report.docx"), workspace.ResolveDocumentPath("report.docx"));
        Assert.Equal(Path.Combine(root.Path, "abs.docx"),
            workspace.ResolveDocumentPath(Path.Combine(root.Path, "abs.docx")));
        Assert.Equal(externalImage, workspace.ResolveImagePath(externalImage));
        Assert.Equal(Path.Combine(images, "shot.png"), workspace.ResolveImagePath("images/shot.png"));

        string[] rejected =
        {
            "", "   ", "..\\escape.docx", "a/../b.docx", "\\\\server\\share\\x.docx", "\\root.docx",
            "report.pdf", "report.md", "report", "report.docx.md", "CON.docx", "sub/CON.docx",
            "a:b.docx", "reports/", "reports",
        };
        foreach (var path in rejected)
        {
            var error = Assert.Throws<WordDocumentException>(() => workspace.ResolveDocumentPath(path));
            Assert.NotEmpty(error.Message);
        }

        Assert.Throws<WordDocumentException>(() =>
            workspace.ResolveDocumentPath(Path.Combine(outside.Path, "outside.docx")));
        Assert.Throws<WordDocumentException>(() => workspace.ResolveImagePath("images/missing.png"));
        Assert.Throws<WordDocumentException>(() => workspace.ResolveImagePath("images/shot.txt"));
    }

    [Fact]
    public void DefaultWorkspaceIncludesKnowledgeImagesRootAndHonorsWorkspaceOverride()
    {
        using var knowledgeRoot = new TestDirectory("word-knowledge-");
        using var workspaceRoot = new TestDirectory("word-workspace-");
        var previousKnowledge = Environment.GetEnvironmentVariable("RackAGENT_KNOWLEDGE_DIR");
        var previousWorkspace = Environment.GetEnvironmentVariable("WORKFLOW_WORD_WORKSPACE");
        try
        {
            Environment.SetEnvironmentVariable("RackAGENT_KNOWLEDGE_DIR", knowledgeRoot.Path);
            Environment.SetEnvironmentVariable("WORKFLOW_WORD_WORKSPACE", workspaceRoot.Path);
            var workspace = WordWorkspace.CreateDefault();
            Assert.Equal(workspaceRoot.Path, workspace.RootPath);
            var expected = Path.GetFullPath(Path.Combine(knowledgeRoot.Path, "images"));
            Assert.Contains(workspace.ImageRoots,
                root => string.Equals(root, expected, StringComparison.OrdinalIgnoreCase));

            Environment.SetEnvironmentVariable("WORKFLOW_WORD_WORKSPACE", "relative\\word");
            var invalid = WordWorkspace.CreateDefault();
            var error = Assert.Throws<WordDocumentException>(() => invalid.ResolveDocumentPath("a.docx"));
            Assert.Contains("绝对路径", error.Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable("RackAGENT_KNOWLEDGE_DIR", previousKnowledge);
            Environment.SetEnvironmentVariable("WORKFLOW_WORD_WORKSPACE", previousWorkspace);
        }
    }

    [Fact]
    public void CreateAppendReadRoundTripAndValidateDocument()
    {
        using var root = new TestDirectory();
        var workspace = new WordWorkspace(root.Path, Array.Empty<string>());
        var functions = new WordTools(workspace).CreateTools().ToList();
        var create = Tool(functions, "create_word_document");
        var append = Tool(functions, "append_word_document");
        var read = Tool(functions, "read_word_document");

        var markdown =
            "# 标题一\n\n" +
            "段落 **加粗** 与 *斜体*\n\n" +
            "- 项一\n- 项二\n\n" +
            "1. 第一\n2. 第二\n\n" +
            "| 名称 | 值 |\n| --- | --- |\n| A | 1 |\n\n" +
            "![图注](images/shot.png)\n";
        var imagesDir = Path.Combine(root.Path, "images");
        Directory.CreateDirectory(imagesDir);
        File.WriteAllBytes(Path.Combine(imagesDir, "shot.png"), TestFixtures.CreatePng(64, 48));

        var created = Invoke(create, Args(
            "path", "report.docx",
            "markdown", markdown,
            "title", "测试文档"));
        Assert.Contains("已创建 Word 文档", created);
        Assert.Contains("图片 1", created);

        var path = Path.Combine(root.Path, "report.docx");
        Assert.True(File.Exists(path));

        using (var package = WordprocessingDocument.Open(path, false))
        {
            var errors = new OpenXmlValidator().Validate(package).ToList();
            Assert.Empty(errors);
            Assert.Equal("测试文档", package.PackageProperties.Title);
            Assert.Equal("RackAgent", package.PackageProperties.Creator);
            Assert.Contains("RackAgent.Tools.Word", package.PackageProperties.Keywords);
            var main = package.MainDocumentPart!;
            Assert.Single(main.ImageParts);
            Assert.NotNull(main.StyleDefinitionsPart);
            Assert.NotNull(main.NumberingDefinitionsPart);
            var body = main.Document.Body!;
            Assert.Contains(body.Descendants<Table>(), table => table.Elements<TableRow>().Count() == 2);
            Assert.Contains(body.Descendants<ParagraphStyleId>(),
                style => style.Val == "RackAgentHeading1");
        }

        var appended = Invoke(append, Args("path", "report.docx", "markdown", "## 追加章节\n\n追加内容\n"));
        Assert.Contains("已追加 Word 文档", appended);

        var readText = Invoke(read, Args("path", "report.docx"));
        Assert.Contains("标题一", readText);
        Assert.Contains("追加章节", readText);
        Assert.Contains("追加内容", readText);
        Assert.Contains("| 名称 | 值 |", readText);
        Assert.Contains("![", readText);

        var duplicate = Invoke(create, Args("path", "report.docx", "markdown", "# 重复"));
        Assert.Contains("目标已存在", duplicate);

        var overwrite = Invoke(create, Args("path", "report.docx", "markdown", "# 覆盖", "overwrite", true));
        Assert.Contains("已创建 Word 文档", overwrite);
        var overwritten = Invoke(read, Args("path", "report.docx"));
        Assert.Contains("覆盖", overwritten);
        Assert.DoesNotContain("追加内容", overwritten);
    }

    [Fact]
    public void AppendRejectsNonOwnedDocumentWithoutModifyingIt()
    {
        using var root = new TestDirectory();
        var workspace = new WordWorkspace(root.Path, Array.Empty<string>());
        var functions = new WordTools(workspace).CreateTools().ToList();
        var append = Tool(functions, "append_word_document");
        var path = Path.Combine(root.Path, "foreign.docx");
        using (var package = WordprocessingDocument.Create(path, DocumentFormat.OpenXml.WordprocessingDocumentType.Document))
        {
            var main = package.AddMainDocumentPart();
            main.Document = new Document(new Body(new Paragraph(new Run(new Text("外部文档")))));
            package.PackageProperties.Title = "Foreign";
        }

        var before = File.ReadAllBytes(path);
        var result = Invoke(append, Args("path", "foreign.docx", "markdown", "## 追加"));
        Assert.Contains("仅支持由 Word 工具创建的文档", result);
        Assert.Equal(before, File.ReadAllBytes(path));

        var missing = Invoke(append, Args("path", "missing.docx", "markdown", "## 追加"));
        Assert.Contains("文档不存在", missing);
    }

    [Fact]
    public void KnowledgeImageReferenceIsResolvedThroughInvocationContext()
    {
        using var root = new TestDirectory();
        using var knowledgeRoot = new TestDirectory("word-kb-");
        var imagePath = Path.Combine(knowledgeRoot.Path, "images", "doc1", "word", "img_001.png");
        Directory.CreateDirectory(Path.GetDirectoryName(imagePath)!);
        File.WriteAllBytes(imagePath, TestFixtures.CreatePng(120, 80));

        var workspace = new WordWorkspace(root.Path, Array.Empty<string>());
        var functions = new WordTools(workspace).CreateTools().ToList();
        var create = Tool(functions, "create_word_document");
        var markdown = "# 知识库文档\n\n![零点校准界面](knowledgeqa-image://img_9f2c4b7a_001)\n";

        var withoutResolver = Invoke(create, Args("path", "kb.docx", "markdown", markdown));
        Assert.Contains("图片文件不存在", withoutResolver);
        Assert.False(File.Exists(Path.Combine(root.Path, "kb.docx")));

        var resolver = new MapResolver(new Dictionary<string, string>
        {
            ["knowledgeqa-image://img_9f2c4b7a_001"] = imagePath,
        });
        using (ToolInvocationContext.Use(false, resolver))
        {
            var created = Invoke(create, Args("path", "kb.docx", "markdown", markdown));
            Assert.Contains("已创建 Word 文档", created);
            Assert.Contains("图片 1", created);
        }

        using var package = WordprocessingDocument.Open(Path.Combine(root.Path, "kb.docx"), false);
        Assert.Single(package.MainDocumentPart!.ImageParts);
    }

    [Fact]
    public void InvalidImageFailsWithoutLeavingPartialOutput()
    {
        using var root = new TestDirectory();
        var workspace = new WordWorkspace(root.Path, Array.Empty<string>());
        var functions = new WordTools(workspace).CreateTools().ToList();
        var create = Tool(functions, "create_word_document");

        var result = Invoke(create, Args("path", "bad.docx", "markdown", "# 文档\n\n![缺失](missing.png)"));
        Assert.Contains("图片文件不存在", result);
        Assert.False(File.Exists(Path.Combine(root.Path, "bad.docx")));
        Assert.Empty(Directory.GetFiles(root.Path, "~word-*.tmp"));
    }

    [Fact]
    public void InvalidArgumentsAndEmptyContentReturnReadableErrors()
    {
        using var root = new TestDirectory();
        var workspace = new WordWorkspace(root.Path, Array.Empty<string>());
        var functions = new WordTools(workspace).CreateTools().ToList();
        var create = Tool(functions, "create_word_document");
        var read = Tool(functions, "read_word_document");

        Assert.Contains("文档内容不能为空", Invoke(create, Args("path", "a.docx", "markdown", "   ")));
        Assert.Contains("路径", Invoke(create, Args("path", "../escape.docx", "markdown", "# x")));
        Assert.Contains("文档不存在", Invoke(read, Args("path", "missing.docx")));

        File.WriteAllText(Path.Combine(root.Path, "notdocx.docx"), "not a zip");
        Assert.Contains("不是有效的 Word", Invoke(read, Args("path", "notdocx.docx")));
    }
}
