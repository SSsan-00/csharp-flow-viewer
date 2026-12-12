using Flow.Model;

namespace Flow.Desktop;

public partial class MainWindow
{
    private sealed record SourceAnnotationGroup(HashSet<string> Marks, HashSet<string> GrayRoots, SourceAnnotationRange[] Ranges);
    private readonly Dictionary<string, SourceAnnotationGroup> sourceAnnotationGroups = [];
    private int sourceAnnotationVersion;
    private int annotationDiagramSourceVersion;

    private void ResetSourceAnnotations()
    {
        ++sourceAnnotationVersion;
        ResetSourceReview();
        sourceAnnotationGroups.Clear();
        RefreshSourceAnnotations();
    }

    private void RefreshSourceAnnotations()
    {
        using var timing = FlowTiming.Log.Measure("source-redraw-request");
        editorAnnotations.SetRanges(sourceAnnotationGroups.Values.SelectMany(group => group.Ranges).Concat(StoredSourceRanges()));
        Editor.TextArea.TextView.Redraw();
    }

    private IEnumerable<SourceAnnotationRange> StoredSourceRanges()
    {
        if (sourceReview is not { File.IsRazor: true } review
            || annotationFiles?.State.SourceMarks is not { Count: > 0 } marks) yield break;
        var hash = review.SourceMarkInputHash;
        foreach (var mark in marks.Values)
            if (mark.Marked && mark.Fits(hash, review.TextLength))
                yield return new(mark.Offset, mark.Length, SourceAnnotationTone.ExplicitMark);
    }

    private static string SourceMarkOwner(LoadedSource loaded, Flow.Analysis.MethodEntry entry)
    {
        var owner = BuildAnnotationOwner(loaded, entry);
        return FileViewState.Key("source-mark-owner.v1", owner.Signature,
            owner.Offset.ToString(System.Globalization.CultureInfo.InvariantCulture),
            owner.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), owner.Origin);
    }

    private bool HasActiveSourceMarks() =>
        sourceReview is { File.IsRazor: true } review && method is { } entry
        && annotationFiles?.State.SourceMarks is { Count: > 0 } marks
        && HasSourceMarks(marks.Values, review, entry);

    private static bool HasSourceMarks(IEnumerable<StoredSourceMark> marks, SourceReview review, Flow.Analysis.MethodEntry entry)
    {
        var owner = SourceMarkOwner(review.Loaded, entry);
        return marks.Any(mark => mark.Marked && mark.Owner == owner
            && mark.Fits(review.SourceMarkInputHash, review.TextLength));
    }

    private static bool IsSourceMarkRange(SourceRange? range, SourceReview review) =>
        range is { Offset: >= 0, Length: > 0 }
        && range.Length <= review.TextLength - range.Offset
        && (range.FilePath is null || string.Equals(range.FilePath, review.File.Path, StringComparison.OrdinalIgnoreCase));

    private void EditStoredSourceMarks(PersistedAnnotationState next, string key, SourceReview review,
        Flow.Analysis.MethodEntry entry, IReadOnlyCollection<string> targets, bool clearAll)
    {
        if (!review.File.IsRazor || annotationDiagramSourceVersion != sourceAnnotationVersion) return;
        var owner = SourceMarkOwner(review.Loaded, entry);
        var hash = review.SourceMarkInputHash;
        if (clearAll)
            foreach (var (id, mark) in next.SourceMarks.Where(pair => pair.Value.Marked && pair.Value.Owner == owner
                && pair.Value.Fits(hash, review.TextLength)).ToArray())
                next.SourceMarks[id] = mark with { Marked = false };
        var roots = annotationHistory.GetValueOrDefault(key);
        foreach (var id in targets)
        {
            var range = nodes.GetValueOrDefault(id)?.Source;
            if (!IsSourceMarkRange(range, review)) continue;
            var mark = new StoredSourceMark(hash, owner, range!.Offset, range.Length, roots?.Marked.Contains(id) == true);
            // A clear creates a source tombstone only if there was a source mark.
            if (mark.Marked || next.SourceMarks.ContainsKey(mark.Key))
                next.SourceMarks[mark.Key] = mark;
        }
    }

    private bool AnnotationRootsMatch(string key, HashSet<string> marks, HashSet<string> grayRoots) =>
        annotationHistory.TryGetValue(key, out var current)
            ? marks.SetEquals(current.Marked) && grayRoots.SetEquals(current.GrayRoots)
            : marks.Count == 0 && grayRoots.Count == 0;

    private bool SetSourceAnnotationGroup(string key, FlowDiagram graph, HashSet<string> explicitMarks,
        HashSet<string> grayRoots, IReadOnlySet<string> marks, IReadOnlySet<string> gray)
    {
        if (!AnnotationRootsMatch(key, explicitMarks, grayRoots)) return false;
        if (explicitMarks.Count == 0 && grayRoots.Count == 0) return sourceAnnotationGroups.Remove(key);
        if (sourceAnnotationGroups.TryGetValue(key, out var prior)
            && explicitMarks.SetEquals(prior.Marks) && grayRoots.SetEquals(prior.GrayRoots)) return false;

        using var timing = FlowTiming.Log.Measure("source-range-resolve");
        var document = Editor.Document;
        Func<int, int> lineEnd = offset => document.GetLineByOffset(offset).EndOffset;
        var ranges = new List<SourceAnnotationRange>();
        foreach (var node in graph.Nodes)
            if (node.Source is { } range && IsCurrentSource(range)
                && SourceAnnotationRange.ForNode(node, explicitMarks.Contains(node.Id), marks.Contains(node.Id),
                    gray.Contains(node.Id), document.TextLength, lineEnd) is { } span)
                ranges.Add(span);
        sourceAnnotationGroups[key] = new(explicitMarks, grayRoots, ranges.ToArray());
        return true;
    }

}
