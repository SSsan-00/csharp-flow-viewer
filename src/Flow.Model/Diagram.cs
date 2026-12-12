namespace Flow.Model;

// FilePath is optional so existing single-file C# diagrams and saved annotations remain compatible.
// Razor entries carry their original document, rather than an offset into generated C# or JavaScript.
public sealed record SourceRange(int Offset, int Length, int Line, string? FilePath = null);

public enum NodeKind { Start, End, Call, Condition, Transfer, Exception, Junction }

public sealed record ImplementationCandidate(string Label, SourceRange Declaration, int TargetMethod, string? TargetFilePath = null);

public sealed record FlowTarget(string Label, int Method, string FilePath);
public sealed record GeneratedSource(int ControlOffset, int FragmentOffset, int FragmentLength);

public sealed record FlowNode(string Id, NodeKind Kind, string Label, SourceRange? Source,
    int? TargetMethod = null, bool IsReachable = true, bool IsCaseTest = false,
    string? TargetFilePath = null, bool RequiresRuntimeDispatch = false, SourceRange? TargetDeclaration = null,
    IReadOnlyList<ImplementationCandidate>? ImplementationCandidates = null,
    IReadOnlyList<FlowTarget>? CallTargets = null, bool IsDefinitionCandidate = false,
    bool IsIndependentEntry = false)
{
    public string? SyntaxRole { get; init; }
    public GeneratedSource? GeneratedFrom { get; init; }
    // Recomputed from parsed literal Razor output, never deserialized as proof.
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsSourceAnchoredClientProjection { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsAuthoredOpaqueSourceBlock { get; init; }
}

public sealed record FlowEdge(string From, string To, string? Label = null, bool IsReachable = true);

// Published diagrams are snapshots; use a new diagram when nodes or edges change.
public sealed record FlowDiagram(IReadOnlyList<FlowNode> Nodes, IReadOnlyList<FlowEdge> Edges,
    IReadOnlyList<string> Notices, bool IsPartial = false)
{
    // Recovery inside a generated child can leave the surrounding diagram usable for navigation.
    public bool IncompleteAnnotationEvidence { get; init; }
    // A reproducible source projection, not a claim about the emitted JavaScript.
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsExactRazorRawValueCandidate { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasOpaqueRazorScriptOutput { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasSourceAnchoredClientProjection { get; init; }
}
