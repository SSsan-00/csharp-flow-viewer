namespace Flow.Model;

/// <summary>Explicit HTML tag boundaries in the original source. Ends are exclusive.</summary>
public readonly record struct SourceTagPair(int Open, int OpenEnd, int Close, int CloseEnd, int NameLength)
{
    public int OpenName => Open + 1;
    public int CloseName => Close + 2;
}
