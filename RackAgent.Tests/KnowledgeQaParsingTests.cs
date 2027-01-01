using System.IO;
using RackAgent.KnowledgeQa;
using RackAgent.KnowledgeQa.Parsing;
using Xunit;

namespace RackAgent.Tests;

public sealed class KnowledgeQaParsingTests : IDisposable
{
    private readonly string _dir = TestPaths.CreateTempDirectory("parsing");

    public void Dispose() => TestPaths.TryDelete(_dir);

    [Fact]
    public void Tokenizer_ChineseBigrams_LatinLower_AndPunctuation()
    {
        var tokenizer = new KnowledgeQaTokenizer();
        var tokens = tokenizer.TokenizeForIndex("零点校准 E102，启动 Pump-X！");
        Assert.Contains("零点", tokens);
        Assert.Contains("点校", tokens);
        Assert.Contains("校准", tokens);
        Assert.Contains("e102", tokens);
        Assert.Contains("pump", tokens);
        Assert.Contains("x", tokens);
        Assert.DoesNotContain("，", tokens);

        // NFKC 全角转半角并小写
        var fullWidth = tokenizer.TokenizeQuery("Ｅ１０２　零点");
        Assert.Contains("e102", fullWidth);
        Assert.Contains("零点", fullWidth);

        // 单字 CJK 保留
        Assert.Equal(new[] { "泵" }, tokenizer.TokenizeQuery("泵"));
        Assert.Empty(tokenizer.TokenizeQuery("，。！ "));
    }

    [Fact]
    public void Identity_NormalizesTitleAndModule()
    {
        var key = KnowledgeQaIdentity.NormalizeKey("  XX   仪器  操作手册 ", "校准模块");
        var same = KnowledgeQaIdentity.NormalizeKey("xx 仪器 操作手册", " 校准模块 ");
        Assert.Equal(key, same);
        Assert.NotEqual(key, KnowledgeQaIdentity.NormalizeKey("xx 仪器 操作手册", "测量模块"));
        Assert.NotEqual(key, KnowledgeQaIdentity.NormalizeKey("xx 仪器 操作手册", null));
    }

    [Fact]
    public void DocxParser_ReadsParagraphsTableHeadingsAndImages()
    {
        var path = Path.Combine(_dir, "manual.docx");
        TestFixtures.CreateDocx(path, TestFixtures.CreatePng(120, 90));

        var parsed = new DocxParser().Parse(path);

        Assert.Equal(KnowledgeQaConstants.LocatorParagraph, parsed.LocatorKind);
        Assert.Equal(6, parsed.Blocks.Count); // heading, text, 2 table rows, end, image paragraph
        Assert.Equal(6, parsed.LocatorCount);
        Assert.Equal("第一章 概述", parsed.Blocks[0].Text);
        Assert.Equal(1, parsed.Blocks[0].HeadingLevel);
        Assert.Equal("参数 | 数值", parsed.Blocks[2].Text);
        Assert.Equal("零点校准误差 | E102", parsed.Blocks[3].Text);
        Assert.All(parsed.Blocks, block => Assert.Equal(block.LocatorStart, block.LocatorEnd));
        Assert.Equal(new[] { 1, 2, 3, 4, 5, 6 }, parsed.Blocks.Select(b => b.LocatorStart));

        var image = Assert.Single(parsed.Images);
        Assert.Equal(120, image.Width);
        Assert.Equal(90, image.Height);
        Assert.Equal(6, image.ParagraphNo);
        Assert.Equal("png", image.Format);
        Assert.NotEmpty(image.Sha256);
    }

    [Fact]
    public void PdfParser_ExtractsPageTextAndLocators()
    {
        var path = Path.Combine(_dir, "manual.pdf");
        File.WriteAllText(path, TestFixtures.CreateTextPdf(
            "Pump zero calibration procedure. Set parameter E102 to zero before operation.",
            "Chapter two: daily maintenance steps and error code lookup table."));

        var parsed = new PdfParser().Parse(path);

        Assert.Equal(KnowledgeQaConstants.LocatorPage, parsed.LocatorKind);
        Assert.Equal(2, parsed.Blocks.Count);
        Assert.Equal(1, parsed.Blocks[0].LocatorStart);
        Assert.Contains("E102", parsed.Blocks[0].Text);
        Assert.Equal(2, parsed.Blocks[1].LocatorStart);
        Assert.Contains("maintenance", parsed.Blocks[1].Text);
        Assert.Equal(2, parsed.LocatorCount);
    }

    [Fact]
    public void PdfParser_ScannedPdf_ThrowsWithPageNumbers()
    {
        var path = Path.Combine(_dir, "scanned.pdf");
        File.WriteAllText(path, TestFixtures.CreateScannedPdf());

        var ex = Assert.Throws<ScanNotSupportedException>(() => new PdfParser().Parse(path));
        Assert.Contains("第 1 页", ex.Message);
        Assert.Contains("OCR", ex.Message);
        Assert.Equal(new[] { 1 }, ex.Pages);
    }

    [Fact]
    public void TextLayerDetector_FlagsLowAverageAndBitmapPages()
    {
        var lowAverage = new[]
        {
            new TextLayerDetector.PageInfo(1, 5, false),
            new TextLayerDetector.PageInfo(2, 10, true),
        };
        Assert.Equal(new[] { 1, 2 }, TextLayerDetector.FindScannedPages(lowAverage));

        var mixed = new[]
        {
            new TextLayerDetector.PageInfo(1, 100, false),
            new TextLayerDetector.PageInfo(2, 100, false),
            new TextLayerDetector.PageInfo(3, 3, true),
        };
        Assert.Equal(new[] { 3 }, TextLayerDetector.FindScannedPages(mixed));

        var good = new[]
        {
            new TextLayerDetector.PageInfo(1, 100, true),
            new TextLayerDetector.PageInfo(2, 80, false),
        };
        Assert.Empty(TextLayerDetector.FindScannedPages(good));
    }
}
