namespace Flow.Model;

/// <summary>Local, read-only copy of the last explicitly edited review for a projection.</summary>
public sealed record SavedReviewDiagram(long Revision, AnchoredDiagramState Witness, string[] Labels,
    string[] ExplicitMarks, string[] ClearedMarks, string? EquivalentDependencies)
{
    // Never pass IDs taken from the saved file to a diagram language. Only fresh IDs and escaped labels
    // appear in the offline preview. No saved source or execution targets are exposed.
    public (FlowDiagram Graph, NodeAnnotations Roots)? MakePreview()
    {
        if (Witness is not { Vertices: { Length: > 0 } vertices, Edges: { } edges, Marked: { } marked, GrayRoots: { } gray }
            || Labels is null || Labels.Length != vertices.Length || vertices.Length > 30000 || edges.Length > 60000)
            return null;
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        var nodes = new FlowNode[vertices.Length];
        for (int i = 0; i < vertices.Length; i++)
        {
            var v = vertices[i];
            var id = "review" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (v is null || string.IsNullOrEmpty(v.Id) || !Enum.IsDefined(v.Kind)
                || Labels[i] is not { Length: <= 16384 } label || !ids.TryAdd(v.Id, id)) return null;
            nodes[i] = new(id, v.Kind, label, null, IsReachable: v.Reachable, IsCaseTest: v.CaseTest,
                IsIndependentEntry: v.IndependentEntry);
        }
        var links = new FlowEdge[edges.Length];
        for (int i = 0; i < edges.Length; i++)
        {
            var edge = edges[i];
            if (edge is null || edge.From is null || edge.To is null || edge.Label is { Length: > 16384 }
                || !ids.TryGetValue(edge.From, out var from) || !ids.TryGetValue(edge.To, out var to)) return null;
            links[i] = edge with { From = from, To = to };
        }
        if (marked.Concat(gray).Any(id => string.IsNullOrEmpty(id) || !ids.ContainsKey(id))) return null;
        return (new(nodes, links, [], Witness.Partial), new NodeAnnotations
        {
            Marked = marked.Select(id => ids[id]).ToHashSet(StringComparer.Ordinal),
            GrayRoots = gray.Select(id => ids[id]).ToHashSet(StringComparer.Ordinal)
        });
    }
}
