using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Text;
using Microsoft.Extensions.AI;
using RackAgent.Abstractions;
using RackAgent.Markdown;
using RackAgent.Tools.Word;
using Localization = RackAgent.Tools.Word.Localization;

namespace RackAgent.Tools
{
    /// <summary>Word 文档工具集（一个程序集 = 一个工具集）。</summary>
    public sealed class WordTools : IToolProvider
    {
        private const string WorkspacePathDescription =
            "返回 Word 工作区根目录的绝对路径。create/append/read 的 path 可以是相对该目录的路径，也可以是该目录内的绝对路径。";

        private const string MarkdownHelp =
            "markdown 只支持以下子集：" +
            "1) 标题：# 到 ###### 加空格加文本（层级 1-6）；" +
            "2) 段落：空行分隔，段内单个换行会变成段落内换行；" +
            "3) 行内强调：**粗体**、*斜体*、***粗斜体***，反斜杠转义（如 \\*）按字面输出；" +
            "4) 列表：仅单级，连续同类项组成一个列表；无序用 - 、* 或 + 加空格，有序用 1. 加空格（每个有序列表独立从 1 开始编号）；不支持嵌套列表；" +
            "5) 表格：GFM 管道表格，第一行为表头，第二行为分隔行（如 | --- | --- |），数据行列数必须与表头一致，支持 \\| 转义；" +
            "6) 图片：独占一行的 ![题注](图片路径)，只支持 PNG/JPEG，图片必须位于 Word 工作区、运维配置的只读图片源根或知识库图片目录内；知识库证据中的 ![描述](knowledgeqa-image://<图片ID>) 也可直接使用；" +
            "7) 不支持围栏代码块、引用块、水平分隔线、HTML、行内链接、行内图片和行内代码，这些会按普通文本/段落输出并返回警告。";

        private const string CreateDescription =
            "创建工作区内的 .docx Word 文档。path 是相对 Word 工作区的路径或工作区内的绝对路径，扩展名必须为 .docx；目标已存在且 overwrite=false 时失败，" +
            "overwrite=true 时原子覆盖。title（可选）只写入文档核心属性，不自动插入正文标题。" +
            MarkdownHelp +
            " 长文档建议先用本工具生成起始部分，再用 append_word_document 分块追加（注意单次输出 token 和工具轮次上限）。" +
            "图片路径为相对 Word 工作区的路径、工作区内绝对路径、位于 WORKFLOW_WORD_IMAGE_ROOTS 配置的只读图片源根内的绝对路径，或知识库图片引用 knowledgeqa-image://<图片ID>；仅支持 PNG/JPEG。" +
            "文件访问默认限制在 Word 工作区；若本次 AI 活动勾选了“允许访问外部文件”，也可使用工作区外的本地 .docx 路径和图片路径（仍拒绝 UNC/设备路径、非法字符和错误的扩展名）。" +
            "成功时返回实际绝对路径、各块统计和警告；错误以普通文本返回，可按提示修正后重试。";

        private const string AppendDescription =
            "在由本工具集创建的现有 .docx 文档末尾追加内容（插入到最后一个节属性之前）。path 规则同 create_word_document。" +
            "目标不存在、损坏或不是由 Word 工具创建的文档时失败且不修改原文件；追加是原子的，失败不会留下半截文档。" +
            "追加的 Markdown 单独解析，有序列表从追加块自身重新从 1 编号。" +
            MarkdownHelp +
            " 图片路径规则同 create_word_document；外部文件访问跟随活动的“允许访问外部文件”开关。" +
            " 建议每次追加控制在模型单次输出预算内，避免工具轮次过多。";

        private const string ReadDescription =
            "读取 .docx 文档并返回近似的 Markdown 文本（标题、段落、列表、表格和图片占位），用于模型自检或读取既有文档。" +
            "path 是相对 Word 工作区的路径或工作区内的绝对路径；若活动的“允许访问外部文件”已勾选，也可使用工作区外的本地 .docx 路径。" +
            "输出最多约 20000 字符，超出会截断并附加 ...(已截断)；损坏、加密或非 .docx 文件返回错误。";

        private readonly WordWorkspace _workspace;

        public WordTools()
            : this(WordWorkspace.CreateDefault())
        {
        }

        public WordTools(WordWorkspace workspace)
        {
            if (workspace == null)
            {
                throw new ArgumentNullException("workspace");
            }

            _workspace = workspace;
        }

        public IEnumerable<AIFunction> CreateTools()
        {
            yield return AIFunctionFactory.Create(
                (Func<string>)GetWordWorkspacePath, "get_word_workspace_path", WorkspacePathDescription);
            yield return AIFunctionFactory.Create(
                (Func<string, string, string, bool, string>)CreateWordDocument, "create_word_document", CreateDescription);
            yield return AIFunctionFactory.Create(
                (Func<string, string, string>)AppendWordDocument, "append_word_document", AppendDescription);
            yield return AIFunctionFactory.Create(
                (Func<string, string>)ReadWordDocument, "read_word_document", ReadDescription);
        }

        [Description(WorkspacePathDescription)]
        private string GetWordWorkspacePath()
        {
            try
            {
                _workspace.EnsureRoot();
                return _workspace.RootPath;
            }
            catch (Exception ex)
            {
                return FormatError(Localization.Get("Msg.Tools.Word.Action.GetWorkspace"), ex);
            }
        }

        [Description(CreateDescription)]
        private string CreateWordDocument(
            [Description("相对 Word 工作区的路径或工作区内的绝对路径，扩展名必须为 .docx")] string path,
            [Description("文档内容，使用工具描述中列出的 Markdown 子集")] string markdown,
            [Description("文档标题，仅写入 Word 文档属性；可选")] string title = null,
            [Description("目标已存在时是否覆盖，默认 false")] bool overwrite = false)
        {
            string tempPath = null;
            try
            {
                if (markdown == null || markdown.Trim().Length == 0)
                {
                    throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.EmptyContent"));
                }

                if (markdown.Length > MarkdownLimits.MaxMarkdownChars)
                {
                    throw new WordDocumentException(
                        Localization.Format("Msg.Tools.Word.Error.MarkdownTooLong", MarkdownLimits.MaxMarkdownChars));
                }

                bool allowExternalFileAccess = ToolInvocationContext.AllowExternalFileAccess;
                string fullPath = _workspace.ResolveDocumentPath(path, allowExternalFileAccess);
                if (!overwrite && File.Exists(fullPath))
                {
                    throw new WordDocumentException(
                        Localization.Format("Msg.Tools.Word.Error.TargetExists", _workspace.ToDisplayPath(fullPath)));
                }

                MarkdownParseResult parsed = MarkdownParser.Parse(markdown);
                if (parsed.Blocks.Count == 0)
                {
                    throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.EmptyContent"));
                }

                tempPath = _workspace.CreateTempFileFor(fullPath, allowExternalFileAccess);
                WordDocumentWriter.CreateNew(tempPath, parsed.Blocks, title, _workspace, DateTime.UtcNow,
                    allowExternalFileAccess);
                _workspace.EnsureDocumentSize(tempPath);
                _workspace.CommitTempFile(tempPath, fullPath, overwrite);
                tempPath = null;

                long size = new FileInfo(fullPath).Length;
                return FormatSuccess("Msg.Tools.Word.Action.Create", "Msg.Tools.Word.SuccessCreate", fullPath, parsed, size);
            }
            catch (Exception ex)
            {
                return FormatError(Localization.Get("Msg.Tools.Word.Action.CreateDocument"), ex);
            }
            finally
            {
                WordWorkspace.TryDelete(tempPath);
            }
        }

        [Description(AppendDescription)]
        private string AppendWordDocument(
            [Description("相对 Word 工作区的路径或工作区内的绝对路径，扩展名必须为 .docx")] string path,
            [Description("要追加的文档内容，使用工具描述中列出的 Markdown 子集")] string markdown)
        {
            string tempPath = null;
            try
            {
                if (markdown == null || markdown.Trim().Length == 0)
                {
                    throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.EmptyContent"));
                }

                if (markdown.Length > MarkdownLimits.MaxMarkdownChars)
                {
                    throw new WordDocumentException(
                        Localization.Format("Msg.Tools.Word.Error.MarkdownTooLong", MarkdownLimits.MaxMarkdownChars));
                }

                bool allowExternalFileAccess = ToolInvocationContext.AllowExternalFileAccess;
                string fullPath = _workspace.ResolveDocumentPath(path, allowExternalFileAccess);
                if (!File.Exists(fullPath))
                {
                    throw new WordDocumentException(
                        Localization.Format("Msg.Tools.Word.Error.DocumentMissingCreate", _workspace.ToDisplayPath(fullPath)));
                }

                if (new FileInfo(fullPath).Length > WordLimits.MaxDocumentBytes)
                {
                    throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.AppendTooLarge"));
                }

                bool ownDocument;
                try
                {
                    ownDocument = WordDocumentWriter.IsOwnDocument(fullPath);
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
                    throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.AppendCorrupt"), ex);
                }

                if (!ownDocument)
                {
                    throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.OnlyCreatedByWord"));
                }

                MarkdownParseResult parsed = MarkdownParser.Parse(markdown);
                if (parsed.Blocks.Count == 0)
                {
                    throw new WordDocumentException(Localization.Get("Msg.Tools.Word.Error.EmptyContent"));
                }

                tempPath = _workspace.CreateTempFileFor(fullPath, allowExternalFileAccess);
                File.Copy(fullPath, tempPath, true);
                WordDocumentWriter.Append(tempPath, parsed.Blocks, _workspace, DateTime.UtcNow,
                    allowExternalFileAccess);
                _workspace.EnsureDocumentSize(tempPath);
                _workspace.CommitTempFile(tempPath, fullPath, true);
                tempPath = null;

                long size = new FileInfo(fullPath).Length;
                return FormatSuccess("Msg.Tools.Word.Action.Append", "Msg.Tools.Word.SuccessAppend", fullPath, parsed, size);
            }
            catch (Exception ex)
            {
                return FormatError(Localization.Get("Msg.Tools.Word.Action.AppendDocument"), ex);
            }
            finally
            {
                WordWorkspace.TryDelete(tempPath);
            }
        }

        [Description(ReadDescription)]
        private string ReadWordDocument(
            [Description("相对 Word 工作区的路径或工作区内的绝对路径，扩展名必须为 .docx")] string path)
        {
            try
            {
                string fullPath = _workspace.ResolveDocumentPath(path, ToolInvocationContext.AllowExternalFileAccess);
                if (!File.Exists(fullPath))
                {
                    throw new WordDocumentException(
                        Localization.Format("Msg.Tools.Word.Error.DocumentMissingPath", _workspace.ToDisplayPath(fullPath)));
                }

                string text = WordDocumentReader.Read(fullPath);
                if (string.IsNullOrEmpty(text))
                {
                    return Localization.Get("Msg.Tools.Word.ReadNoContent");
                }

                return text;
            }
            catch (Exception ex)
            {
                return FormatError(Localization.Get("Msg.Tools.Word.Action.ReadDocument"), ex);
            }
        }

        private static string FormatSuccess(string actionKey, string successKey, string fullPath, MarkdownParseResult parsed, long sizeBytes)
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

            long kilobytes = (sizeBytes + 1023) / 1024;
            var builder = new StringBuilder();
            builder.AppendLine(Localization.Get(successKey));
            builder.AppendLine(Localization.Format("Msg.Tools.Word.SuccessPath", fullPath));
            builder.AppendLine(Localization.Format("Msg.Tools.Word.SuccessStats", headings, paragraphs, listItems, tables, images, kilobytes));

            if (parsed.Warnings.Count > 0)
            {
                builder.AppendLine(Localization.Get("Msg.Tools.Word.WarningsHeader"));
                int shown = Math.Min(parsed.Warnings.Count, WordLimits.MaxWarningsShown);
                for (int i = 0; i < shown; i++)
                {
                    builder.AppendLine("- " + parsed.Warnings[i]);
                }

                if (parsed.Warnings.Count > shown)
                {
                    builder.AppendLine(Localization.Format("Msg.Tools.Word.WarningsOmitted", parsed.Warnings.Count - shown));
                }
            }

            return builder.ToString().TrimEnd();
        }

        private static string FormatError(string action, Exception exception)
        {
            if (exception is WordDocumentException || exception is MarkdownException)
            {
                return Localization.Format("Msg.Tools.Word.ErrorPrefix", action, exception.Message);
            }

            if (exception is UnauthorizedAccessException)
            {
                return Localization.Format("Msg.Tools.Word.ErrorNoAccessPrefix", action);
            }

            var io = exception as IOException;
            if (io != null)
            {
                int code = io.HResult & 0xFFFF;
                if (code == 0x20 || code == 0x21)
                {
                    return Localization.Format("Msg.Tools.Word.ErrorLockedPrefix", action);
                }

                return Localization.Format("Msg.Tools.Word.ErrorIoPrefix", action);
            }

            if (exception is ArgumentException || exception is NotSupportedException ||
                exception is PathTooLongException)
            {
                return Localization.Format("Msg.Tools.Word.ErrorInvalidArgsPrefix", action);
            }

            return Localization.Format("Msg.Tools.Word.ErrorInternalPrefix", action);
        }
    }
}
