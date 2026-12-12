namespace Flow.Model;

/// <summary>Saved evidence for restoring annotations onto the current projection.
/// Labels is kept empty for compatibility with older v2 readers.</summary>
public sealed record SavedReviewDiagram(long Revision, AnchoredDiagramState Witness, string[] Labels,
    string[] ExplicitMarks, string[] ClearedMarks, string? EquivalentDependencies);
