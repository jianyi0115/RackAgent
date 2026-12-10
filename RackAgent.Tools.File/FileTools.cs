using System.ComponentModel;
using System.IO;
using RackAgent.Abstractions;
using Microsoft.Extensions.AI;

namespace RackAgent.Tools;

public sealed class FileTools : IToolProvider
{
    const int MaxEntries = 200;
    const int MaxTextLength = 20000;

    readonly string _root;

    public FileTools()
    {
        _root = Path.GetFullPath(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "RackAgentWorkspace"));

        try
        {
            Directory.CreateDirectory(_root);
        }
        catch
        {
        }
    }

    public IEnumerable<AIFunction> CreateTools()
    {
        yield return AIFunctionFactory.Create(GetWorkspacePath, "get_workspace_path");
        yield return AIFunctionFactory.Create(ListFiles, "list_files");
        yield return AIFunctionFactory.Create(ReadTextFile, "read_text_file");
    }

    [Description("获取工作区根目录的完整路径")]
    string GetWorkspacePath() => _root;

    [Description("递归列出工作区中的文件，最多返回 200 个相对路径")]
    string ListFiles()
    {
        try
        {
            var files = Directory
                .EnumerateFiles(_root, "*", SearchOption.AllDirectories)
                .Take(MaxEntries)
                .Select(path => Path.GetRelativePath(_root, path))
                .ToList();

            if (files.Count == 0)
            {
                return "工作区为空";
            }

            return string.Join(Environment.NewLine, files);
        }
        catch (Exception ex)
        {
            return $"无法列出文件：{ex.Message}";
        }
    }

    [Description("读取工作区内的文本文件")]
    string ReadTextFile([Description("相对工作区的文件路径")] string relativePath)
    {
        var fullPath = Path.GetFullPath(Path.Combine(_root, relativePath));
        var rootWithSeparator = _root.EndsWith(Path.DirectorySeparatorChar)
            ? _root
            : _root + Path.DirectorySeparatorChar;

        if (!fullPath.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException("不允许访问工作区之外的文件。");
        }

        if (!File.Exists(fullPath))
        {
            return $"文件不存在：{relativePath}";
        }

        try
        {
            var text = File.ReadAllText(fullPath);
            if (text.Length > MaxTextLength)
            {
                text = text[..MaxTextLength] + "...(已截断)";
            }

            return text;
        }
        catch (Exception ex)
        {
            return $"无法读取文件：{ex.Message}";
        }
    }
}
