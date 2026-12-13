namespace Flow.Model;

public sealed record PreviewViewport(double X, double Y, double Scale)
{
    public bool IsValid => double.IsFinite(X) && double.IsFinite(Y) && Scale is >= .000001 and <= 3;
}

public sealed record FileViewState(
    int Version, string? Method, int MethodLine, int SourceLine, int SourceColumn, double SourceScroll)
{
    public FoldViewState? SourceFolds { get; init; }

    public static string Key(params string?[] parts) => AnnotationMatcher.Hash(parts);
}

public sealed record FoldViewState(string ContentHash, int[] Starts);
