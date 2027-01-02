namespace RackAgent.Abstractions;

/// <summary>
/// 解析工具内容中引用的非文件路径图片（例如知识库的 knowledgeqa-image:// 引用）。
/// 由宿主在 ToolInvocationContext 中提供，工具集本身不依赖知识库实现。
/// </summary>
public interface IToolImageResolver
{
    bool TryResolve(string reference, out string fullPath);
}
