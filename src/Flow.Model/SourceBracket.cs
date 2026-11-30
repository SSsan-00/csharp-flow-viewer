namespace Flow.Model;

public readonly record struct SourceBracket(int Open, int Close, bool CanFold = false);

public sealed class SourceBracketIndex
{
    private readonly Dictionary<int, (int First, int Last)> endpoints = [];

    public SourceBracketIndex(IEnumerable<SourceBracket> pairs)
    {
        foreach (var pair in pairs)
        {
            Add(pair.Open, pair.Close);
            Add(pair.Close, pair.Open);
        }

        void Add(int offset, int target) => endpoints[offset] = endpoints.TryGetValue(offset, out var prior)
            ? (prior.First, target) : (target, target);
    }

    public (int Offset, int Target)? AtCaret(int caret)
    {
        // Preserve the jump command's tie-break for overlapping parser results.
        if (endpoints.TryGetValue(caret, out var ends)) return (caret, ends.First);
        return caret > 0 && endpoints.TryGetValue(caret - 1, out ends) ? (caret - 1, ends.Last) : null;
    }
}
