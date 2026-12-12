namespace Flow.Analysis;

/// <summary>The frozen source and name-resolution evidence for this loaded file generation.</summary>
public sealed record AnalyzedAnnotationInput(string File, string InputHash, string? Dependencies, bool Complete, bool Standalone)
{
    public string? EquivalentDependencies { get; init; }

    internal AnalyzedAnnotationInput ForScript(JavaScriptSourceFile script) =>
        this with { File = script.FilePath, InputHash = AnnotationInputEvidence.TextHash(script.Text) };
}
