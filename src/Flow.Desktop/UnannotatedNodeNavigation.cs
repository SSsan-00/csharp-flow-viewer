using Flow.Model;

namespace Flow.Desktop;

internal static class UnannotatedNodeNavigation
{
    internal sealed record ReviewSites(FlowNode[] Candidates, Dictionary<Position, SourceAnnotationTone> Reviewed, bool Partial);

    internal readonly record struct ReviewCoverage(int Total, int Marked, int Gray, bool Partial)
    {
        public int Reviewed => Marked + Gray;
        public int? Percent => Total == 0 || Partial ? null : (int)(100L * Reviewed / Total);
    }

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
        return Collect(graph, path, textLength, annotations?.Marked, marks, gray, token);
    }

    public static ReviewSites Collect(FlowDiagram graph, string path, int textLength, IReadOnlySet<string>? explicitMarks,
        IReadOnlySet<string>? marks, IReadOnlySet<string>? gray, CancellationToken token)
    {
        var candidates = new List<FlowNode>();
        var reviewed = new Dictionary<Position, SourceAnnotationTone>();
        foreach (var node in graph.Nodes)
        {
            token.ThrowIfCancellationRequested();
            if (!HasAnchor(node, path, textLength)) continue;
            var tone = AnnotationTone(explicitMarks?.Contains(node.Id) == true, marks?.Contains(node.Id) == true,
                gray?.Contains(node.Id) == true);
            if (tone is { } color) AddReview(reviewed, Position.For(node), color);
            else candidates.Add(node);
        }
        var ordered = candidates.Where(node => !reviewed.ContainsKey(Position.For(node))).OrderBy(Position.For)
            .ThenBy(node => node.Id, StringComparer.Ordinal).DistinctBy(Position.For).ToArray();
        return new(ordered, reviewed, graph.IsPartial);
    }

    public static ReviewCoverage Summarize(IEnumerable<ReviewSites> entries, bool partial, CancellationToken token)
    {
        var available = new HashSet<Position>();
        var reviewed = new Dictionary<Position, SourceAnnotationTone>();
        foreach (var entry in entries)
        {
            partial |= entry.Partial;
            foreach (var node in entry.Candidates)
            {
                token.ThrowIfCancellationRequested();
                available.Add(Position.For(node));
            }
            foreach (var (position, tone) in entry.Reviewed)
            {
                token.ThrowIfCancellationRequested();
                AddReview(reviewed, position, tone);
            }
        }
        available.ExceptWith(reviewed.Keys);
        var gray = reviewed.Values.Count(tone => tone == SourceAnnotationTone.Gray);
        return new(available.Count + reviewed.Count, reviewed.Count - gray, gray, partial);
    }

    private static void AddReview(Dictionary<Position, SourceAnnotationTone> reviewed, Position position, SourceAnnotationTone tone)
    {
        if (!reviewed.TryGetValue(position, out var old) || tone > old) reviewed[position] = tone;
    }

    private static SourceAnnotationTone? AnnotationTone(bool explicitMark, bool marked, bool gray) =>
        explicitMark ? SourceAnnotationTone.ExplicitMark : gray ? SourceAnnotationTone.Gray :
        marked ? SourceAnnotationTone.AutomaticMark : null;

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
