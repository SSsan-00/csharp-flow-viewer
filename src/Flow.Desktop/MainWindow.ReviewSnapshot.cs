using Flow.Analysis;
using Flow.Model;

namespace Flow.Desktop;

public partial class MainWindow
{
    private static string ReviewKey(PreparedAnnotationDiagram current, LoadedSource loaded)
    {
        if (!current.Scope.Complete || loaded.Razor?.AnnotationInput?.EquivalentDependencies is not { } equivalent)
            return LocalRecordId(current);
        var scope = current.Scope;
        var owner = current.Owner;
        return FileViewState.Key("review-snapshot-equivalent/1", scope.Project, scope.File, scope.Language,
            scope.Configuration, scope.TargetFramework, scope.Tracking, equivalent, current.LayoutHash,
            owner.Signature, owner.Origin, owner.Offset.ToString(System.Globalization.CultureInfo.InvariantCulture),
            owner.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private void SaveReviewSnapshot(PersistedAnnotationState next, PreparedAnnotationDiagram current,
        AnchoredDiagramState capture, LoadedSource loaded, FlowDiagram graph, IReadOnlyCollection<string> edits, bool clearAll)
    {
        if (edits.Count == 0 && !clearAll) return;
        var key = ReviewKey(current, loaded);
        var prior = next.ReviewSnapshots.GetValueOrDefault(key);
        var explicitMarks = prior?.ExplicitMarks.ToHashSet(StringComparer.Ordinal) ?? [];
        var clearedMarks = prior?.ClearedMarks.ToHashSet(StringComparer.Ordinal) ?? [];
        var liveMarks = capture.Marked.ToHashSet(StringComparer.Ordinal);
        var liveGray = capture.GrayRoots.ToHashSet(StringComparer.Ordinal);
        var marked = new HashSet<string>(liveMarks, StringComparer.Ordinal);
        var gray = new HashSet<string>(liveGray, StringComparer.Ordinal);
        if (prior is not null)
        {
            // Withheld live marks still belong to this archived projection.
            if (clearAll) clearedMarks.UnionWith(prior.Witness.Marked);
            else marked.UnionWith(prior.Witness.Marked);
            gray.UnionWith(prior.Witness.GrayRoots);
        }
        foreach (var id in edits)
        {
            if (liveMarks.Contains(id))
            {
                explicitMarks.Add(id);
                clearedMarks.Remove(id);
            }
            else
            {
                explicitMarks.Remove(id);
                clearedMarks.Add(id);
                marked.Remove(id);
            }
            if (!liveGray.Contains(id)) gray.Remove(id);
        }
        var currentIds = graph.Nodes.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        marked.ExceptWith(clearedMarks);
        marked.IntersectWith(currentIds);
        gray.IntersectWith(currentIds);
        gray.ExceptWith(marked);
        explicitMarks.IntersectWith(marked);
        if (prior is null && marked.Count == 0 && gray.Count == 0) return;
        var saved = AnnotationMatcher.Capture(current, new() { Marked = marked, GrayRoots = gray }, capture.Selected, capture.Viewport);
        next.ReviewSnapshots[key] = new(checked(next.Revision + 1), saved,
            [], [.. explicitMarks], [.. clearedMarks],
            current.Scope.Complete ? loaded.Razor?.AnnotationInput?.EquivalentDependencies : null);
    }

}
