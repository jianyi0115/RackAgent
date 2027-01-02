using RackAgent.KnowledgeQa;
using RackAgent.Models;

namespace RackAgent.Services;

public sealed class EvidenceLedger
{
    private const int MaxLedgerSources = 8;
    private readonly List<QaSource> _entries = new();
    private readonly Dictionary<string, int> _rankByKey = new(StringComparer.Ordinal);
    private int _totalChars;

    public IReadOnlyList<QaSource> Sources => _entries;

    public IReadOnlyList<(QaSource Source, bool IsNew)> Add(IEnumerable<QaSource> sources)
    {
        var results = new List<(QaSource Source, bool IsNew)>();
        foreach (var source in sources)
        {
            if (string.IsNullOrWhiteSpace(source.Text))
            {
                continue;
            }

            var key = source.DocId + "\u001f" + source.NodeId;
            if (_rankByKey.TryGetValue(key, out var existingRank))
            {
                var existing = _entries.First(item => item.Rank == existingRank);
                results.Add((existing, false));
                continue;
            }

            if (_entries.Count >= MaxLedgerSources ||
                source.Text.Length > KnowledgeQaConstants.MaxEvidenceChars ||
                (_entries.Count > 0 && _totalChars + source.Text.Length > KnowledgeQaConstants.MaxEvidenceChars))
            {
                continue;
            }

            var ranked = source with { Rank = _entries.Count + 1 };
            _entries.Add(ranked);
            _rankByKey[key] = ranked.Rank;
            _totalChars += ranked.Text.Length;
            results.Add((ranked, true));
        }

        return results;
    }
}
