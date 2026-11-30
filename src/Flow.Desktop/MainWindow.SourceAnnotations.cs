using Flow.Model;

namespace Flow.Desktop;

public partial class MainWindow
{
    private sealed record SourceAnnotationGroup(HashSet<string> Marks, HashSet<string> GrayRoots, SourceAnnotationRange[] Ranges);
    private readonly Dictionary<string, SourceAnnotationGroup> sourceAnnotationGroups = [];
    private CancellationTokenSource? sourceAnnotationRestore;
    private int sourceAnnotationVersion;
    private int annotationDiagramSourceVersion;

    private void ResetSourceAnnotations()
    {
        ++sourceAnnotationVersion;
        sourceAnnotationRestore?.Cancel();
        sourceAnnotationGroups.Clear();
        RefreshSourceAnnotations();
    }

    private void RefreshSourceAnnotations()
    {
        editorAnnotations.SetRanges(sourceAnnotationGroups.Values.SelectMany(group => group.Ranges));
        Editor.TextArea.TextView.Redraw();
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

    private async void RestoreSourceAnnotations(LoadedSource loaded)
    {
        var wanted = annotationHistory.Where(item => item.Value.Marked.Count > 0 || item.Value.GrayRoots.Count > 0)
            .Select(item => item.Key).Where(key => !sourceAnnotationGroups.ContainsKey(key)).ToHashSet();
        if (wanted.Count == 0 || loaded.Entries.Count == 0) return;

        var generation = sourceAnnotationVersion;
        var title = SourceTitle.Text;
        using var restore = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        sourceAnnotationRestore = restore;
        var token = restore.Token;
        var changed = false;
        try
        {
            foreach (var entry in loaded.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (wanted.Count == 0) break;
                var flow = await PrepareFlowAsync(loaded, entry.Id, token);
                token.ThrowIfCancellationRequested();
                if (BuildAnnotationKey(title, entry, flow.Mermaid) is not { } key || !wanted.Remove(key)
                    || sourceAnnotationGroups.ContainsKey(key) || !annotationHistory.TryGetValue(key, out var annotations)) continue;

                var snapshot = new NodeAnnotations { Marked = new(annotations.Marked), GrayRoots = new(annotations.GrayRoots) };
                var (marks, gray) = await Task.Run(() => (snapshot.VisibleMarks(flow.Graph), snapshot.GrayNodes(flow.Graph)), token);
                token.ThrowIfCancellationRequested();
                changed |= SetSourceAnnotationGroup(key, flow.Graph, snapshot.Marked, snapshot.GrayRoots, marks, gray);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.TraceWarning("Source annotations could not be restored: {0}", exception.GetType().Name);
        }
        finally
        {
            if (ReferenceEquals(sourceAnnotationRestore, restore)) sourceAnnotationRestore = null;
            if (changed && !closed && generation == sourceAnnotationVersion) RefreshSourceAnnotations();
        }
    }
}
