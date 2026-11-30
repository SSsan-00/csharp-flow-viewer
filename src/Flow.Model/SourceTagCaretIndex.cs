namespace Flow.Model;

public sealed class SourceTagCaretIndex
{
    private readonly TagSide[] sides;

    public SourceTagCaretIndex(IReadOnlyList<SourceTagPair> pairs)
    {
        sides = new TagSide[pairs.Count * 2];
        for (var i = 0; i < pairs.Count; i++)
        {
            var pair = pairs[i];
            sides[i * 2] = new(pair.Open, pair.OpenEnd, pair.OpenName, pair.CloseName, pair.NameLength);
            sides[i * 2 + 1] = new(pair.Close, pair.CloseEnd, pair.CloseName, pair.OpenName, pair.NameLength);
        }
        Array.Sort(sides, static (left, right) => left.Start.CompareTo(right.Start));
    }

    public (int Name, int OtherName, int Length)? AtCaret(int caret)
    {
        var low = 0;
        var high = sides.Length - 1;
        while (low <= high)
        {
            var middle = low + (high - low) / 2;
            if (sides[middle].Start <= caret) low = middle + 1;
            else high = middle - 1;
        }
        if (high < 0) return null;
        var side = sides[high];
        // Restrict matching to the name and delimiters; attribute values may contain Razor or JavaScript.
        return caret < side.End && (caret <= side.Name + side.Length || caret == side.End - 1)
            ? (side.Name, side.OtherName, side.Length) : null;
    }

    private readonly record struct TagSide(int Start, int End, int Name, int OtherName, int Length);
}
