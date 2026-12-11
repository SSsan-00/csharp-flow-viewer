namespace Flow.Model;

/// <summary>A local receipt for specific roots explicitly edited against an exact Razor diagram.</summary>
public sealed record RazorEditEvidence(int Version, long SavedRevision, string Reason, string Analyzer,
    string Digest, string[] Marked, string[] Gray)
{
    private const int CurrentVersion = 1;
    public const string AuthoredOutputReason = "razor-authored-opaque-output-mark-v1";
    public const string AuthoredOutputRole = "razor-authored-opaque-output";

    public static RazorEditEvidence? Capture(string recordId, AnchoredDiagramState saved, long nextRevision,
        string reason, string analyzer, IEnumerable<string> marked, IEnumerable<string> gray)
    {
        var proof = new RazorEditEvidence(CurrentVersion, nextRevision, reason, analyzer, "",
            marked.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            gray.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
        return proof.HasRootsIn(saved) ? proof with { Digest = proof.Hash(recordId, saved) } : null;
    }

    public bool Verifies(string recordId, AnchoredDiagramState saved, long revision, string reason, string analyzer) =>
        Version == CurrentVersion && SavedRevision > 0 && SavedRevision <= revision
        && Reason == reason && Analyzer == analyzer && HasRootsIn(saved)
        && Digest == Hash(recordId, saved);

    private bool HasRootsIn(AnchoredDiagramState saved) =>
        Marked is not null && Gray is not null && Marked.Length + Gray.Length > 0
        && saved.Marked is not null && saved.GrayRoots is not null
        && (Reason != AuthoredOutputReason || Gray.Length == 0)
        && Marked.All(id => !string.IsNullOrEmpty(id)) && Gray.All(id => !string.IsNullOrEmpty(id))
        && Marked.Distinct(StringComparer.Ordinal).Count() == Marked.Length
        && Gray.Distinct(StringComparer.Ordinal).Count() == Gray.Length
        && !Marked.Intersect(Gray, StringComparer.Ordinal).Any()
        && Marked.Except(saved.Marked, StringComparer.Ordinal).Any() == false
        && Gray.Except(saved.GrayRoots, StringComparer.Ordinal).Any() == false;

    private string Hash(string recordId, AnchoredDiagramState saved) => AnnotationMatcher.Hash(new
    {
        Contract = "local-razor-edit/v1", Version, SavedRevision, Reason, Analyzer, Record = recordId,
        saved.Scope, saved.Owner, saved.AnchorVersion, saved.Fingerprint, saved.Projection, saved.LayoutHash,
        saved.Partial, saved.Vertices, saved.Edges, Marked, Gray
    });
}
