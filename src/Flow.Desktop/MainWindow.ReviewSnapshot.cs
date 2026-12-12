using System.Windows;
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
            graph.Nodes.Select(node => node.Label).ToArray(), [.. explicitMarks], [.. clearedMarks],
            current.Scope.Complete ? loaded.Razor?.AnnotationInput?.EquivalentDependencies : null);
    }

    private ReviewSnapshotWindow? previousReviewWindow;

    private KeyValuePair<string, SavedReviewDiagram> PreviousReview(string? signature) =>
        annotationFiles?.State.ReviewSnapshots
            .Where(pair => pair.Value?.Witness is { Scope: not null, Owner: not null } witness
                && (signature is null || witness.Owner.Signature == signature))
            .OrderByDescending(pair => pair.Value.Revision).FirstOrDefault() ?? default;

    private async void ShowPreviousReviewByDefault(MethodEntry? entry)
    {
        if (PreviousReview(entry?.Signature) is not { Value: { } saved } previous
            || saved.Witness is not { Marked: not null, GrayRoots: not null } witness
            || witness.Marked.Length + witness.GrayRoots.Length == 0)
            return;

        var generation = diagramRevision;
        var revision = annotationRevision;
        var review = sourceReview;
        if (entry is not null && review is not null)
        {
            try { await ReadReviewEntryAsync(review, entry, review.RevisionToken); }
            catch (OperationCanceledException) { return; }
            catch (Exception error) { System.Diagnostics.Trace.TraceWarning("Saved review: {0}", error.GetType().Name); }
        }
        // A later file, method or annotation edit must win over a delayed restore.
        if (closed || !IsLoaded || diagramRevision != generation || annotationRevision != revision
            || !ReferenceEquals(sourceReview, review)) return;

        // When the editable diagram already shows the saved roots, there is nothing
        // missing to display. Otherwise show the saved diagram without applying its
        // nodes to the current source, and without blocking work in the main window.
        if (review is not null && ActiveAnchors() is { } current
            && previous.Key == ReviewKey(current, review.Loaded)
            && AnnotationKey is { } key && annotationHistory.GetValueOrDefault(key) is { } roots
            && roots.Marked.IsSupersetOf(witness.Marked) && roots.GrayRoots.IsSupersetOf(witness.GrayRoots))
            return;

        if (saved.MakePreview() is not { } preview) return;
        var window = new ReviewSnapshotWindow(this, witness.Owner.Signature, preview.Graph, preview.Roots, !dark);
        previousReviewWindow = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(previousReviewWindow, window)) previousReviewWindow = null;
        };
        window.Show();
    }
}
