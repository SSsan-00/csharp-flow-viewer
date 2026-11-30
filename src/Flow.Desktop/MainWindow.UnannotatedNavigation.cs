using System.Windows;
using Flow.Analysis;
using Flow.Model;
using static Flow.Desktop.UnannotatedNodeNavigation;

namespace Flow.Desktop;

public partial class MainWindow
{
    private sealed record UnannotatedEntry(string? Key, ReviewSites Sites);
    private sealed record UnannotatedDestination(MethodEntry Entry, PreparedFlow Flow, FlowNode Node);
    private readonly Dictionary<int, UnannotatedEntry> unannotatedEntries = [];
    private long annotationRevision;

    private void InvalidateUnannotatedEntry(string key)
    {
        ++annotationRevision;
        foreach (var id in unannotatedEntries.Where(item => item.Value.Key == key).Select(item => item.Key).ToArray())
            unannotatedEntries.Remove(id);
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
        if (busy || currentFile is not { } file || CurrentEntries.Count == 0) return;
        var loaded = new LoadedSource(source, razorSource, javaScriptSource, webSource);
        var title = SourceTitle.Text;
        var textLength = Editor.Document.TextLength;
        var origin = UnannotatedOrigin(file.Path, textLength, forward);
        var annotations = annotationRevision;
        var revision = diagramRevision;
        await RunOperationAsync("このファイルの未確認ノードを探しています…", FindAsync, destination =>
        {
            if (currentFile != file || revision != diagramRevision || annotations != annotationRevision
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

        async Task<UnannotatedDestination?> FindAsync(CancellationToken token)
        {
            MethodEntry? bestEntry = null;
            FlowNode? bestNode = null;
            // Roslyn nodes are anchored within their declaration. Razor graphs may refer to other
            // locations in the same file (e.g. a script emitted by a view), so do not prune those.
            var entries = loaded.CSharp is null ? loaded.Entries
                : loaded.Entries.OrderBy(entry => forward ? entry.Source.Offset : -End(entry.Source)).ToArray();
            HashSet<Position>? reviewed = null;
            if (loaded.CSharp is null)
            {
                // Page, inline handler and function diagrams can represent the same source action.
                // A mark in any representation is enough; do not jump to its uncolored duplicate.
                reviewed = [];
                foreach (var entry in entries)
                {
                    if (await ReadEntryAsync(entry, token) is not { } cached) return null;
                    reviewed.UnionWith(cached.Sites.Reviewed);
                }
            }
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                if (annotations != annotationRevision) return null;
                if (loaded.CSharp is not null)
                {
                    if (forward ? End(entry.Source) < origin.Offset : entry.Source.Offset > origin.Offset) continue;
                    if (bestNode?.Source is { } best && (forward ? entry.Source.Offset > best.Offset : End(entry.Source) < best.Offset))
                        break;
                }
                if (await ReadEntryAsync(entry, token) is not { } cached) return null;
                if (Find(cached.Sites.Candidates, origin, forward, reviewed) is not { } node) continue;
                if (bestNode is not null)
                {
                    var order = Position.For(node).CompareTo(Position.For(bestNode));
                    if ((forward ? order > 0 : order < 0) || order == 0 && EntryRank(entry).CompareTo(EntryRank(bestEntry!)) >= 0) continue;
                }
                bestEntry = entry;
                bestNode = node;
            }
            if (bestEntry is null || bestNode is null) return null;
            var selectedFlow = method?.Id == bestEntry.Id && diagram is { } displayed
                ? new PreparedFlow(displayed, mermaid) : await PrepareFlowAsync(loaded, bestEntry.Id, token);
            return new(bestEntry, selectedFlow, bestNode);
        }

        async Task<UnannotatedEntry?> ReadEntryAsync(MethodEntry entry, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (annotations != annotationRevision) return null;
            if (unannotatedEntries.TryGetValue(entry.Id, out var cached)) return cached;
            var flow = method?.Id == entry.Id && diagram is { } displayed
                ? new PreparedFlow(displayed, mermaid) : await PrepareFlowAsync(loaded, entry.Id, token);
            var key = BuildAnnotationKey(title, entry, flow.Mermaid);
            var stored = key is not null ? annotationHistory.GetValueOrDefault(key) : null;
            var snapshot = stored is null ? null : new NodeAnnotations
            {
                Marked = new(stored.Marked), GrayRoots = new(stored.GrayRoots)
            };
            var sites = await Task.Run(() => Collect(flow.Graph, file.Path, textLength, snapshot, token), token);
            if (annotations != annotationRevision) return null;
            return unannotatedEntries[entry.Id] = new(key, sites);
        }

        static int End(SourceRange source) => source.Offset + source.Length;
        static (int Length, int Offset, int Id) EntryRank(MethodEntry entry) => (entry.Source.Length, entry.Source.Offset, entry.Id);
    }
}
