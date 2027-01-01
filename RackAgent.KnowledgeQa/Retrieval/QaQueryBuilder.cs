namespace RackAgent.KnowledgeQa.Retrieval;

public static class QaQueryBuilder
{
    public static string Build(string currentInput, IReadOnlyList<string> recentInputs, int recentTurns)
    {
        var current = currentInput?.Trim() ?? string.Empty;
        if (recentTurns <= 0 || recentInputs.Count == 0)
        {
            return current;
        }

        var take = Math.Min(recentTurns, recentInputs.Count);
        var recent = recentInputs
            .Skip(recentInputs.Count - take)
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .Select(text => text.Trim())
            .ToList();
        if (recent.Count == 0)
        {
            return current;
        }

        var lines = new List<string> { "最近相关追问（仅供检索指代，不是新证据）：" };
        for (var i = 0; i < recent.Count; i++)
        {
            lines.Add($"{i + 1}. {recent[i]}");
        }

        lines.Add("当前问题：" + current);
        return string.Join('\n', lines);
    }
}
