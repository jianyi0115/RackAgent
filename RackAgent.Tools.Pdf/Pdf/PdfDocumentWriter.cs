using System;
using System.Collections.Generic;
using System.Text;
using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using MigraDoc.Rendering;
using RackAgent.Markdown;
using PdfDocument = PdfSharp.Pdf.PdfDocument;
using Localization = RackAgent.Tools.Pdf.Localization;

namespace RackAgent.Tools.Pdf
{
    internal sealed class PdfRenderResult
    {
        public int PageCount { get; set; }
        public List<string> Warnings { get; private set; }

        public PdfRenderResult()
        {
            Warnings = new List<string>();
        }
    }

    /// <summary>块 AST → MigraDoc 文档模型 → FreePDF 渲染 → .pdf；写入文档信息、识别标记与源哈希。</summary>
    internal static class PdfDocumentWriter
    {
        public static PdfRenderResult Render(
            string path,
            IReadOnlyList<DocumentBlock> blocks,
            string title,
            string sourceHash,
            DateTime utcNow,
            PdfWorkspace workspace,
            bool allowExternalFileAccess = false,
            IList<string> bodyFontCandidates = null,
            IList<string> headingFontCandidates = null,
            IEnumerable<string> installedFontFamilies = null)
        {
            if (blocks == null)
            {
                throw new ArgumentNullException("blocks");
            }

            if (workspace == null)
            {
                throw new ArgumentNullException("workspace");
            }

            var result = new PdfRenderResult();
            try
            {
                string requiredText = CollectDocumentText(blocks);
                string bodyFont = PdfStyles.ResolveFontFamily(
                    bodyFontCandidates ?? PdfStyles.BodyFontCandidates, PdfStyles.BodyFontSizePt,
                    requiredText, result.Warnings, installedFontFamilies);
                string headingFont = PdfStyles.ResolveFontFamily(
                    headingFontCandidates ?? PdfStyles.HeadingFontCandidates, 20.0,
                    requiredText, result.Warnings, installedFontFamilies);

                var document = new Document();
                PdfStyles.ConfigureDocument(document, bodyFont, headingFont);
                Section section = document.AddSection();
                section.PageSetup.PageFormat = PageFormat.A4;
                section.PageSetup.Orientation = Orientation.Portrait;
                section.PageSetup.TopMargin = Unit.FromCentimeter(PdfStyles.PageMarginCm);
                section.PageSetup.BottomMargin = Unit.FromCentimeter(PdfStyles.PageMarginCm);
                section.PageSetup.LeftMargin = Unit.FromCentimeter(PdfStyles.PageMarginCm);
                section.PageSetup.RightMargin = Unit.FromCentimeter(PdfStyles.PageMarginCm);

                var context = new RenderContext(workspace, allowExternalFileAccess);
                foreach (DocumentBlock block in blocks)
                {
                    RenderBlock(section, block, context);
                }

                var renderer = new PdfDocumentRenderer();
                renderer.Document = document;
                renderer.RenderDocument();

                PdfDocument pdf = renderer.PdfDocument;
                if (!string.IsNullOrEmpty(title))
                {
                    pdf.Info.Title = title;
                }

                pdf.Info.Author = PdfLimits.Author;
                pdf.Info.Creator = PdfLimits.Author;
                DateTime utc = utcNow.Kind == DateTimeKind.Utc ? utcNow : utcNow.ToUniversalTime();
                var timestamp = new DateTimeOffset(utc);
                pdf.Info.CreationDate = timestamp;
                pdf.Info.ModificationDate = timestamp;
                pdf.Info.Elements.SetString("/Producer", PdfLimits.Producer);
                pdf.Info.Keywords = PdfLimits.BuildKeywords(sourceHash);

                result.PageCount = pdf.PageCount;
                pdf.Save(path);
                return result;
            }
            catch (PdfDocumentException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.RenderFailed"), ex);
            }
        }

        private static string CollectDocumentText(IReadOnlyList<DocumentBlock> blocks)
        {
            var builder = new StringBuilder();
            foreach (DocumentBlock block in blocks)
            {
                AppendBlockText(builder, block);
            }

            return builder.ToString();
        }

        private static void AppendBlockText(StringBuilder builder, DocumentBlock block)
        {
            var heading = block as HeadingBlock;
            if (heading != null)
            {
                AppendInlineText(builder, heading.Inlines);
                return;
            }

            var paragraph = block as ParagraphBlock;
            if (paragraph != null)
            {
                AppendInlineText(builder, paragraph.Inlines);
                return;
            }

            var list = block as ListBlock;
            if (list != null)
            {
                foreach (List<InlineRun> item in list.Items)
                {
                    AppendInlineText(builder, item);
                }

                return;
            }

            var table = block as TableBlock;
            if (table != null)
            {
                foreach (TableRowBlock row in table.Rows)
                {
                    if (row.Cells == null)
                    {
                        continue;
                    }

                    foreach (TableCellBlock cell in row.Cells)
                    {
                        AppendInlineText(builder, cell.Inlines);
                    }
                }

                return;
            }

            var image = block as ImageBlock;
            if (image != null && !string.IsNullOrEmpty(image.Caption))
            {
                builder.Append(image.Caption);
            }
        }

        private static void AppendInlineText(StringBuilder builder, List<InlineRun> inlines)
        {
            if (inlines == null)
            {
                return;
            }

            foreach (InlineRun inline in inlines)
            {
                if (!inline.IsLineBreak && !string.IsNullOrEmpty(inline.Text))
                {
                    builder.Append(inline.Text);
                }
            }
        }

        private sealed class RenderContext
        {
            public PdfWorkspace Workspace { get; private set; }
            public bool AllowExternalFileAccess { get; private set; }
            public int ImageCount { get; set; }

            public RenderContext(PdfWorkspace workspace, bool allowExternalFileAccess)
            {
                Workspace = workspace;
                AllowExternalFileAccess = allowExternalFileAccess;
            }
        }

        private static void RenderBlock(Section section, DocumentBlock block, RenderContext context)
        {
            var heading = block as HeadingBlock;
            if (heading != null)
            {
                Paragraph paragraph = section.AddParagraph();
                paragraph.Style = PdfStyles.HeadingStyleName(heading.Level);
                AppendInlines(paragraph, heading.Inlines, false, PdfTextWrapping.ParagraphTokenLength);
                return;
            }

            var simpleParagraph = block as ParagraphBlock;
            if (simpleParagraph != null)
            {
                Paragraph paragraph = section.AddParagraph();
                paragraph.Style = PdfStyles.NormalStyleName;
                AppendInlines(paragraph, simpleParagraph.Inlines, false, PdfTextWrapping.ParagraphTokenLength);
                return;
            }

            var list = block as ListBlock;
            if (list != null)
            {
                RenderList(section, list);
                return;
            }

            var table = block as TableBlock;
            if (table != null)
            {
                RenderTable(section, table);
                return;
            }

            var image = block as ImageBlock;
            if (image != null)
            {
                RenderImage(section, image, context);
                return;
            }

            throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.RenderFailed"));
        }

        private static void RenderList(Section section, ListBlock block)
        {
            ListType listType = block.Ordered ? ListType.NumberList1 : ListType.BulletList1;
            for (int i = 0; i < block.Items.Count; i++)
            {
                Paragraph paragraph = section.AddParagraph();
                paragraph.Style = PdfStyles.ListParagraphStyleName;
                paragraph.Format.ListInfo = new ListInfo
                {
                    ListType = listType,
                    ContinuePreviousList = i > 0
                };
                AppendInlines(paragraph, block.Items[i], false, PdfTextWrapping.ParagraphTokenLength);
            }
        }

        private static void RenderTable(Section section, TableBlock block)
        {
            int columnCount = 0;
            if (block.Rows.Count > 0)
            {
                columnCount = block.Rows[0].Cells.Count;
            }

            if (columnCount <= 0)
            {
                throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.RenderFailed"));
            }

            Table table = section.AddTable();
            table.Borders.Width = Unit.FromPoint(0.5);
            table.Borders.Color = Colors.Black;
            table.TopPadding = Unit.FromCentimeter(0.08);
            table.BottomPadding = Unit.FromCentimeter(0.08);
            table.LeftPadding = Unit.FromCentimeter(0.12);
            table.RightPadding = Unit.FromCentimeter(0.12);
            double columnWidth = PdfStyles.ContentWidthCm / columnCount;
            for (int i = 0; i < columnCount; i++)
            {
                table.AddColumn(Unit.FromCentimeter(columnWidth));
            }

            for (int rowIndex = 0; rowIndex < block.Rows.Count; rowIndex++)
            {
                TableRowBlock sourceRow = block.Rows[rowIndex];
                bool isHeader = rowIndex == 0;
                Row row = table.AddRow();
                if (isHeader)
                {
                    row.HeadingFormat = true;
                    row.Shading.Color = PdfStyles.ColorFromHex(PdfStyles.TableHeaderShadingHex);
                }

                for (int cellIndex = 0; cellIndex < sourceRow.Cells.Count; cellIndex++)
                {
                    TableCellBlock sourceCell = sourceRow.Cells[cellIndex];
                    Cell cell = row.Cells[cellIndex];
                    Paragraph paragraph = cell.AddParagraph();
                    paragraph.Style = PdfStyles.TableTextStyleName;
                    AppendInlines(paragraph, sourceCell.Inlines, isHeader, PdfTextWrapping.TableCellTokenLength);
                }
            }
        }

        private static void RenderImage(Section section, ImageBlock block, RenderContext context)
        {
            string fullPath = context.Workspace.ResolveImagePath(block.ImagePath, context.AllowExternalFileAccess);
            PdfImageData image = PdfImage.Load(fullPath);
            if (context.ImageCount >= PdfLimits.MaxImagesPerDocument)
            {
                throw new PdfDocumentException(
                    Localization.Format("Msg.Tools.Pdf.Error.TooManyImages", PdfLimits.MaxImagesPerDocument));
            }

            context.ImageCount++;
            Paragraph imageParagraph = section.AddParagraph();
            imageParagraph.Format.Alignment = ParagraphAlignment.Center;
            imageParagraph.Format.SpaceBefore = Unit.FromPoint(4);
            imageParagraph.Format.SpaceAfter = Unit.FromPoint(4);
            var migraImage = imageParagraph.AddImage(fullPath);
            migraImage.Width = Unit.FromCentimeter(image.WidthCm);
            migraImage.LockAspectRatio = true;

            if (!string.IsNullOrEmpty(block.Caption))
            {
                Paragraph caption = section.AddParagraph();
                caption.Style = PdfStyles.CaptionStyleName;
                caption.AddText(PdfTextWrapping.InsertBreakOpportunities(
                    block.Caption, PdfTextWrapping.ParagraphTokenLength));
            }
        }

        private static void AppendInlines(Paragraph paragraph, List<InlineRun> inlines, bool forceBold, int maxTokenLength)
        {
            if (inlines == null)
            {
                return;
            }

            foreach (InlineRun inline in inlines)
            {
                if (inline.IsLineBreak)
                {
                    paragraph.AddLineBreak();
                    continue;
                }

                if (string.IsNullOrEmpty(inline.Text))
                {
                    continue;
                }

                bool bold = forceBold || inline.Bold;
                TextFormat format = TextFormat.NotBold;
                if (bold && inline.Italic)
                {
                    format = TextFormat.Bold | TextFormat.Italic;
                }
                else if (bold)
                {
                    format = TextFormat.Bold;
                }
                else if (inline.Italic)
                {
                    format = TextFormat.Italic;
                }

                paragraph.AddFormattedText(
                    PdfTextWrapping.InsertBreakOpportunities(inline.Text, maxTokenLength), format);
            }
        }
    }
}
