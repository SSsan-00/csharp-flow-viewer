using Flow.Model;

namespace Flow.Desktop;

internal readonly record struct SourceGuideRange(SourceBracket Bracket, int OpenLine, int CloseLine, string Indentation, int Depth)
{
    public static IEnumerable<SourceGuideRange> Create(IReadOnlyList<SourceBracket> brackets, int textLength,
        Func<int, int> lineAt, Func<int, string?> leadingIndentationAt)
    {
        var parents = new Stack<int>();
        foreach (var pair in brackets.Where(pair => pair.Open >= 0 && pair.Close > pair.Open && pair.Close < textLength)
                     .DistinctBy(pair => (pair.Open, pair.Close)).OrderBy(pair => pair.Open).ThenByDescending(pair => pair.Close))
        {
            var open = lineAt(pair.Open);
            var close = lineAt(pair.Close);
            if (open + 1 >= close || leadingIndentationAt(pair.Close) is not { } indent)
                continue;
            while (parents.TryPeek(out var end) && end < pair.Close)
                parents.Pop();
            yield return new SourceGuideRange(pair, open, close, indent, parents.Count);
            parents.Push(pair.Close);
        }
    }

    public int IndentationColumn(int tabSize)
    {
        var column = 0;
        foreach (var ch in Indentation)
            column += ch == '\t' ? tabSize - column % tabSize : 1;
        return column;
    }
}
