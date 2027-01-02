using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using A = DocumentFormat.OpenXml.Drawing;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;
using Localization = RackAgent.Tools.Word.Localization;
using RackAgent.Markdown;

namespace RackAgent.Tools.Word
{
    /// <summary>块 AST 到 WordprocessingML 的确定性渲染器（创建与追加）。</summary>
    internal static class WordDocumentWriter
    {
        private const string ImageRelationshipUri = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/image";
        private const string GraphicDataUri = "http://schemas.openxmlformats.org/drawingml/2006/picture";

        public static void CreateNew(
            string path,
            IReadOnlyList<DocumentBlock> blocks,
            string title,
            WordWorkspace workspace,
            DateTime utcNow,
            bool allowExternalFileAccess = false)
        {
            using (WordprocessingDocument package = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document))
            {
                MainDocumentPart mainPart = package.AddMainDocumentPart();
                mainPart.Document = new Document();
                var body = new Body();
                mainPart.Document.Append(body);

                StyleDefinitionsPart stylesPart = mainPart.AddNewPart<StyleDefinitionsPart>();
                stylesPart.Styles = WordStyles.CreateStyles();

                NumberingDefinitionsPart numberingPart = mainPart.AddNewPart<NumberingDefinitionsPart>();
                numberingPart.Numbering = new Numbering();

                var context = new WriteContext(workspace, mainPart, numberingPart, 0, 1, NextDocPrId(mainPart), 0,
                    allowExternalFileAccess);
                foreach (DocumentBlock block in blocks)
                {
                    foreach (OpenXmlElement element in RenderBlock(block, context))
                    {
                        body.Append(element);
                    }
                }

                body.Append(CreateSectionProperties());
                SetCreatedCoreProperties(package, title, utcNow);
                mainPart.Document.Save();
            }
        }

        public static void Append(
            string path,
            IReadOnlyList<DocumentBlock> blocks,
            WordWorkspace workspace,
            DateTime utcNow,
            bool allowExternalFileAccess = false)
        {
            using (WordprocessingDocument package = WordprocessingDocument.Open(path, true))
            {
                MainDocumentPart mainPart = package.MainDocumentPart;
                if (mainPart == null || mainPart.Document == null || mainPart.Document.Body == null)
                {
                    throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.AppendMissingBody"));
                }

                if (!HasOwnMarker(package, mainPart))
                {
                    throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.OnlyCreatedByWord"));
                }

                NumberingDefinitionsPart numberingPart = mainPart.NumberingDefinitionsPart;
                if (numberingPart == null)
                {
                    numberingPart = mainPart.AddNewPart<NumberingDefinitionsPart>();
                }

                if (numberingPart.Numbering == null)
                {
                    numberingPart.Numbering = new Numbering();
                }

                var context = new WriteContext(
                    workspace,
                    mainPart,
                    numberingPart,
                    NextAbstractNumId(numberingPart.Numbering),
                    NextNumId(numberingPart.Numbering),
                    NextDocPrId(mainPart),
                    mainPart.ImageParts.Count(),
                    allowExternalFileAccess);

                Body body = mainPart.Document.Body;
                SectionProperties sectionProperties = body.Elements<SectionProperties>().LastOrDefault();
                foreach (DocumentBlock block in blocks)
                {
                    foreach (OpenXmlElement element in RenderBlock(block, context))
                    {
                        if (sectionProperties != null)
                        {
                            sectionProperties.InsertBeforeSelf(element);
                        }
                        else
                        {
                            body.Append(element);
                        }
                    }
                }

                if (sectionProperties == null)
                {
                    body.Append(CreateSectionProperties());
                }

                package.PackageProperties.Modified = utcNow;
                package.PackageProperties.LastModifiedBy = "RackAgent";
                if (package.PackageProperties.Created == null)
                {
                    package.PackageProperties.Created = utcNow;
                }

                mainPart.Document.Save();
            }
        }

        public static bool IsOwnDocument(string path)
        {
            using (WordprocessingDocument package = WordprocessingDocument.Open(path, false))
            {
                MainDocumentPart mainPart = package.MainDocumentPart;
                if (mainPart == null)
                {
                    return false;
                }

                return HasOwnMarker(package, mainPart);
            }
        }

        private static bool HasOwnMarker(WordprocessingDocument package, MainDocumentPart mainPart)
        {
            string keywords = package.PackageProperties.Keywords;
            bool marker = keywords != null && keywords.IndexOf(WordLimits.DocumentMarker, StringComparison.Ordinal) >= 0;
            if (!marker)
            {
                return false;
            }

            StyleDefinitionsPart stylesPart = mainPart.StyleDefinitionsPart;
            if (stylesPart == null || stylesPart.Styles == null)
            {
                return false;
            }

            return stylesPart.Styles.Elements<Style>().Any(style =>
                style.StyleId != null &&
                string.Equals(style.StyleId.Value, WordStyles.NormalStyleId, StringComparison.Ordinal));
        }

        private static IEnumerable<OpenXmlElement> RenderBlock(DocumentBlock block, WriteContext context)
        {
            if (block is HeadingBlock)
            {
                return new OpenXmlElement[] { RenderHeading((HeadingBlock)block) };
            }

            if (block is ParagraphBlock)
            {
                return new OpenXmlElement[] { RenderParagraph((ParagraphBlock)block) };
            }

            if (block is ListBlock)
            {
                return RenderList((ListBlock)block, context);
            }

            if (block is TableBlock)
            {
                return new OpenXmlElement[] { RenderTable((TableBlock)block) };
            }

            if (block is ImageBlock)
            {
                return RenderImage((ImageBlock)block, context);
            }

            throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.UnsupportedBlock"));
        }

        private static Paragraph RenderHeading(HeadingBlock block)
        {
            var paragraph = new Paragraph();
            var paragraphProperties = new ParagraphProperties();
            paragraphProperties.Append(new ParagraphStyleId { Val = WordStyles.HeadingStyleId(block.Level) });
            paragraphProperties.Append(new OutlineLevel { Val = block.Level - 1 });
            paragraph.Append(paragraphProperties);
            AppendInlines(paragraph, block.Inlines, false);
            return paragraph;
        }

        private static Paragraph RenderParagraph(ParagraphBlock block)
        {
            var paragraph = new Paragraph();
            var paragraphProperties = new ParagraphProperties();
            paragraphProperties.Append(new ParagraphStyleId { Val = WordStyles.NormalStyleId });
            paragraph.Append(paragraphProperties);
            AppendInlines(paragraph, block.Inlines, false);
            return paragraph;
        }

        private static IEnumerable<OpenXmlElement> RenderList(ListBlock block, WriteContext context)
        {
            int numId = context.GetListNumId(block.Ordered);
            var paragraphs = new List<OpenXmlElement>();
            foreach (List<InlineRun> item in block.Items)
            {
                var paragraph = new Paragraph();
                var paragraphProperties = new ParagraphProperties();
                paragraphProperties.Append(new ParagraphStyleId { Val = WordStyles.ListParagraphStyleId });
                var numberingProperties = new NumberingProperties();
                numberingProperties.Append(new NumberingLevelReference { Val = 0 });
                numberingProperties.Append(new NumberingId { Val = numId });
                paragraphProperties.Append(numberingProperties);
                paragraph.Append(paragraphProperties);
                AppendInlines(paragraph, item, false);
                paragraphs.Add(paragraph);
            }

            return paragraphs;
        }

        private static Table RenderTable(TableBlock block)
        {
            int columnCount = 0;
            if (block.Rows.Count > 0)
            {
                columnCount = block.Rows[0].Cells.Count;
            }

            if (columnCount <= 0)
            {
                throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.TableNoColumns"));
            }

            var table = new Table();
            var tableProperties = new TableProperties();
            tableProperties.Append(new TableWidth { Type = TableWidthUnitValues.Pct, Width = "5000" });
            tableProperties.Append(CreateTableBorders());
            tableProperties.Append(CreateTableCellMargins());
            table.Append(tableProperties);

            var tableGrid = new TableGrid();
            int columnWidth = 9026 / columnCount;
            if (columnWidth <= 0)
            {
                columnWidth = 1;
            }

            for (int i = 0; i < columnCount; i++)
            {
                tableGrid.Append(new GridColumn { Width = columnWidth.ToString() });
            }

            table.Append(tableGrid);

            for (int rowIndex = 0; rowIndex < block.Rows.Count; rowIndex++)
            {
                TableRowBlock sourceRow = block.Rows[rowIndex];
                bool isHeader = rowIndex == 0;
                var row = new TableRow();
                if (isHeader)
                {
                    var rowProperties = new TableRowProperties();
                    rowProperties.Append(new TableHeader());
                    row.Append(rowProperties);
                }

                foreach (TableCellBlock sourceCell in sourceRow.Cells)
                {
                    row.Append(RenderTableCell(sourceCell, isHeader));
                }

                table.Append(row);
            }

            return table;
        }

        private static TableCell RenderTableCell(TableCellBlock sourceCell, bool isHeader)
        {
            var cell = new TableCell();
            var cellProperties = new TableCellProperties();
            if (isHeader)
            {
                cellProperties.Append(new Shading
                {
                    Val = ShadingPatternValues.Clear,
                    Color = "auto",
                    Fill = "D9E2F3"
                });
            }

            cell.Append(cellProperties);

            var paragraph = new Paragraph();
            var paragraphProperties = new ParagraphProperties();
            paragraphProperties.Append(new ParagraphStyleId { Val = WordStyles.TableTextStyleId });
            paragraph.Append(paragraphProperties);
            AppendInlines(paragraph, sourceCell.Inlines, isHeader);
            cell.Append(paragraph);
            return cell;
        }

        private static TableBorders CreateTableBorders()
        {
            var borders = new TableBorders();
            borders.Append(CreateBorder(new TopBorder()));
            borders.Append(CreateBorder(new LeftBorder()));
            borders.Append(CreateBorder(new BottomBorder()));
            borders.Append(CreateBorder(new RightBorder()));
            borders.Append(CreateBorder(new InsideHorizontalBorder()));
            borders.Append(CreateBorder(new InsideVerticalBorder()));
            return borders;
        }

        private static BorderType CreateBorder(BorderType border)
        {
            border.Val = BorderValues.Single;
            border.Size = 4U;
            border.Space = 0U;
            border.Color = "000000";
            return border;
        }

        private static TableCellMarginDefault CreateTableCellMargins()
        {
            var margins = new TableCellMarginDefault();
            margins.Append(new TopMargin { Width = "80", Type = TableWidthUnitValues.Dxa });
            margins.Append(new TableCellLeftMargin { Width = 80, Type = TableWidthValues.Dxa });
            margins.Append(new BottomMargin { Width = "80", Type = TableWidthUnitValues.Dxa });
            margins.Append(new TableCellRightMargin { Width = 80, Type = TableWidthValues.Dxa });
            return margins;
        }

        private static IEnumerable<OpenXmlElement> RenderImage(ImageBlock block, WriteContext context)
        {
            string fullPath = context.Workspace.ResolveImagePath(block.ImagePath, context.AllowExternalFileAccess);
            WordImageData image = WordImage.Load(fullPath);
            if (context.ExistingImageCount + context.NewImageCount >= WordLimits.MaxImagesPerDocument)
            {
                throw new WordDocumentException(Localization.Format("Msg.Tools.Word.Error.TooManyImages", WordLimits.MaxImagesPerDocument));
            }

            context.NewImageCount++;
            ImagePart imagePart = image.Format == WordImageFormat.Png
                ? context.MainPart.AddImagePart(ImagePartType.Png)
                : context.MainPart.AddImagePart(ImagePartType.Jpeg);
            using (var stream = new MemoryStream(image.Bytes))
            {
                imagePart.FeedData(stream);
            }

            string relationshipId = context.MainPart.GetIdOfPart(imagePart);
            uint docPrId = context.NextDocPrId++;
            var elements = new List<OpenXmlElement>();

            var paragraph = new Paragraph();
            var paragraphProperties = new ParagraphProperties();
            paragraphProperties.Append(new Justification { Val = JustificationValues.Center });
            paragraph.Append(paragraphProperties);

            var run = new Run();
            run.Append(CreateDrawing(relationshipId, docPrId, image, block.Caption));
            paragraph.Append(run);
            elements.Add(paragraph);

            if (!string.IsNullOrEmpty(block.Caption))
            {
                var caption = new Paragraph();
                var captionProperties = new ParagraphProperties();
                captionProperties.Append(new ParagraphStyleId { Val = WordStyles.CaptionStyleId });
                caption.Append(captionProperties);
                AppendPlainText(caption, block.Caption);
                elements.Add(caption);
            }

            return elements;
        }

        private static Drawing CreateDrawing(string relationshipId, uint docPrId, WordImageData image, string caption)
        {
            string description = CleanRunText(caption ?? string.Empty);
            var drawing = new Drawing();
            var inline = new DW.Inline(
                new DW.Extent { Cx = image.WidthEmu, Cy = image.HeightEmu },
                new DW.EffectExtent { LeftEdge = 0L, TopEdge = 0L, RightEdge = 0L, BottomEdge = 0L },
                new DW.DocProperties { Id = docPrId, Name = "Picture " + docPrId, Description = description },
                new DW.NonVisualGraphicFrameDrawingProperties(
                    new A.GraphicFrameLocks { NoChangeAspect = true }))
            {
                DistanceFromTop = 0U,
                DistanceFromBottom = 0U,
                DistanceFromLeft = 0U,
                DistanceFromRight = 0U
            };

            var graphic = new A.Graphic();
            var graphicData = new A.GraphicData { Uri = GraphicDataUri };
            var picture = new PIC.Picture(
                new PIC.NonVisualPictureProperties(
                    new PIC.NonVisualDrawingProperties
                    {
                        Id = docPrId,
                        Name = "Picture " + docPrId,
                        Description = description
                    },
                    new PIC.NonVisualPictureDrawingProperties()),
                new PIC.BlipFill(
                    new A.Blip { Embed = relationshipId },
                    new A.Stretch(new A.FillRectangle())),
                new PIC.ShapeProperties(
                    new A.Transform2D(
                        new A.Offset { X = 0L, Y = 0L },
                        new A.Extents { Cx = image.WidthEmu, Cy = image.HeightEmu }),
                    new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle }));
            graphicData.Append(picture);
            graphic.Append(graphicData);
            inline.Append(graphic);
            drawing.Append(inline);
            return drawing;
        }

        private static void AppendInlines(Paragraph paragraph, List<InlineRun> inlines, bool forceBold)
        {
            if (inlines == null)
            {
                return;
            }

            foreach (InlineRun inline in inlines)
            {
                if (inline.IsLineBreak)
                {
                    paragraph.Append(new Run(new Break()));
                    continue;
                }

                string text = CleanRunText(inline.Text);
                if (text.Length == 0)
                {
                    continue;
                }

                var run = new Run();
                bool bold = forceBold || inline.Bold;
                if (bold || inline.Italic)
                {
                    var runProperties = new RunProperties();
                    if (bold)
                    {
                        runProperties.Append(new Bold());
                    }

                    if (inline.Italic)
                    {
                        runProperties.Append(new Italic());
                    }

                    run.Append(runProperties);
                }

                run.Append(new Text { Text = text, Space = SpaceProcessingModeValues.Preserve });
                paragraph.Append(run);
            }
        }

        private static void AppendPlainText(Paragraph paragraph, string text)
        {
            string cleaned = CleanRunText(text);
            if (cleaned.Length == 0)
            {
                return;
            }

            var run = new Run();
            run.Append(new Text { Text = cleaned, Space = SpaceProcessingModeValues.Preserve });
            paragraph.Append(run);
        }

        private static SectionProperties CreateSectionProperties()
        {
            var sectionProperties = new SectionProperties();
            sectionProperties.Append(new PageSize
            {
                Width = (uint)WordLimits.PageWidthTwips,
                Height = (uint)WordLimits.PageHeightTwips,
                Orient = PageOrientationValues.Portrait
            });
            sectionProperties.Append(new PageMargin
            {
                Top = WordLimits.PageMarginTwips,
                Right = (uint)WordLimits.PageMarginTwips,
                Bottom = WordLimits.PageMarginTwips,
                Left = (uint)WordLimits.PageMarginTwips,
                Header = 720U,
                Footer = 720U,
                Gutter = 0U
            });
            return sectionProperties;
        }

        private static void SetCreatedCoreProperties(WordprocessingDocument package, string title, DateTime utcNow)
        {
            if (!string.IsNullOrWhiteSpace(title))
            {
                package.PackageProperties.Title = CleanRunText(title).Trim();
            }

            package.PackageProperties.Creator = "RackAgent";
            package.PackageProperties.LastModifiedBy = "RackAgent";
            package.PackageProperties.Created = utcNow;
            package.PackageProperties.Modified = utcNow;
            package.PackageProperties.Keywords = WordLimits.DocumentMarker;
            package.PackageProperties.Revision = "1";
        }

        private static uint NextDocPrId(MainDocumentPart mainPart)
        {
            uint next = 1;
            if (mainPart.Document == null)
            {
                return next;
            }

            foreach (DW.DocProperties properties in mainPart.Document.Descendants<DW.DocProperties>())
            {
                if (properties.Id != null && properties.Id.HasValue && properties.Id.Value >= next)
                {
                    if (properties.Id.Value == uint.MaxValue)
                    {
                        return uint.MaxValue;
                    }

                    next = properties.Id.Value + 1;
                }
            }

            return next;
        }

        private static int NextAbstractNumId(Numbering numbering)
        {
            int max = 0;
            bool any = false;
            foreach (AbstractNum abstractNum in numbering.Elements<AbstractNum>())
            {
                if (abstractNum.AbstractNumberId != null && abstractNum.AbstractNumberId.HasValue)
                {
                    any = true;
                    if (abstractNum.AbstractNumberId.Value > max)
                    {
                        max = abstractNum.AbstractNumberId.Value;
                    }
                }
            }

            return any ? max + 1 : 0;
        }

        private static int NextNumId(Numbering numbering)
        {
            int max = 0;
            bool any = false;
            foreach (NumberingInstance num in numbering.Elements<NumberingInstance>())
            {
                if (num.NumberID != null && num.NumberID.HasValue)
                {
                    any = true;
                    if (num.NumberID.Value > max)
                    {
                        max = num.NumberID.Value;
                    }
                }
            }

            if (!any)
            {
                return 1;
            }

            return Math.Max(1, max + 1);
        }

        private static string CleanRunText(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }

            var sb = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\r')
                {
                    continue;
                }

                if (c == '\n')
                {
                    sb.Append(' ');
                    continue;
                }

                if (char.IsHighSurrogate(c))
                {
                    if (i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                    {
                        sb.Append(c);
                        sb.Append(text[i + 1]);
                        i++;
                    }

                    continue;
                }

                if (char.IsLowSurrogate(c))
                {
                    continue;
                }

                if (c == '\t' || (c >= 0x20 && c != 0xFFFE && c != 0xFFFF))
                {
                    sb.Append(c);
                }
            }

            return sb.ToString();
        }

        private sealed class WriteContext
        {
            private readonly Numbering _numbering;
            private int _nextAbstractNumId;
            private int _nextNumId;
            private bool _bulletAbstractCreated;
            private bool _decimalAbstractCreated;
            private int _bulletAbstractId;
            private int _decimalAbstractId;
            private int _bulletNumId;

            public WriteContext(
                WordWorkspace workspace,
                MainDocumentPart mainPart,
                NumberingDefinitionsPart numberingPart,
                int nextAbstractNumId,
                int nextNumId,
                uint nextDocPrId,
                int existingImageCount,
                bool allowExternalFileAccess)
            {
                Workspace = workspace;
                MainPart = mainPart;
                _numbering = numberingPart.Numbering;
                _nextAbstractNumId = nextAbstractNumId;
                _nextNumId = nextNumId;
                NextDocPrId = nextDocPrId;
                ExistingImageCount = existingImageCount;
                AllowExternalFileAccess = allowExternalFileAccess;
            }

            public WordWorkspace Workspace { get; private set; }
            public MainDocumentPart MainPart { get; private set; }
            public uint NextDocPrId { get; set; }
            public int ExistingImageCount { get; private set; }
            public int NewImageCount { get; set; }
            public bool AllowExternalFileAccess { get; private set; }

            public int GetListNumId(bool ordered)
            {
                if (!ordered)
                {
                    if (!_bulletAbstractCreated)
                    {
                        _bulletAbstractId = _nextAbstractNumId++;
                        AddAbstractNum(WordStyles.CreateBulletAbstractNum(_bulletAbstractId));
                        _bulletNumId = _nextNumId++;
                        AddNum(WordStyles.CreateNum(_bulletNumId, _bulletAbstractId));
                        _bulletAbstractCreated = true;
                    }

                    return _bulletNumId;
                }

                if (!_decimalAbstractCreated)
                {
                    _decimalAbstractId = _nextAbstractNumId++;
                    AddAbstractNum(WordStyles.CreateDecimalAbstractNum(_decimalAbstractId));
                    _decimalAbstractCreated = true;
                }

                int numId = _nextNumId++;
                AddNum(WordStyles.CreateNum(numId, _decimalAbstractId));
                return numId;
            }

            private void AddAbstractNum(AbstractNum abstractNum)
            {
                NumberingInstance firstNum = _numbering.Elements<NumberingInstance>().FirstOrDefault();
                if (firstNum != null)
                {
                    firstNum.InsertBeforeSelf(abstractNum);
                }
                else
                {
                    _numbering.Append(abstractNum);
                }
            }

            private void AddNum(NumberingInstance num)
            {
                _numbering.Append(num);
            }
        }
    }
}
