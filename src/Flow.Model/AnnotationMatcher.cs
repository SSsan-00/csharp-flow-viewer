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
        if (reason is null)
        {
            previous = new(saved.Vertices);
            if (!ValidGraph(saved, previous, current.Text) ||
                !ValidGraph(current.State, current.Index, current.Text)) reason = AnnotationDisposition.Invalid;
            else if (exactLocal && !SameDiagram(saved, current)) reason = AnnotationDisposition.InputMismatch;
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
                return Hold(source.OmissibleTransfer && saved.Projection == Pre63Projection &&
                    current.State.Projection == Projection && !current.Index.ById.Values.Any(v =>
                        v.Anchor is { } a && a.Offset == anchor.Offset && a.Length == anchor.Length && a.Kind == anchor.Kind)
                    ? AnnotationDisposition.Hidden : AnnotationDisposition.Incompatible);
            if (!current.Index.Unique(target)) return Hold(current.Index.Ambiguous(anchor)
                ? AnnotationDisposition.Ambiguous : AnnotationDisposition.Insufficient);
            if (IsStructural(source.Kind) && !sameLayout) return Hold(AnnotationDisposition.Insufficient);
            if (kind != AnnotationRootKind.Selection)
            {
                oldGraph ??= ToGraph(saved);
                if (!Covered(source, target, kind, oldGraph, previous, current, token))
                    return Hold(AnnotationDisposition.ExpandedRange);
                controlCompatible ??= CompatibleControl(saved, current, previous, token);
                if (!controlCompatible.Value) return Hold(AnnotationDisposition.Incompatible);
            }
            return new(id, kind, AnnotationDisposition.Applied, target.Id);
        }
    }

    private static AnnotationDisposition? CheckContract(AnchoredDiagramState saved, PreparedAnnotationDiagram current,
        bool exactLocal, bool editedInSession)
    {
        if (saved.AnchorVersion != 1 || saved.Fingerprint != Fingerprint ||
            saved.Projection is not (Projection or Pre63Projection) || current.State.Projection != Projection)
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
            if (!Enum.IsDefined(vertex.Kind) || vertex.OmissibleTransfer &&
                (vertex.Kind != NodeKind.Transfer || state.Projection != Pre63Projection || vertex.Anchor is null
                 || !vertex.Reachable || vertex.DefinitionCandidate)) return false;
            if (vertex.Anchor is not { } a) continue;
            if (a.File != state.Scope.File || a.Kind != vertex.Kind ||
                a.CaseTest != vertex.CaseTest || a.IndependentEntry != vertex.IndependentEntry ||
                !IsHash(a.SliceHash) || !IsHash(a.BindingHash) || a.Length < 0 ||
                a.Offset > text.Length - a.Length || !(a.Offset >= 0 && a.Length > 0 ||
                IsStructural(a.Kind) && a.Offset >= -1 && a.Length == 0)) return false;
            if (a.GeneratedFrom is { } origin && (origin.ControlOffset < 0 || origin.ControlOffset >= text.Length
                || origin.FragmentOffset < 0 || origin.FragmentLength <= 0
                || origin.FragmentOffset > text.Length - origin.FragmentLength)) return false;
            if (vertex.OmissibleTransfer)
            {
                var slice = text.AsSpan(a.Offset, a.Length);
                if (SliceHash(slice) != a.SliceHash || !IsLegacyTransfer(slice)) return false;
            }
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
    // The pre-63 adapter can elide only absent, single-successor break/return transfers.
    private static bool CompatibleControl(AnchoredDiagramState saved, PreparedAnnotationDiagram current,
        AnnotationVertexIndex previous, CancellationToken token)
    {
        // For the identical projection, a duplicate elsewhere in the graph need not block an independently
        // unique root. Compare the complete vertex and edge witnesses before taking this shortcut.
        if (SameDiagram(saved, current)) return true;
        var mapped = new Dictionary<string, string>(StringComparer.Ordinal);
        var omitted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var vertex in saved.Vertices)
        {
            token.ThrowIfCancellationRequested();
            if (!vertex.Reachable) continue;
            if (!previous.Unique(vertex)) return false;
            if (current.Index.ByAnchor.TryGetValue(vertex.Anchor!, out var target) && current.Index.Unique(target))
                mapped.Add(vertex.Id, target.Id);
            else if (vertex.OmissibleTransfer && saved.Projection == Pre63Projection && TransparentTransfer(current.Text, vertex.Anchor!) &&
                     !current.Index.ByAnchor.ContainsKey(vertex.Anchor!)) omitted.Add(vertex.Id);
            else return false;
        }
        if (mapped.Count != current.State.Vertices.Count(v => v.Reachable)) return false;
        var outgoing = saved.Edges.Where(e => e.IsReachable).ToLookup(e => e.From, StringComparer.Ordinal);
        var incoming = saved.Edges.Where(e => e.IsReachable).Select(e => e.To).ToHashSet(StringComparer.Ordinal);
        var next = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var id in omitted)
        {
            var edges = outgoing[id].ToArray();
            if (edges.Length != 1 || !string.IsNullOrEmpty(edges[0].Label) ||
                previous.ById[id].IndependentEntry || !incoming.Contains(id))
                return false;
            next.Add(id, edges[0].To);
        }
        // Resolve every elided chain, including disconnected components. Compress paths so a long common
        // suffix never needs a separate walk for every incoming edge.
        var destinations = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var id in omitted)
        {
            var path = new HashSet<string>(StringComparer.Ordinal);
            var dest = id;
            while (!destinations.ContainsKey(dest) && next.TryGetValue(dest, out var successor))
            {
                if (!path.Add(dest)) return false;
                dest = successor;
            }
            dest = destinations.GetValueOrDefault(dest, dest);
            if (!mapped.ContainsKey(dest)) return false;
            foreach (var transfer in path) destinations.Add(transfer, dest);
        }
        var after = current.State.Edges.Where(e => e.IsReachable)
            .Select(e => (e.From, e.To, e.Label)).ToHashSet();
        var before = new HashSet<(string, string, string?)>();
        foreach (var edge in saved.Edges)
        {
            token.ThrowIfCancellationRequested();
            if (!edge.IsReachable || omitted.Contains(edge.From)) continue;
            var dest = destinations.GetValueOrDefault(edge.To, edge.To);
            if (!mapped.TryGetValue(edge.From, out var from) || !mapped.TryGetValue(dest, out var to)) return false;
            before.Add((from, to, edge.Label));
        }
        return before.SetEquals(after);
    }

    private static bool TransparentTransfer(string text, NodeAnchor anchor)
    {
        // An absent compound expression needs a syntax-origin proof before its control edge can be
        // spliced. These complete simple statements have the same interpretation in C#, Razor and JS.
        var statement = text.AsSpan(anchor.Offset, anchor.Length).Trim();
        if (statement.EndsWith(";")) statement = statement[..^1].TrimEnd();
        return statement is "break" or "return" or "return false" or "return true" or "return null";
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
