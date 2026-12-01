using System.Windows;
using Flow.Analysis;
using Flow.Model;
using static Flow.Desktop.UnannotatedNodeNavigation;

namespace Flow.Desktop;

public partial class MainWindow
{
    private sealed record UnannotatedEntry(string? Key, ReviewSites Sites);
    private sealed record UnannotatedDestination(MethodEntry Entry, PreparedFlow Flow, FlowNode Node);
    private long annotationRevision;

    private void InvalidateUnannotatedEntry(string key)
    {
        ++annotationRevision;
        if (sourceReview is not { } review) return;
        foreach (var id in review.Entries.Where(item => item.Value.Key == key).Select(item => item.Key).ToArray())
            review.Entries.Remove(id);
        review.InvalidateSnapshot();
        UpdateDiagramReviewCount();
        UpdateReviewCoverage(review);
    }

    private Position UnannotatedOrigin(string file, int textLength, bool forward)
    {
        if (selectedNode is { } node && HasAnchor(node, file, textLength) && node.Source is { } range
            && Editor.SelectionStart == range.Offset && Editor.SelectionLength == range.Length)
            return Position.For(node);
        return new(Editor.CaretOffset, forward ? int.MinValue : int.MaxValue, default, "");
    }

    private async void JumpUnannotated(object sender, RoutedEventArgs args) =>
        await JumpUnannotatedAsync(sender == NextUnannotatedButton);

    private async Task JumpUnannotatedAsync(bool forward)
    {
        if (busy || sourceReview is not { } review || review.Loaded.Entries.Count == 0) return;
        var (file, loaded, textLength) = (review.File, review.Loaded, review.TextLength);
        var origin = UnannotatedOrigin(file.Path, textLength, forward);
        var annotations = annotationRevision;
        var revision = diagramRevision;
        await RunOperationAsync("このファイルの未確認ノードを探しています…", FindAsync, destination =>
        {
            if (!ReferenceEquals(sourceReview, review) || revision != diagramRevision || annotations != annotationRevision
                || origin != UnannotatedOrigin(file.Path, textLength, forward))
            {
                SetStatus("位置または注釈が変わりました。もう一度移動してください。");
                return;
            }
            if (destination is not { } found)
            {
                SetStatus(forward ? "この先に未確認ノードはありません。" : "この前に未確認ノードはありません。");
                return;
            }
            if (method?.Id != found.Entry.Id)
                ApplyPreparedEntry(file, new(loaded, found.Entry, found.Flow));
            JumpToPreviewNode(nodes[found.Node.Id], navigateSource: true, keepList: true);
            SetStatus($"未確認ノードへ移動しました（L{found.Node.Source!.Line}）。");
        }, timing: "unannotated-node");

        async Task<UnannotatedDestination?> FindAsync(CancellationToken waiting)
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(waiting, review.RevisionToken);
            try { return await FindCurrentAsync(attempt.Token); }
            catch (OperationCanceledException) when (!waiting.IsCancellationRequested && attempt.IsCancellationRequested)
            {
                return null; // The existing apply guard reports the file/revision change without moving the caret.
            }
        }

        async Task<UnannotatedDestination?> FindCurrentAsync(CancellationToken token)
        {
            if (loaded.CSharp is null)
            {
                // Equal Razor/JS source positions in different diagrams share the same reviewed status.
                var result = await ReadReviewSnapshotAsync(review, annotations, token);
                if (result is null) return null;
                if (result.Failure is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
                if (FindTarget(result.Snapshot.Targets, origin, forward) is not { } target) return null;
                var entry = review.EntriesById[target.EntryId];
                var flow = await FlowForEntryAsync(entry, token);
                token.ThrowIfCancellationRequested();
                if (annotations != annotationRevision || revision != diagramRevision || !ReferenceEquals(sourceReview, review))
                    return null;
                var node = method?.Id == entry.Id && ReferenceEquals(diagram, flow.Graph)
                    ? nodes.GetValueOrDefault(target.NodeId)
                    : flow.Graph.Nodes.FirstOrDefault(node => node.Id == target.NodeId);
                if (node is null || !HasAnchor(node, file.Path, textLength) || Position.For(node) != target.Position)
                    throw new InvalidOperationException("The review target no longer matches the prepared diagram.");
                return new(entry, flow, node);
            }

            MethodEntry? bestEntry = null;
            FlowNode? bestNode = null;
            // Roslyn nodes are anchored within their declaration, so this path can prune cold graphs.
            var entries = forward ? review.ForwardEntries : review.BackwardEntries;
            var traversed = 0;
            foreach (var entry in entries)
            {
                traversed++;
                token.ThrowIfCancellationRequested();
                if (annotations != annotationRevision) return null;
                if (forward ? End(entry.Source) < origin.Offset : entry.Source.Offset > origin.Offset) continue;
                if (bestNode?.Source is { } best && (forward ? entry.Source.Offset > best.Offset : End(entry.Source) < best.Offset))
                    break;
                var cached = await ReadReviewEntryAsync(review, entry, token);
                if (annotations != annotationRevision) return null;
                if (Find(cached.Sites.Candidates, origin, forward) is not { } node) continue;
                if (bestNode is not null)
                {
                    var order = Position.For(node).CompareTo(Position.For(bestNode));
                    if ((forward ? order > 0 : order < 0) || order == 0 && EntryRank(entry).CompareTo(EntryRank(bestEntry!)) >= 0) continue;
                }
                bestEntry = entry;
                bestNode = node;
            }
            FlowTiming.Log.Count("csharp-navigation-entry-visit", traversed);
            if (bestEntry is null || bestNode is null) return null;
            return new(bestEntry, await FlowForEntryAsync(bestEntry, token), bestNode);
        }

        async Task<PreparedFlow> FlowForEntryAsync(MethodEntry entry, CancellationToken token)
        {
            using var timing = FlowTiming.Log.Measure("jump-prepare-diagram");
            return method?.Id == entry.Id && diagram is { } displayed
                ? new PreparedFlow(displayed, mermaid) : await PrepareFlowAsync(loaded, entry.Id, token);
        }

        static (int Length, int Offset, int Id) EntryRank(MethodEntry entry) => (entry.Source.Length, entry.Source.Offset, entry.Id);
    }

    private static int End(SourceRange source) => source.Offset + source.Length;
}
