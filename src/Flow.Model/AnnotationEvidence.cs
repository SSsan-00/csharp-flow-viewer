using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Flow.Model;

public sealed record AnnotationScope(string Project, string File, string Language, string Configuration,
    string? TargetFramework, string Tracking, string Dependencies, string InputHash, bool Complete);
public sealed record AnnotationOwner(string Signature, int Offset, int Length, string Origin);
public sealed record NodeAnchor(string File, int Offset, int Length, NodeKind Kind, string SliceHash,
    string BindingHash, bool CaseTest, bool IndependentEntry)
{
    public string? SyntaxRole { get; init; }
    public GeneratedSource? GeneratedFrom { get; init; }
}

// One control graph per saved owner. There are no rendered labels, Mermaid, source text or per-root color sets.
public sealed record AnnotationVertex(string Id, NodeKind Kind, bool Reachable, bool CaseTest, bool IndependentEntry,
    NodeAnchor? Anchor, bool OmissibleTransfer)
{
    public bool DefinitionCandidate { get; init; }
}
public sealed record AnchoredDiagramState(int AnchorVersion, string Fingerprint, AnnotationScope Scope,
    AnnotationOwner Owner, string Projection, string LayoutHash, bool Partial, AnnotationVertex[] Vertices,
    FlowEdge[] Edges, string[] Marked, string[] GrayRoots, string? Selected, PreviewViewport? Viewport);

public enum AnnotationRootKind { Mark, Gray, Selection }
public enum AnnotationDisposition { Applied, Hidden, Ambiguous, InputMismatch, Incompatible, Insufficient, Invalid, ExpandedRange, Conflict }
public sealed record AnnotationDecision(string OldId, AnnotationRootKind Kind, AnnotationDisposition Disposition, string? NewId);
public sealed record AnnotationMatch(NodeAnnotations Roots, string? Selected, PreviewViewport? Viewport, AnnotationDecision[] Decisions);

public sealed class PreparedAnnotationDiagram
{
    internal PreparedAnnotationDiagram(AnchoredDiagramState state, FlowDiagram graph, string text)
    {
        State = state;
        Graph = graph;
        Text = text;
        Index = new AnnotationVertexIndex(state.Vertices);
    }

    internal AnchoredDiagramState State { get; }
    internal FlowDiagram Graph { get; }
    internal string Text { get; }
    internal int TextLength => Text.Length;
    internal AnnotationVertexIndex Index { get; }
    public AnnotationScope Scope => State.Scope;
    public AnnotationOwner Owner => State.Owner;
    public string LayoutHash => State.LayoutHash;

    public NodeAnchor? AnchorFor(string id) =>
        Index.ById.TryGetValue(id, out var vertex) && Index.Unique(vertex) ? vertex.Anchor : null;

    public string? TargetKey(string id) => AnchorFor(id) is { } anchor
        ? AnnotationMatcher.Hash(new { Contract = "edited-target/1", Scope, Owner, Anchor = anchor }) : null;
}

internal sealed class AnnotationVertexIndex
{
    internal readonly Dictionary<string, AnnotationVertex> ById = new(StringComparer.Ordinal);
    internal readonly Dictionary<NodeAnchor, AnnotationVertex> ByAnchor = new();
    private readonly Dictionary<(int, int, NodeKind), int> sites = new();
    internal bool Valid { get; private set; } = true;

    internal AnnotationVertexIndex(AnnotationVertex[] vertices)
    {
        foreach (var vertex in vertices)
        {
            if (vertex is null || string.IsNullOrEmpty(vertex.Id) || !ById.TryAdd(vertex.Id, vertex))
            {
                Valid = false;
                continue;
            }
            if (vertex.Anchor is not { } anchor) continue;
            var site = (anchor.Offset, anchor.Length, anchor.Kind);
            sites[site] = sites.GetValueOrDefault(site) + 1;
            ByAnchor.TryAdd(anchor, vertex);
        }
    }

    internal bool Unique(AnnotationVertex vertex) => vertex.Reachable && !vertex.DefinitionCandidate && vertex.Anchor is { } anchor
        && sites[(anchor.Offset, anchor.Length, anchor.Kind)] == 1;

    internal bool Ambiguous(NodeAnchor anchor) => sites[(anchor.Offset, anchor.Length, anchor.Kind)] > 1;
}

public static partial class AnnotationMatcher
{
    public const string Projection = "flow/63-v1";
    public const string Pre63Projection = "flow/pre63-77b1f2c";
    public const string Fingerprint = "sha256-utf16le/v1";
    internal static string Hash<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    public static string InputHash(string text) => SliceHash(text.AsSpan());

    // Hash exact UTF-16 code units, including unpaired surrogates. Encoding.Unicode would apply fallback.
    private static string SliceHash(ReadOnlySpan<char> text)
    {
        if (BitConverter.IsLittleEndian)
            return Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(text)));
        var bytes = new byte[checked(text.Length * 2)];
        for (int i = 0; i < text.Length; i++)
        {
            bytes[2 * i] = (byte)text[i];
            bytes[2 * i + 1] = (byte)(text[i] >> 8);
        }
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    public static PreparedAnnotationDiagram Prepare(AnnotationScope scope, AnnotationOwner owner, string projection,
        string layoutHash, string text, FlowDiagram diagram)
    {
        var vertices = diagram.Nodes.Select(Vertex).ToArray();
        return new(new(1, Fingerprint, scope, owner, projection, layoutHash, diagram.IsPartial || diagram.IncompleteAnnotationEvidence,
            vertices, diagram.Edges.ToArray(), [], [], null, null), diagram, text);

        AnnotationVertex Vertex(FlowNode node)
        {
            NodeAnchor? anchor = null;
            bool omissible = false;
            var structural = IsStructural(node.Kind);
            var source = node.Source;
            if (structural && source is null || source is { Offset: >= 0, Length: >= 0 }
                 && (structural || source.Length > 0) && source.Offset <= text.Length - source.Length
                 && (source.FilePath is null || string.Equals(scope.File, source.FilePath, StringComparison.OrdinalIgnoreCase)))
            {
                var slice = source is null ? ReadOnlySpan<char>.Empty : text.AsSpan(source.Offset, source.Length);
                anchor = new(scope.File, source?.Offset ?? -1, source?.Length ?? 0, node.Kind, SliceHash(slice),
                    Binding(node), node.IsCaseTest, node.IsIndependentEntry)
                    { SyntaxRole = node.SyntaxRole, GeneratedFrom = node.GeneratedFrom };
                if (node.Kind == NodeKind.Transfer && node.IsReachable && !node.IsDefinitionCandidate && projection == Pre63Projection)
                    omissible = IsLegacyTransfer(slice);
            }
            return new(node.Id, node.Kind, node.IsReachable, node.IsCaseTest, node.IsIndependentEntry, anchor, omissible)
                { DefinitionCandidate = node.IsDefinitionCandidate };
        }
    }

    private static bool IsLegacyTransfer(ReadOnlySpan<char> slice) =>
        Keyword(slice.TrimStart(), "return") || Keyword(slice.TrimStart(), "break");

    private static bool Keyword(ReadOnlySpan<char> span, string word) => span.StartsWith(word, StringComparison.Ordinal)
        && (span.Length == word.Length || !(char.IsLetterOrDigit(span[word.Length]) || span[word.Length] is '_' or '$'));

    internal static bool IsStructural(NodeKind kind) => kind is NodeKind.Start or NodeKind.End or NodeKind.Junction;

    private static readonly string NoBinding = Hash(new { Contract = "binding/1", Empty = true });
    private static string Binding(FlowNode node)
    {
        if (node.TargetMethod is null && node.TargetFilePath is null && !node.RequiresRuntimeDispatch
            && node.TargetDeclaration is null && node.ImplementationCandidates is not { Count: > 0 }
            && node.CallTargets is not { Count: > 0 }) return NoBinding;
        // Method is the declaration/binding offset in the analyzed document. Never use a diagram node ID here.
        var implementations = node.ImplementationCandidates?.Select(c => new { c.TargetFilePath, c.TargetMethod,
            c.Declaration.FilePath, c.Declaration.Offset, c.Declaration.Length }).Select(Hash).Order(StringComparer.Ordinal).ToArray();
        var calls = node.CallTargets?.Select(c => new { c.FilePath, c.Method }).Select(Hash).Order(StringComparer.Ordinal).ToArray();
        return Hash(new { Contract = "binding/1", node.TargetMethod, node.TargetFilePath, node.RequiresRuntimeDispatch,
            node.TargetDeclaration, Implementations = implementations, Calls = calls });
    }

    public static AnchoredDiagramState Capture(PreparedAnnotationDiagram diagram, NodeAnnotations roots,
        string? selected, PreviewViewport? viewport)
    {
        var needsWitness = selected is not null || roots.Marked.Count != 0 || roots.GrayRoots.Count != 0;
        return diagram.State with
        {
            Vertices = needsWitness ? diagram.State.Vertices : [], Edges = needsWitness ? diagram.State.Edges : [],
            Marked = roots.Marked.Order(StringComparer.Ordinal).ToArray(),
            GrayRoots = roots.GrayRoots.Order(StringComparer.Ordinal).ToArray(),
            Selected = selected, Viewport = viewport is { IsValid: true } ? viewport : null
        };
    }
}
