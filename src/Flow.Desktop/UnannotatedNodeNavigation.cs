using Flow.Model;

namespace Flow.Desktop;

internal static class UnannotatedNodeNavigation
{
    internal sealed record ReviewSites(FlowNode[] Candidates, Dictionary<Position, SourceAnnotationTone> Reviewed, bool Partial)
    {
        public int Total => Candidates.Length + Reviewed.Count;
    }
    internal readonly record struct ReviewEntry(int Id, SourceRange Source, ReviewSites Sites);
    internal readonly record struct ReviewTarget(Position Position, int EntryId, string NodeId);
    internal sealed record ReviewSnapshot(ReviewCoverage Coverage, ReviewTarget[] Targets);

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
        var traversed = 0;
        var available = new HashSet<Position>();
        var reviewed = new Dictionary<Position, SourceAnnotationTone>();
        foreach (var entry in entries)
        {
            traversed++;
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
        FlowTiming.Log.Count("review-entry-visit", traversed);
        available.ExceptWith(reviewed.Keys);
        return Coverage(available.Count, reviewed, partial);
    }

    internal static ReviewSnapshot BuildSnapshot(IReadOnlyList<ReviewEntry> entries, bool partial, bool indexTargets,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var merge = FlowTiming.Log.Measure("review-merge-positions");
        if (!indexTargets)
            return new(Summarize(entries.Select(entry => entry.Sites), partial, token), []);

        var reviewed = new Dictionary<Position, SourceAnnotationTone>();
        var traversed = 0;
        var candidates = new Dictionary<Position, (ReviewTarget Target, (int Length, int Offset, int Id) Rank)>();
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            traversed++;
            partial |= entry.Sites.Partial;
            var rank = (entry.Source.Length, entry.Source.Offset, entry.Id);
            foreach (var (position, tone) in entry.Sites.Reviewed)
            {
                token.ThrowIfCancellationRequested();
                AddReview(reviewed, position, tone);
            }
            foreach (var node in entry.Sites.Candidates)
            {
                token.ThrowIfCancellationRequested();
                var position = Position.For(node);
                if (!candidates.TryGetValue(position, out var previous) || rank.CompareTo(previous.Rank) < 0)
                    candidates[position] = (new(position, entry.Id, node.Id), rank);
            }
        }
        FlowTiming.Log.Count("review-entry-visit", traversed);
        foreach (var position in reviewed.Keys)
        {
            token.ThrowIfCancellationRequested();
            candidates.Remove(position);
        }
        var targets = candidates.Values.Select(candidate => candidate.Target).ToArray();
        using (FlowTiming.Log.Measure("review-sort-targets"))
            Array.Sort(targets, static (left, right) => left.Position.CompareTo(right.Position));
        token.ThrowIfCancellationRequested();
        return new(Coverage(targets.Length, reviewed, partial), targets);
    }

    private static ReviewCoverage Coverage(int unreviewedCount, Dictionary<Position, SourceAnnotationTone> reviewed, bool partial)
    {
        var gray = reviewed.Values.Count(tone => tone == SourceAnnotationTone.Gray);
        return new(unreviewedCount + reviewed.Count, reviewed.Count - gray, gray, partial);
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
        var index = FindIndex(sorted, static node => Position.For(node), origin, forward);
        for (var i = index; i >= 0 && i < sorted.Length; i += forward ? 1 : -1)
            if (reviewed?.Contains(Position.For(sorted[i])) != true) return sorted[i];
        return null;
    }

    internal static ReviewTarget? FindTarget(ReviewTarget[] sorted, Position origin, bool forward)
    {
        using var timing = FlowTiming.Log.Measure("review-index-search");
        var index = FindIndex(sorted, static target => target.Position, origin, forward);
        return (uint)index < (uint)sorted.Length ? sorted[index] : null;
    }

    private static int FindIndex<T>(T[] sorted, Func<T, Position> position, Position origin, bool forward)
    {
        var low = 0;
        var high = sorted.Length;
        while (low < high)
        {
            var mid = low + ((high - low) / 2);
            var comparison = position(sorted[mid]).CompareTo(origin);
            if (comparison < 0 || forward && comparison == 0) low = mid + 1;
            else high = mid;
        }
        return forward ? low : low - 1;
    }
}
