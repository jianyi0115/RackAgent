using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Text;
using Microsoft.Extensions.AI;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using RackAgent.Abstractions;
using RackAgent.Markdown;
using RackAgent.Tools.Pdf;
using Localization = RackAgent.Tools.Pdf.Localization;

namespace RackAgent.Tools
{
    /// <summary>PDF 文档工具集（一个程序集 = 一个工具集）。</summary>
    public sealed class PdfTools : IToolProvider
    {
        private const string WorkspacePathDescription =
            "返回 PDF 工作区根目录的绝对路径。create/append 的 path 可以是相对该目录的路径，也可以是该目录内的绝对路径。";

        private const string MarkdownHelp =
            "markdown 只支持以下子集：" +
            "1) 标题：# 到 ###### 加空格加文本（层级 1-6）；" +
            "2) 段落：空行分隔，段内单个换行会变成段落内换行；" +
            "3) 行内强调：**粗体**、*斜体*、***粗斜体***，反斜杠转义（如 \\*）按字面输出；" +
            "4) 列表：仅单级，连续同类项组成一个列表；无序用 - 、* 或 + 加空格，有序用 1. 加空格（每个有序列表独立从 1 开始编号）；不支持嵌套列表；" +
            "5) 表格：GFM 管道表格，第一行为表头，第二行为分隔行（如 | --- | --- |），数据行列数必须与表头一致，支持 \\| 转义；" +
            "6) 图片：独占一行的 ![题注](图片路径)，只支持 PNG/JPEG，图片必须位于 PDF 工作区、运维配置的只读图片源根或知识库图片目录内；知识库证据中的 ![描述](knowledgeqa-image://<图片ID>) 也可直接使用；" +
            "7) 不支持围栏代码块、引用块、水平分隔线、HTML、行内链接、行内图片和行内代码，这些会按普通文本/段落输出并返回警告。";

        private const string CreateDescription =
            "在工作区内创建 .pdf PDF 文档（FreePDF/MigraDoc 渲染）。path 是相对 PDF 工作区的路径或工作区内的绝对路径，扩展名必须为 .pdf（不接受 .md 边车文件）；" +
            "目标已存在且 overwrite=false 时失败，overwrite=true 时原子覆盖。title（可选）只写入 PDF 文档属性，不自动插入正文标题。" +
            "创建时会在同目录保存边车 Markdown 源文件，供 append_pdf_document 后续追加使用。" +
            MarkdownHelp +
            " 长文档建议先用本工具生成起始部分，再用 append_pdf_document 分块追加（注意单次输出 token 和工具轮次上限）。" +
            "图片路径为相对 PDF 工作区的路径、工作区内绝对路径、位于 WORKFLOW_PDF_IMAGE_ROOTS 配置的只读图片源根内的绝对路径，或知识库图片引用 knowledgeqa-image://<图片ID>；仅支持 PNG/JPEG。" +
            "文件访问默认限制在 PDF 工作区；若本次 AI 活动勾选了“允许访问外部文件”，也可使用工作区外的本地 .pdf 路径和图片路径（仍拒绝 UNC/设备路径、非法字符和错误的扩展名）。" +
            "成功时返回实际绝对路径、页数、各块统计、文件大小和警告；错误以普通文本返回，可按提示修正后重试。";

        private const string AppendDescription =
            "在由本工具集创建的现有 .pdf 文档末尾追加内容：校验边车 Markdown 源与文档信息中的源哈希，然后把旧源与追加内容合并后全量重新渲染整个 PDF 并原子替换 PDF 与边车。path 规则同 create_pdf_document。" +
            "目标不存在、损坏、不是由 PDF 工具创建的文档、边车丢失或源哈希不一致时失败且不修改原文件；追加是原子的，失败不会留下半截文档。" +
            "追加的 Markdown 单独视为文末新块，有序列表从追加块自身重新从 1 编号；每次追加都会重新渲染整篇文档，成本随文档增长，建议分块控制在 5 次以内。" +
            MarkdownHelp +
            " 图片路径规则同 create_pdf_document；外部文件访问跟随活动的“允许访问外部文件”开关。" +
            "成功时返回整篇文档的页数、各块统计、文件大小和警告。";

        private readonly PdfWorkspace _workspace;
        private readonly Func<DateTime> _utcNow;

        public PdfTools()
            : this(PdfWorkspace.CreateDefault())
        {
        }

        public PdfTools(PdfWorkspace workspace)
            : this(workspace, null)
        {
        }

        internal PdfTools(PdfWorkspace workspace, Func<DateTime> utcNow)
        {
            if (workspace == null)
            {
                throw new ArgumentNullException("workspace");
            }

            _workspace = workspace;
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        public IEnumerable<AIFunction> CreateTools()
        {
            yield return AIFunctionFactory.Create(
                (Func<string>)GetPdfWorkspacePath, "get_pdf_workspace_path", WorkspacePathDescription);
            yield return AIFunctionFactory.Create(
                (Func<string, string, string, bool, string>)CreatePdfDocument, "create_pdf_document", CreateDescription);
            yield return AIFunctionFactory.Create(
                (Func<string, string, string>)AppendPdfDocument, "append_pdf_document", AppendDescription);
        }

        [Description(WorkspacePathDescription)]
        private string GetPdfWorkspacePath()
        {
            try
            {
                _workspace.EnsureRoot();
                return _workspace.RootPath;
            }
            catch (Exception ex)
            {
                return FormatError(Localization.Get("Msg.Tools.Pdf.Action.GetWorkspace"), ex);
            }
        }

        [Description(CreateDescription)]
        private string CreatePdfDocument(
            [Description("相对 PDF 工作区的路径或工作区内的绝对路径，扩展名必须为 .pdf")] string path,
            [Description("文档内容，使用工具描述中列出的 Markdown 子集")] string markdown,
            [Description("文档标题，仅写入 PDF 文档属性；可选")] string title = null,
            [Description("目标已存在时是否覆盖，默认 false")] bool overwrite = false)
        {
            string tempPdfPath = null;
            string tempSidecarPath = null;
            try
            {
                ValidateMarkdownInput(markdown);
                bool allowExternalFileAccess = ToolInvocationContext.AllowExternalFileAccess;
                string fullPath = _workspace.ResolveDocumentPath(path, allowExternalFileAccess);
                if (!overwrite && File.Exists(fullPath))
                {
                    throw new PdfDocumentException(
                        Localization.Format("Msg.Tools.Pdf.Error.TargetExists", _workspace.ToDisplayPath(fullPath)));
                }

                MarkdownParseResult parsed = MarkdownParser.Parse(markdown);
                if (parsed.Blocks.Count == 0)
                {
                    throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.EmptyContent"));
                }

                string sidecarPath = PdfWorkspace.GetSidecarPath(fullPath);
                tempPdfPath = _workspace.CreateTempFileFor(fullPath, allowExternalFileAccess);
                tempSidecarPath = _workspace.CreateTempFileFor(sidecarPath, allowExternalFileAccess);

                string sourceHash = PdfWorkspace.ComputeSourceHash(markdown);
                PdfRenderResult rendered = PdfDocumentWriter.Render(
                    tempPdfPath, parsed.Blocks, title, sourceHash, _utcNow(), _workspace, allowExternalFileAccess);
                _workspace.EnsureDocumentSize(tempPdfPath);

                PdfWorkspace.WriteSourceFile(tempSidecarPath, markdown);
                _workspace.EnsureSidecarSize(tempSidecarPath);

                _workspace.CommitDocumentFiles(tempPdfPath, tempSidecarPath, fullPath, overwrite);
                tempPdfPath = null;
                tempSidecarPath = null;

                long size = new FileInfo(fullPath).Length;
                return FormatSuccess("Msg.Tools.Pdf.SuccessCreate", "Msg.Tools.Pdf.SuccessStats",
                    fullPath, parsed, rendered, size);
            }
            catch (Exception ex)
            {
                return FormatError(Localization.Get("Msg.Tools.Pdf.Action.CreateDocument"), ex);
            }
            finally
            {
                PdfWorkspace.TryDelete(tempPdfPath);
                PdfWorkspace.TryDelete(tempSidecarPath);
            }
        }

        [Description(AppendDescription)]
        private string AppendPdfDocument(
            [Description("相对 PDF 工作区的路径或工作区内的绝对路径，扩展名必须为 .pdf")] string path,
            [Description("要追加的文档内容，使用工具描述中列出的 Markdown 子集")] string markdown)
        {
            string tempPdfPath = null;
            string tempSidecarPath = null;
            try
            {
                ValidateMarkdownInput(markdown);
                bool allowExternalFileAccess = ToolInvocationContext.AllowExternalFileAccess;
                string fullPath = _workspace.ResolveDocumentPath(path, allowExternalFileAccess);
                if (!File.Exists(fullPath))
                {
                    throw new PdfDocumentException(
                        Localization.Format("Msg.Tools.Pdf.Error.DocumentMissingCreate", _workspace.ToDisplayPath(fullPath)));
                }

                if (new FileInfo(fullPath).Length > PdfLimits.MaxPdfBytes)
                {
                    throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.AppendTooLarge"));
                }

                string sidecarPath = PdfWorkspace.GetSidecarPath(fullPath);
                string keywords;
                string existingTitle;
                try
                {
                    using (PdfDocument document = PdfReader.Open(fullPath, PdfDocumentOpenMode.Import))
                    {
                        keywords = document.Info.Keywords;
                        existingTitle = document.Info.Title;
                    }
                }
                catch (IOException)
                {
                    throw;
                }
                catch (UnauthorizedAccessException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.PdfCorrupt"), ex);
                }

                if (!PdfLimits.HasDocumentMarker(keywords))
                {
                    throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.OnlyCreatedByPdf"));
                }

                if (!File.Exists(sidecarPath))
                {
                    throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.SidecarMissing"));
                }

                if (new FileInfo(sidecarPath).Length > PdfLimits.MaxSidecarBytes)
                {
                    throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.SidecarTooLarge"));
                }

                string storedHash;
                if (!PdfLimits.TryGetSourceHash(keywords, out storedHash))
                {
                    throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.SourceMismatch"));
                }

                byte[] sidecarBytes = PdfWorkspace.ReadSourceBytes(sidecarPath);
                string actualHash = PdfWorkspace.ComputeSourceHash(sidecarBytes);
                if (!string.Equals(actualHash, storedHash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.SourceMismatch"));
                }

                string oldSource = PdfWorkspace.DecodeSource(sidecarBytes);
                string combinedSource = oldSource + "\n\n" + markdown;
                _workspace.EnsureSourceLength(combinedSource);

                MarkdownParseResult parsed = MarkdownParser.Parse(combinedSource);
                if (parsed.Blocks.Count == 0)
                {
                    throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.EmptyContent"));
                }

                tempPdfPath = _workspace.CreateTempFileFor(fullPath, allowExternalFileAccess);
                tempSidecarPath = _workspace.CreateTempFileFor(sidecarPath, allowExternalFileAccess);

                string newHash = PdfWorkspace.ComputeSourceHash(combinedSource);
                PdfRenderResult rendered = PdfDocumentWriter.Render(
                    tempPdfPath, parsed.Blocks, existingTitle, newHash, _utcNow(), _workspace, allowExternalFileAccess);
                _workspace.EnsureDocumentSize(tempPdfPath);

                PdfWorkspace.WriteSourceFile(tempSidecarPath, combinedSource);
                _workspace.EnsureSidecarSize(tempSidecarPath);

                _workspace.CommitDocumentFiles(tempPdfPath, tempSidecarPath, fullPath, true);
                tempPdfPath = null;
                tempSidecarPath = null;

                long size = new FileInfo(fullPath).Length;
                return FormatSuccess("Msg.Tools.Pdf.SuccessAppend", "Msg.Tools.Pdf.SuccessStatsAppend",
                    fullPath, parsed, rendered, size);
            }
            catch (Exception ex)
            {
                return FormatError(Localization.Get("Msg.Tools.Pdf.Action.AppendDocument"), ex);
            }
            finally
            {
                PdfWorkspace.TryDelete(tempPdfPath);
                PdfWorkspace.TryDelete(tempSidecarPath);
            }
        }

        private static void ValidateMarkdownInput(string markdown)
        {
            if (markdown == null || markdown.Trim().Length == 0)
            {
                throw new PdfDocumentException(Localization.Get("Msg.Tools.Pdf.Error.EmptyContent"));
            }

            if (markdown.Length > MarkdownLimits.MaxMarkdownChars)
            {
                throw new PdfDocumentException(
                    Localization.Format("Msg.Tools.Pdf.Error.MarkdownTooLong", MarkdownLimits.MaxMarkdownChars));
            }
        }

        private static string FormatSuccess(
            string successKey,
            string statsKey,
            string fullPath,
            MarkdownParseResult parsed,
            PdfRenderResult rendered,
            long sizeBytes)
        {
            int headings = 0;
            int paragraphs = 0;
            int listItems = 0;
            int tables = 0;
            int images = 0;
            foreach (DocumentBlock block in parsed.Blocks)
            {
                if (block is HeadingBlock)
                {
                    headings++;
                }
                else if (block is ParagraphBlock)
                {
                    paragraphs++;
                }
                else if (block is ListBlock)
                {
                    listItems += ((ListBlock)block).Items.Count;
                }
                else if (block is TableBlock)
                {
                    tables++;
                }
                else if (block is ImageBlock)
                {
                    images++;
                }
            }

            var warnings = new List<string>();
            warnings.AddRange(parsed.Warnings);
            if (rendered != null && rendered.Warnings != null)
            {
                warnings.AddRange(rendered.Warnings);
            }

            long kilobytes = (sizeBytes + 1023) / 1024;
            var builder = new StringBuilder();
            builder.AppendLine(Localization.Get(successKey));
            builder.AppendLine(Localization.Format("Msg.Tools.Pdf.SuccessPath", fullPath));
            builder.AppendLine(Localization.Format(statsKey, headings, paragraphs, listItems, tables, images,
                rendered == null ? 0 : rendered.PageCount, kilobytes));

            if (warnings.Count > 0)
            {
                builder.AppendLine(Localization.Get("Msg.Tools.Pdf.WarningsHeader"));
                int shown = Math.Min(warnings.Count, PdfLimits.MaxWarningsShown);
                for (int i = 0; i < shown; i++)
                {
                    builder.AppendLine("- " + warnings[i]);
                }

                if (warnings.Count > shown)
                {
                    builder.AppendLine(Localization.Format("Msg.Tools.Pdf.WarningsOmitted", warnings.Count - shown));
                }
            }

            return builder.ToString().TrimEnd();
        }

        private static string FormatError(string action, Exception exception)
        {
            if (exception is PdfDocumentException || exception is MarkdownException)
            {
                return Localization.Format("Msg.Tools.Pdf.ErrorPrefix", action, exception.Message);
            }

            if (exception is UnauthorizedAccessException)
            {
                return Localization.Format("Msg.Tools.Pdf.ErrorNoAccessPrefix", action);
            }

            var io = exception as IOException;
            if (io != null)
            {
                int code = io.HResult & 0xFFFF;
                if (code == 0x20 || code == 0x21)
                {
                    return Localization.Format("Msg.Tools.Pdf.ErrorLockedPrefix", action);
                }

                return Localization.Format("Msg.Tools.Pdf.ErrorIoPrefix", action);
            }

            if (exception is ArgumentException || exception is NotSupportedException ||
                exception is PathTooLongException)
            {
                return Localization.Format("Msg.Tools.Pdf.ErrorInvalidArgsPrefix", action);
            }

            return Localization.Format("Msg.Tools.Pdf.ErrorInternalPrefix", action);
        }
    }
}
