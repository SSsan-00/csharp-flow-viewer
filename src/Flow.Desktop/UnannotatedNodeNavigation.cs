using Flow.Model;

namespace Flow.Desktop;

internal static class UnannotatedNodeNavigation
{
    internal sealed record ReviewSites(FlowNode[] Candidates, HashSet<Position> Reviewed);

    internal readonly record struct Position(int Offset, int Length, NodeKind Kind, string Label) : IComparable<Position>
    {
        public static Position For(FlowNode node) => new(node.Source!.Offset, node.Source.Length, node.Kind, node.Label);

        public int CompareTo(Position other)
        {
            var order = (Offset, Length, Kind).CompareTo((other.Offset, other.Length, other.Kind));
            return order != 0 ? order : string.CompareOrdinal(Label, other.Label);
        }
    }

    public static bool HasAnchor(FlowNode node, string path, int textLength) =>
        node.IsReachable && node.Kind is not (NodeKind.Start or NodeKind.End or NodeKind.Junction)
        && node.Source is { Offset: >= 0, Length: > 0 } range && range.Offset <= textLength - range.Length
        && (range.FilePath is null || string.Equals(path, range.FilePath, StringComparison.OrdinalIgnoreCase));

    public static ReviewSites Collect(FlowDiagram graph, string path, int textLength, NodeAnnotations? annotations,
        CancellationToken token)
    {
        var marks = annotations?.VisibleMarks(graph);
        token.ThrowIfCancellationRequested();
        var gray = annotations?.GrayNodes(graph);
        var candidates = new List<FlowNode>();
        var reviewed = new HashSet<Position>();
        foreach (var node in graph.Nodes)
        {
            token.ThrowIfCancellationRequested();
            if (!HasAnchor(node, path, textLength)) continue;
            if (marks?.Contains(node.Id) == true || gray?.Contains(node.Id) == true) reviewed.Add(Position.For(node));
            else candidates.Add(node);
        }
        var ordered = candidates.Where(node => !reviewed.Contains(Position.For(node))).OrderBy(Position.For)
            .ThenBy(node => node.Id, StringComparer.Ordinal).DistinctBy(Position.For).ToArray();
        return new(ordered, reviewed);
    }

    public static FlowNode? Find(FlowNode[] sorted, Position origin, bool forward, IReadOnlySet<Position>? reviewed = null)
    {
        var low = 0;
        var high = sorted.Length;
        while (low < high)
        {
            var mid = low + ((high - low) / 2);
            var comparison = Position.For(sorted[mid]).CompareTo(origin);
            if (comparison < 0 || forward && comparison == 0) low = mid + 1;
            else high = mid;
        }
        for (var i = forward ? low : low - 1; i >= 0 && i < sorted.Length; i += forward ? 1 : -1)
            if (reviewed?.Contains(Position.For(sorted[i])) != true) return sorted[i];
        return null;
    }
}
