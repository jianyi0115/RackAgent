using System.IO;
using System.Text;
using Microsoft.Extensions.AI;
using PdfSharp.Pdf.IO;
using RackAgent.Abstractions;
using RackAgent.Markdown;
using RackAgent.Tools;
using RackAgent.Tools.Pdf;
using Xunit;

namespace RackAgent.Tests;

public class PdfToolsTests
{
    private sealed class TestDirectory : IDisposable
    {
        public TestDirectory(string prefix = "rackagent-pdf-")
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
    public void WorkspaceRejectsUnsafePathsAndHonorsImageRoots()
    {
        using var root = new TestDirectory("pdf-root-");
        using var outside = new TestDirectory("pdf-outside-");
        using var imageRoot = new TestDirectory("pdf-images-");
        var images = Path.Combine(root.Path, "images");
        Directory.CreateDirectory(images);
        File.WriteAllBytes(Path.Combine(images, "shot.png"), TestFixtures.CreatePng(40, 30));
        var externalImage = Path.Combine(imageRoot.Path, "external.png");
        File.WriteAllBytes(externalImage, TestFixtures.CreatePng(40, 30));

        var workspace = new PdfWorkspace(root.Path, new[] { imageRoot.Path });
        Assert.Equal(Path.Combine(root.Path, "report.pdf"), workspace.ResolveDocumentPath("report.pdf"));
        Assert.Equal(Path.Combine(root.Path, "abs.pdf"),
            workspace.ResolveDocumentPath(Path.Combine(root.Path, "abs.pdf")));
        Assert.Equal(externalImage, workspace.ResolveImagePath(externalImage));
        Assert.Equal(Path.Combine(images, "shot.png"), workspace.ResolveImagePath("images/shot.png"));

        string[] rejected =
        {
            "", "   ", "..\\escape.pdf", "a/../b.pdf", "\\\\server\\share\\x.pdf", "\\root.pdf",
            "report.md", "report.docx", "report", "report.pdf.md", "CON.pdf", "sub/CON.pdf",
            "a:b.pdf", "reports/", "reports",
        };
        foreach (var path in rejected)
        {
            var error = Assert.Throws<PdfDocumentException>(() => workspace.ResolveDocumentPath(path));
            Assert.NotEmpty(error.Message);
        }

        Assert.Throws<PdfDocumentException>(() =>
            workspace.ResolveDocumentPath(Path.Combine(outside.Path, "outside.pdf")));
        Assert.Throws<PdfDocumentException>(() => workspace.ResolveImagePath("images/missing.png"));
        Assert.Throws<PdfDocumentException>(() => workspace.ResolveImagePath("images/shot.txt"));
    }

    [Fact]
    public void DefaultWorkspaceIncludesKnowledgeImagesRoot()
    {
        using var knowledgeRoot = new TestDirectory("pdf-knowledge-");
        var previous = Environment.GetEnvironmentVariable("RackAGENT_KNOWLEDGE_DIR");
        try
        {
            Environment.SetEnvironmentVariable("RackAGENT_KNOWLEDGE_DIR", knowledgeRoot.Path);
            var workspace = PdfWorkspace.CreateDefault();
            var expected = Path.GetFullPath(Path.Combine(knowledgeRoot.Path, "images"));
            Assert.Contains(workspace.ImageRoots,
                root => string.Equals(root, expected, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Environment.SetEnvironmentVariable("RackAGENT_KNOWLEDGE_DIR", previous);
        }
    }

    [Fact]
    public void ToolsCreateAppendAndPreserveSourceHash()
    {
        using var root = new TestDirectory();
        var workspace = new PdfWorkspace(root.Path, Array.Empty<string>());
        var functions = new PdfTools(workspace, () => new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc))
            .CreateTools().ToList();

        Assert.Equal(3, functions.Count);
        Assert.Contains(functions, f => f.Name == "get_pdf_workspace_path");
        Assert.Contains(functions, f => f.Name == "create_pdf_document");
        Assert.Contains(functions, f => f.Name == "append_pdf_document");

        var create = Tool(functions, "create_pdf_document");
        var append = Tool(functions, "append_pdf_document");
        var path = Path.Combine(root.Path, "report.pdf");

        var created = Invoke(create, Args(
            "path", "report.pdf",
            "markdown", "# 标题\n\n段落 **加粗** 与 *斜体*\n\n| 列A | 列B |\n| --- | --- |\n| 1 | 2 |\n\n- 项目一\n- 项目二\n",
            "title", "测试文档"));
        Assert.Contains("已创建 PDF 文档", created);
        Assert.Contains(path, created);
        Assert.True(File.Exists(path));
        Assert.True(File.Exists(path + ".md"));
        Assert.Contains("# 标题", File.ReadAllText(path + ".md", Encoding.UTF8));

        using (var pdf = PdfReader.Open(path, PdfDocumentOpenMode.Import))
        {
            Assert.True(pdf.PageCount >= 1);
            Assert.Equal("测试文档", pdf.Info.Title);
            Assert.Contains(PdfLimits.DocumentMarker, pdf.Info.Keywords);
        }

        var appended = Invoke(append, Args("path", "report.pdf", "markdown", "## 追加\n\n追加段落\n"));
        Assert.Contains("已追加内容到 PDF 文档", appended);
        Assert.Contains("## 追加", File.ReadAllText(path + ".md", Encoding.UTF8));
        using (var pdf = PdfReader.Open(path, PdfDocumentOpenMode.Import))
        {
            Assert.Contains(PdfLimits.DocumentMarker, pdf.Info.Keywords);
            Assert.Contains(PdfLimits.SourceHashPrefix, pdf.Info.Keywords);
        }

        var duplicate = Invoke(create, Args("path", "report.pdf", "markdown", "# 重复"));
        Assert.Contains("目标已存在", duplicate);

        var overwrite = Invoke(create, Args("path", "report.pdf", "markdown", "# 覆盖", "overwrite", true));
        Assert.Contains("已创建 PDF 文档", overwrite);
        var overwrittenSidecar = File.ReadAllText(path + ".md", Encoding.UTF8);
        Assert.DoesNotContain("追加", overwrittenSidecar);

        var missing = Invoke(append, Args("path", "missing.pdf", "markdown", "内容"));
        Assert.Contains("文档不存在", missing);
    }

    [Fact]
    public void AppendRejectsTamperedSidecarWithoutModifyingPdf()
    {
        using var root = new TestDirectory();
        var workspace = new PdfWorkspace(root.Path, Array.Empty<string>());
        var functions = new PdfTools(workspace, () => new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc))
            .CreateTools().ToList();
        var create = Tool(functions, "create_pdf_document");
        var append = Tool(functions, "append_pdf_document");

        var created = Invoke(create, Args("path", "doc.pdf", "markdown", "# 原始"));
        Assert.Contains("已创建 PDF 文档", created);
        var pdfPath = Path.Combine(root.Path, "doc.pdf");
        var beforeBytes = File.ReadAllBytes(pdfPath);

        File.WriteAllText(pdfPath + ".md", "# 被篡改", new UTF8Encoding(false));
        var result = Invoke(append, Args("path", "doc.pdf", "markdown", "# 追加"));
        Assert.Contains("源文件与文档不一致", result);
        Assert.Equal(beforeBytes, File.ReadAllBytes(pdfPath));

        File.Delete(pdfPath + ".md");
        var missingSidecar = Invoke(append, Args("path", "doc.pdf", "markdown", "# 追加"));
        Assert.Contains("源文件丢失", missingSidecar);
        Assert.Equal(beforeBytes, File.ReadAllBytes(pdfPath));
    }

    [Fact]
    public void InvalidImageFailsWithoutLeavingPartialOutput()
    {
        using var root = new TestDirectory();
        var workspace = new PdfWorkspace(root.Path, Array.Empty<string>());
        var functions = new PdfTools(workspace, () => new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc))
            .CreateTools().ToList();
        var create = Tool(functions, "create_pdf_document");

        var result = Invoke(create, Args("path", "bad.pdf", "markdown", "# 文档\n\n![缺失](missing.png)"));
        Assert.Contains("图片文件不存在", result);
        Assert.False(File.Exists(Path.Combine(root.Path, "bad.pdf")));
        Assert.False(File.Exists(Path.Combine(root.Path, "bad.pdf.md")));
    }

    [Fact]
    public void KnowledgeImageReferenceIsResolvedThroughInvocationContext()
    {
        using var root = new TestDirectory();
        using var knowledgeRoot = new TestDirectory("pdf-kb-");
        var imagePath = Path.Combine(knowledgeRoot.Path, "images", "doc1", "page_001", "img_001.png");
        Directory.CreateDirectory(Path.GetDirectoryName(imagePath)!);
        File.WriteAllBytes(imagePath, TestFixtures.CreatePng(120, 80));

        var workspace = new PdfWorkspace(root.Path, Array.Empty<string>());
        var functions = new PdfTools(workspace, () => new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc))
            .CreateTools().ToList();
        var create = Tool(functions, "create_pdf_document");
        var markdown = "# 知识库报告\n\n![零点校准界面](knowledgeqa-image://img_9f2c4b7a_001)\n";

        var withoutResolver = Invoke(create, Args("path", "kb.pdf", "markdown", markdown));
        Assert.Contains("图片文件不存在", withoutResolver);

        var resolver = new MapResolver(new Dictionary<string, string>
        {
            ["knowledgeqa-image://img_9f2c4b7a_001"] = imagePath,
        });
        using (ToolInvocationContext.Use(false, resolver))
        {
            var created = Invoke(create, Args("path", "kb.pdf", "markdown", markdown));
            Assert.Contains("已创建 PDF 文档", created);
            Assert.Contains("图片 1", created);
            Assert.True(File.Exists(Path.Combine(root.Path, "kb.pdf")));
        }
    }

    [Fact]
    public void KnowledgeImageReferenceRejectsNonImageExtension()
    {
        using var root = new TestDirectory();
        using var knowledgeRoot = new TestDirectory("pdf-kb-ext-");
        var imagePath = Path.Combine(knowledgeRoot.Path, "img.txt");
        File.WriteAllText(imagePath, "not an image");
        var workspace = new PdfWorkspace(root.Path, Array.Empty<string>());
        var resolver = new MapResolver(new Dictionary<string, string>
        {
            ["knowledgeqa-image://bad"] = imagePath,
        });

        Assert.Throws<PdfDocumentException>(() =>
        {
            using (ToolInvocationContext.Use(false, resolver))
            {
                return workspace.ResolveImagePath("knowledgeqa-image://bad");
            }
        });
    }
}
