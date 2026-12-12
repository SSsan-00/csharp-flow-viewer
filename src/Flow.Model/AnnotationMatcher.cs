namespace Flow.Model;

public static partial class AnnotationMatcher
{
    public static AnnotationMatch Match(AnchoredDiagramState saved, PreparedAnnotationDiagram current,
        CancellationToken token = default) => MatchCore(saved, current, exactLocal: false, editedInSession: false, token);

    /// <summary>Same local record only. Unless explicitly edited in the active project session,
    /// the sole missing input must be PageModel resolution not used by this browser diagram.</summary>
    public static AnnotationMatch RestoreExactLocalRazor(AnchoredDiagramState saved, PreparedAnnotationDiagram current,
        CancellationToken token = default, bool editedInSession = false) =>
        MatchCore(saved, current, exactLocal: true, editedInSession, token);

    public static AnnotationMatch RestorePersistedLocalRazor(AnchoredDiagramState saved, PreparedAnnotationDiagram current,
        RazorEditEvidence evidence, string recordId, long revision, string reason, string analyzer,
        CancellationToken token = default) =>
        evidence.Verifies(recordId, saved, revision, reason, analyzer)
            ? MatchCore(saved, current, exactLocal: true, editedInSession: true, token, evidence)
            : Match(saved, current, token);

    public static AnnotationMatch? RestoreReviewMarksAfterSourceEdit(SavedReviewDiagram saved,
        PreparedAnnotationDiagram current, string equivalentDependencies, CancellationToken token = default)
    {
        var witness = saved.Witness;
        if (!IsHash(equivalentDependencies) || saved.EquivalentDependencies != equivalentDependencies
            || witness is not { Scope.Complete: true, Owner: not null, Partial: false, Marked: not null,
                Vertices: not null, Edges: not null }
            || !current.Scope.Complete || current.State.Partial || witness.Scope.InputHash == current.Scope.InputHash
            || witness.Owner != current.Owner || witness.Scope.Language != "Razor"
            || (witness.Scope with { Dependencies = current.Scope.Dependencies, InputHash = current.Scope.InputHash }) != current.Scope
            || !HasInputEvidence(witness.Scope) || !ValidGraph(witness, new(witness.Vertices), current.Text)
            || !SameDiagram(witness, current))
            return null;

        var authored = witness.Marked.Intersect(saved.ExplicitMarks, StringComparer.Ordinal)
            .Except(saved.ClearedMarks, StringComparer.Ordinal).ToArray();
        return Match(witness with { Scope = current.Scope, Marked = authored, GrayRoots = [],
            Selected = null, Viewport = null }, current, token);
    }

    private static AnnotationMatch MatchCore(AnchoredDiagramState saved, PreparedAnnotationDiagram current,
        bool exactLocal, bool editedInSession, CancellationToken token, RazorEditEvidence? evidence = null)
    {
        token.ThrowIfCancellationRequested();
        var roots = new NodeAnnotations();
        var decisions = new List<AnnotationDecision>();
        string? selected = null;
        var records = (saved.Marked ?? []).Select(id => (Id: id, Kind: AnnotationRootKind.Mark))
            .Concat((saved.GrayRoots ?? []).Select(id => (Id: id, Kind: AnnotationRootKind.Gray))).ToList();
        if (saved.Selected is { } selection) records.Add((selection, AnnotationRootKind.Selection));
        var conflicting = records.Where(r => r.Kind != AnnotationRootKind.Selection && r.Id != null)
            .GroupBy(r => r.Id, StringComparer.Ordinal).Where(g => g.Count() > 1)
            .Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        var reason = CheckContract(saved, current, exactLocal, editedInSession);
        var provenMarks = evidence?.Marked.ToHashSet(StringComparer.Ordinal);
        var provenGray = evidence?.Gray.ToHashSet(StringComparer.Ordinal);
        AnnotationVertexIndex? previous = null;
        bool? identical = null;
        bool? coverageIsIdentical = null;
        if (reason is null)
        {
            previous = new(saved.Vertices);
            if (!ValidGraph(saved, previous, current.Text) ||
                !ValidGraph(current.State, current.Index, current.Text)) reason = AnnotationDisposition.Invalid;
            else if (exactLocal)
            {
                identical = SameDiagram(saved, current);
                if (identical == false) reason = AnnotationDisposition.InputMismatch;
            }
        }
        FlowDiagram? oldGraph = null;
        bool? controlCompatible = null;
        var sameLayout = reason is null && saved.Projection == current.State.Projection
            && saved.LayoutHash == current.LayoutHash && IsHash(saved.LayoutHash);
        foreach (var (id, kind) in records)
        {
            token.ThrowIfCancellationRequested();
            var decision = Evaluate(id, kind);
            decisions.Add(decision);
            if (decision is not { Disposition: AnnotationDisposition.Applied, NewId: { } target }) continue;
            if (kind == AnnotationRootKind.Mark) roots.Marked.Add(target);
            if (kind == AnnotationRootKind.Gray) roots.GrayRoots.Add(target);
            if (kind == AnnotationRootKind.Selection) selected = target;
        }
        var viewport = sameLayout && (saved.Selected is null || selected != null) && saved.Viewport is { IsValid: true }
            ? saved.Viewport : null;
        return new(roots, selected, viewport, decisions.ToArray());

        AnnotationDecision Evaluate(string? id, AnnotationRootKind kind)
        {
            AnnotationDecision Hold(AnnotationDisposition disposition) => new(id ?? "", kind, disposition, null);
            if (reason is { } gate) return Hold(gate);
            if (string.IsNullOrEmpty(id) || !previous!.ById.TryGetValue(id, out var source)) return Hold(AnnotationDisposition.Invalid);
            if (kind != AnnotationRootKind.Selection && conflicting.Contains(id)) return Hold(AnnotationDisposition.Conflict);
            if (kind == AnnotationRootKind.Mark && provenMarks?.Contains(id) == false
                || kind == AnnotationRootKind.Gray && provenGray?.Contains(id) == false)
                return Hold(AnnotationDisposition.Insufficient);
            if (source.Anchor is not { } anchor || !source.Reachable || source.DefinitionCandidate)
                return Hold(AnnotationDisposition.Insufficient);
            if (!previous.Unique(source)) return Hold(AnnotationDisposition.Ambiguous);
            if (!current.Index.ByAnchor.TryGetValue(anchor, out var target))
                return Hold(AnnotationDisposition.Incompatible);
            if (!current.Index.Unique(target)) return Hold(current.Index.Ambiguous(anchor)
                ? AnnotationDisposition.Ambiguous : AnnotationDisposition.Insufficient);
            if (evidence?.Reason == RazorEditEvidence.AuthoredOutputReason && kind != AnnotationRootKind.Selection
                && (kind != AnnotationRootKind.Mark || !CanReplayAuthoredRazorMark(current, target.Id)))
                return Hold(AnnotationDisposition.Insufficient);
            if (IsStructural(source.Kind) && !sameLayout) return Hold(AnnotationDisposition.Insufficient);
            if (kind != AnnotationRootKind.Selection)
            {
                // The same validated graph induces the same colored set. If all its
                // nonstructural vertices have a unique identity, Covered cannot reject
                // any of them. Ambiguous/partial projections still use the per-root checks.
                coverageIsIdentical ??= !saved.Partial && saved.Scope.Complete && sameLayout
                    && saved.Vertices.AsSpan().SequenceEqual(current.State.Vertices)
                    && saved.Edges.AsSpan().SequenceEqual(current.State.Edges)
                    && current.State.Vertices.All(v => IsStructural(v.Kind) || current.Index.Unique(v));
                if (!coverageIsIdentical.Value)
                {
                    oldGraph ??= ToGraph(saved);
                    if (!Covered(source, target, kind, oldGraph, previous, current, token))
                        return Hold(AnnotationDisposition.ExpandedRange);
                    controlCompatible ??= (identical ??= SameDiagram(saved, current))
                        || CompatibleControl(saved, current, previous, token);
                    if (!controlCompatible.Value) return Hold(AnnotationDisposition.Incompatible);
                }
            }
            return new(id, kind, AnnotationDisposition.Applied, target.Id);
        }
    }

    // Immutable source candidates can be reviewed without establishing browser execution.
    // Do not propagate a restored mark to an uncertified generated/browser predecessor.
    public static bool CanReplayAuthoredRazorMark(PreparedAnnotationDiagram current, string id) =>
        current.Index.ById.TryGetValue(id, out var vertex) && current.Index.Unique(vertex)
        && (IsAuthoredRazorCondition(vertex) || vertex is
            { Kind: NodeKind.Junction, Anchor: { SyntaxRole: RazorEditEvidence.AuthoredOutputRole, GeneratedFrom: null } }
            || vertex is { Kind: NodeKind.Junction, Anchor.GeneratedFrom: null }
                && current.AuthoredOpaqueSourceBlocks?.Contains(id) == true
            || vertex is { Kind: NodeKind.Condition or NodeKind.Call, Anchor.GeneratedFrom: not null }
                && current.SourceAnchoredClientNodes?.Contains(id) == true)
        && new NodeAnnotations { Marked = [id] }.VisibleMarks(current.Graph)
            .All(visible => visible == id || current.Index.ById.TryGetValue(visible, out var ancestor)
                && (CanColorUpstream(ancestor) || current.SourceAnchoredClientNodes?.Contains(visible) == true));

    private static bool IsAuthoredRazorCondition(AnnotationVertex vertex) =>
        vertex is { Kind: NodeKind.Condition, Anchor: { SyntaxRole: "if", GeneratedFrom: null } };

    private static bool CanColorUpstream(AnnotationVertex vertex) =>
        IsAuthoredRazorCondition(vertex) || vertex is { Kind: NodeKind.Start or NodeKind.End, Anchor.GeneratedFrom: null };

    private static AnnotationDisposition? CheckContract(AnchoredDiagramState saved, PreparedAnnotationDiagram current,
        bool exactLocal, bool editedInSession)
    {
        if (saved.AnchorVersion != 1 || saved.Fingerprint != Fingerprint ||
            saved.Projection != Projection || current.State.Projection != Projection)
            return AnnotationDisposition.Incompatible;
        if (saved.Scope is null || saved.Owner is null || saved.Vertices is null || saved.Edges is null ||
            saved.Marked is null || saved.GrayRoots is null) return AnnotationDisposition.Invalid;
        if (saved.Partial != current.State.Partial || saved.Partial && !editedInSession ||
            !HasInputEvidence(saved.Scope) || !HasInputEvidence(current.Scope))
            return AnnotationDisposition.Insufficient;
        if (exactLocal)
        {
            if (current.Scope.Language != "Razor" || saved.Projection != current.State.Projection ||
                saved.LayoutHash != current.LayoutHash) return AnnotationDisposition.InputMismatch;
        }
        else if (!saved.Scope.Complete || !current.Scope.Complete) return AnnotationDisposition.Insufficient;
        if (saved.Scope != current.Scope) return AnnotationDisposition.InputMismatch;
        if (!OwnerKnown(saved.Owner, current.TextLength) || !OwnerKnown(current.Owner, current.TextLength))
            return AnnotationDisposition.Insufficient;
        if (saved.Owner != current.Owner) return AnnotationDisposition.InputMismatch;
        return null;
    }

    private static bool HasInputEvidence(AnnotationScope scope) => IsHash(scope.Dependencies)
        && IsHash(scope.InputHash) && !string.IsNullOrEmpty(scope.File) && !string.IsNullOrEmpty(scope.Project)
        && !string.IsNullOrEmpty(scope.Language) && !string.IsNullOrEmpty(scope.Configuration) && scope.Tracking != null;

    private static bool OwnerKnown(AnnotationOwner owner, int textLength) =>
        !string.IsNullOrEmpty(owner.Origin) && !string.IsNullOrEmpty(owner.Signature) &&
        owner.Offset >= 0 && owner.Length >= 0 && owner.Offset <= textLength - owner.Length;

    private static bool IsHash(string? value) => value is { Length: 64 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');

    private static bool ValidGraph(AnchoredDiagramState state, AnnotationVertexIndex index, string text)
    {
        if (!index.Valid || !IsHash(state.LayoutHash)) return false;
        foreach (var vertex in state.Vertices)
        {
            if (!Enum.IsDefined(vertex.Kind) || vertex.OmissibleTransfer) return false;
            if (vertex.Anchor is not { } a) continue;
            if (a.File != state.Scope.File || a.Kind != vertex.Kind ||
                a.CaseTest != vertex.CaseTest || a.IndependentEntry != vertex.IndependentEntry ||
                !IsHash(a.SliceHash) || !IsHash(a.BindingHash) || a.Length < 0 ||
                a.Offset > text.Length - a.Length || !(a.Offset >= 0 && a.Length > 0 ||
                IsStructural(a.Kind) && a.Offset >= -1 && a.Length == 0)) return false;
            if (a.GeneratedFrom is { } origin && (origin.ControlOffset < 0 || origin.ControlOffset >= text.Length
                || origin.FragmentOffset < 0 || origin.FragmentLength <= 0
                || origin.FragmentOffset > text.Length - origin.FragmentLength)) return false;
        }
        return state.Edges.All(e => e != null && !string.IsNullOrEmpty(e.From) && !string.IsNullOrEmpty(e.To)
            && index.ById.ContainsKey(e.From) && index.ById.ContainsKey(e.To));
    }

    private static FlowDiagram ToGraph(AnchoredDiagramState state) => new(state.Vertices.Select(v =>
        new FlowNode(v.Id, v.Kind, "", null, IsReachable: v.Reachable, IsCaseTest: v.CaseTest,
            IsIndependentEntry: v.IndependentEntry)).ToArray(), state.Edges, []);

    private static bool Covered(AnnotationVertex source, AnnotationVertex target, AnnotationRootKind kind,
        FlowDiagram oldGraph, AnnotationVertexIndex previous, PreparedAnnotationDiagram current, CancellationToken token)
    {
        HashSet<string> Colors(FlowDiagram graph, string root) => kind == AnnotationRootKind.Gray
            ? new NodeAnnotations { GrayRoots = [root] }.GrayNodes(graph)
            : new NodeAnnotations { Marked = [root] }.VisibleMarks(graph);
        var before = Colors(oldGraph, source.Id);
        foreach (var id in Colors(current.Graph, target.Id))
        {
            token.ThrowIfCancellationRequested();
            var vertex = current.Index.ById[id];
            if (IsStructural(vertex.Kind)) continue;
            if (!current.Index.Unique(vertex) || !previous.ByAnchor.TryGetValue(vertex.Anchor!, out var old)
                || !previous.Unique(old) || !before.Contains(old.Id)) return false;
        }
        return true;
    }

    // A matching set of colored sites alone does not prove which branch, case or finally continuation
    // was taken. Compare the directed, labeled control edges via the one-to-one correspondence.
    private static bool CompatibleControl(AnchoredDiagramState saved, PreparedAnnotationDiagram current,
        AnnotationVertexIndex previous, CancellationToken token)
    {
        // The caller has already ruled out identical witnesses. Compare control
        // through the unique source anchors rather than presentation node IDs.
        var mapped = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var vertex in saved.Vertices)
        {
            token.ThrowIfCancellationRequested();
            if (!vertex.Reachable) continue;
            if (!previous.Unique(vertex)) return false;
            if (current.Index.ByAnchor.TryGetValue(vertex.Anchor!, out var target) && current.Index.Unique(target))
                mapped.Add(vertex.Id, target.Id);
            else return false;
        }
        if (mapped.Count != current.State.Vertices.Count(v => v.Reachable)) return false;
        var after = current.State.Edges.Where(e => e.IsReachable)
            .Select(e => (e.From, e.To, e.Label)).ToHashSet();
        var before = new HashSet<(string, string, string?)>();
        foreach (var edge in saved.Edges)
        {
            token.ThrowIfCancellationRequested();
            if (!edge.IsReachable) continue;
            if (!mapped.TryGetValue(edge.From, out var from) || !mapped.TryGetValue(edge.To, out var to)) return false;
            before.Add((from, to, edge.Label));
        }
        return before.SetEquals(after);
    }

    private static bool SameDiagram(AnchoredDiagramState saved, PreparedAnnotationDiagram current) =>
        saved.Projection == current.State.Projection && saved.LayoutHash == current.LayoutHash
        && saved.Vertices.Length == current.State.Vertices.Length && saved.Edges.Length == current.State.Edges.Length
        && saved.Vertices.All(v => current.Index.ById.GetValueOrDefault(v.Id) == v)
        && SameEdges(saved.Edges, current.State.Edges);

    private static bool SameEdges(FlowEdge[] first, FlowEdge[] second)
    {
        if (first.SequenceEqual(second)) return true;
        var counts = first.CountBy(e => e).ToDictionary(p => p.Key, p => p.Value);
        foreach (var edge in second)
        {
            if (!counts.TryGetValue(edge, out var count) || count == 0) return false;
            counts[edge] = count - 1;
        }
        return true;
    }
}
