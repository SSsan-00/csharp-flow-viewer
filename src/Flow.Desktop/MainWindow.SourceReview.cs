using System.Diagnostics;
using Flow.Analysis;
using Flow.Model;
using static Flow.Desktop.UnannotatedNodeNavigation;

namespace Flow.Desktop;

public partial class MainWindow
{
    private sealed record ReviewSnapshotWork(long Revision, Task<ReviewSnapshotResult?> Task);
    private sealed record ReviewSnapshotResult(ReviewSnapshot Snapshot, Exception? Failure);

    private sealed class SourceReview
    {
        private readonly CancellationTokenSource cancellation;
        private CancellationTokenSource revisionCancellation;
        public CancellationToken RevisionToken => revisionCancellation.Token;
        public bool IncompleteCoverage { get; set; }
        public ProjectFile File { get; }
        public LoadedSource Loaded { get; }
        public int TextLength { get; }
        private string? sourceMarkInputHash;
        public string SourceMarkInputHash => sourceMarkInputHash ??= AnnotationMatcher.InputHash(Loaded.Text);
        public Dictionary<int, UnannotatedEntry> Entries { get; } = [];
        public Dictionary<int, Task<UnannotatedEntry>> Pending { get; } = [];
        public ReviewSnapshotWork? Snapshot { get; set; }
        public Dictionary<int, MethodEntry> EntriesById { get; }
        public MethodEntry[] ForwardEntries { get; }
        public MethodEntry[] BackwardEntries { get; }
        public bool Updating { get; set; }
        public bool PaintPending { get; set; }
        public CancellationToken Token { get; }
        public HashSet<string> SavedPaintKeys { get; }
        public Dictionary<int, ProjectedEntry> Restored { get; } = [];
        public SavedRecords? SavedRecords { get; set; }
        public string? CompatibleViewportRecord { get; set; }

        public SourceReview(ProjectFile file, LoadedSource loaded, int textLength, CancellationToken lifetime, HashSet<string> savedPaintKeys)
        {
            File = file;
            Loaded = loaded;
            TextLength = textLength;
            EntriesById = loaded.CSharp is null ? loaded.Entries.ToDictionary(entry => entry.Id) : [];
            ForwardEntries = loaded.CSharp is null ? [] : loaded.Entries.OrderBy(entry => entry.Source.Offset).ToArray();
            BackwardEntries = loaded.CSharp is null ? [] : loaded.Entries.OrderByDescending(entry => End(entry.Source)).ToArray();
            SavedPaintKeys = savedPaintKeys;
            cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            Token = cancellation.Token;
            revisionCancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        }

        public void InvalidateSnapshot()
        {
            var old = revisionCancellation;
            revisionCancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
            Snapshot = null;
            old.Cancel();
            old.Dispose();
        }

        public void Cancel()
        {
            cancellation.Cancel();
            revisionCancellation.Dispose();
            cancellation.Dispose();
        }
    }

    private SourceReview? sourceReview;

    private void ResetSourceReview()
    {
        var previous = sourceReview;
        sourceReview = null;
        previous?.Cancel();
        UpdateDiagramReviewCount();
        ShowReviewCoverage("確認済み —", "ソースファイルを開くと確認済みノードの割合を表示します。");
    }

    private void StartSourceReview(ProjectFile file, LoadedSource loaded)
    {
        var savedPaintKeys = annotationHistory.Where(item => item.Value.Marked.Count > 0 || item.Value.GrayRoots.Count > 0)
            .Select(item => item.Key).ToHashSet();
        sourceReview = new(file, loaded, Editor.Document.TextLength, lifetime.Token, savedPaintKeys);
        if (annotationFiles?.State.SourceMarks.Count > 0) RefreshSourceAnnotations();
        UpdateReviewCoverage(sourceReview);
    }

    private async void UpdateReviewCoverage(SourceReview review)
    {
        if (review.Updating) return;
        review.Updating = true;
        var token = review.Token;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var revision = annotationRevision;
                var result = await ReadReviewSnapshotAsync(review, revision, token);
                token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(sourceReview, review)) return;
                if (result is null || revision != annotationRevision) continue;
                break;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { review.Updating = false; }
    }

    private void PublishCoverage(ReviewCoverage coverage)
    {
        var breakdown = $"マーク {coverage.Marked:N0} / グレーアウト {coverage.Gray:N0} / 未確認 {coverage.Total - coverage.Reviewed:N0}。";
        var detail = breakdown + "\nこのファイル内の注釈対象ノードを数え、同じ処理の重複は除きます。";
        var ratio = coverage.Percent is int percent
            ? percent == 0 && coverage.Reviewed != 0 ? "<1%" : $"{percent}%"
            : "参考";
        var label = coverage.Total == 0 ? (coverage.Partial ? "確認済み 未確定" : "確認済み 対象なし")
            : $"確認済み {coverage.Reviewed:N0}/{coverage.Total:N0} · {ratio}";
        if (coverage.Partial) detail += "\n部分解析のため、解析できた範囲のみです。";
        ShowReviewCoverage(label, detail);
    }

    private async Task<ReviewSnapshotResult?> ReadReviewSnapshotAsync(SourceReview review, long revision, CancellationToken waiting)
    {
        waiting.ThrowIfCancellationRequested();
        review.Token.ThrowIfCancellationRequested();
        if (!ReferenceEquals(sourceReview, review) || revision != annotationRevision) return null;
        if (review.Snapshot is not { } work || work.Revision != revision)
            review.Snapshot = work = new(revision, BuildReviewSnapshotAsync(review, revision));
        try
        {
            var result = await work.Task.WaitAsync(waiting);
            // Actual analyzer failures may be shown as incomplete coverage, but another jump must retry.
            if ((result is null || result.Failure is not null) && ReferenceEquals(review.Snapshot, work)) review.Snapshot = null;
            waiting.ThrowIfCancellationRequested();
            return ReferenceEquals(sourceReview, review) && revision == annotationRevision ? result : null;
        }
        catch (OperationCanceledException) when (!waiting.IsCancellationRequested && !review.Token.IsCancellationRequested
            && revision != annotationRevision)
        {
            return null; // The aggregate was superseded, not the entry shared with the replacement revision.
        }
        finally
        {
            if ((work.Task.IsFaulted || work.Task.IsCanceled) && ReferenceEquals(review.Snapshot, work))
                review.Snapshot = null;
        }
    }

    private async Task<ReviewSnapshotResult?> BuildReviewSnapshotAsync(SourceReview review, long revision)
    {
        var token = review.RevisionToken;
        if (review.Loaded.Entries.Count > 0)
            ShowReviewCoverage("確認済み 集計中…", "このファイルの対象ノードと注釈を確認しています。");
        var started = Stopwatch.GetTimestamp();
        var entries = new List<ReviewEntry>(review.Loaded.Entries.Count);
        Exception? firstFailure = null;
        foreach (var entry in review.Loaded.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (revision != annotationRevision || !ReferenceEquals(sourceReview, review)) return null;
            try { entries.Add(new(entry.Id, entry.Source, (await ReadReviewEntryAsync(review, entry, token)).Sites)); }
            catch (Exception failure) when (!token.IsCancellationRequested)
            {
                firstFailure ??= failure;
                Trace.TraceWarning("Review coverage could not evaluate a diagram: {0}", failure.GetType().Name);
            }
        }
        if (revision != annotationRevision || !ReferenceEquals(sourceReview, review)) return null;
        var partial = firstFailure is not null || review.Loaded.Notices.Any(IsPartial);
        var snapshot = await Task.Run(() => BuildSnapshot(entries, partial, review.Loaded.CSharp is null, token), token);
        token.ThrowIfCancellationRequested();
        if (revision != annotationRevision || !ReferenceEquals(sourceReview, review)) return null;
        FlowTiming.Log.Record("source-review-snapshot", started, version);
        // Publish here, not in the coverage waiter: navigation may be the only consumer after a failed build.
        review.IncompleteCoverage = firstFailure is not null;
        if (review.IncompleteCoverage) review.Snapshot = null;
        PublishCoverage(snapshot.Coverage);
        PaintReviewedSource(review);
        return new(snapshot, firstFailure);
    }

    private void PaintReviewedSource(SourceReview review)
    {
        if (closed || !ReferenceEquals(sourceReview, review) || !review.PaintPending) return;
        review.PaintPending = false;
        RefreshSourceAnnotations();
    }

    private async void UpdateDiagramReviewCount()
    {
        if (sourceReview is not { } review || method is not { } active || diagram is not { } graph
            || annotationDiagramSourceVersion != sourceAnnotationVersion)
        {
            DiagramReviewLabel.Visibility = System.Windows.Visibility.Collapsed;
            return;
        }

        DiagramReviewLabel.Visibility = System.Windows.Visibility.Visible;
        if (review.Entries.TryGetValue(active.Id, out var cached))
        {
            PublishDiagramReviewCount(cached);
            return;
        }
        DiagramReviewLabel.Text = "確認済み 集計中…";
        var token = review.RevisionToken;
        try
        {
            // The shared entry producer publishes success, including retries by a different consumer.
            await ReadReviewEntryAsync(review, active, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!closed && !token.IsCancellationRequested && ReferenceEquals(diagram, graph)
                && method?.Id == active.Id && ReferenceEquals(sourceReview, review) && !review.Entries.ContainsKey(active.Id))
                DiagramReviewLabel.Text = "確認済み 未確定";
            Trace.TraceWarning("Diagram review count unavailable: {0}", error.GetType().Name);
        }
    }

    private void PublishDiagramReviewCount(UnannotatedEntry entry)
    {
        var sites = entry.Sites;
        DiagramReviewLabel.Text = entry.Key != AnnotationKey ? "確認済み 未確定"
            : $"確認済み {sites.Reviewed.Count:N0}/{sites.Total:N0}" + (sites.Partial ? "（参考）" : "");
    }

    private void ShowReviewCoverage(string text, string detail)
    {
        SourceReviewLabel.Text = text;
        SourceReviewLabel.ToolTip = detail;
        System.Windows.Automation.AutomationProperties.SetName(SourceReviewLabel, $"{text}。{detail}");
    }

    private async Task<UnannotatedEntry> ReadReviewEntryAsync(SourceReview review, MethodEntry entry, CancellationToken waiting)
    {
        waiting.ThrowIfCancellationRequested();
        review.Token.ThrowIfCancellationRequested();
        if (review.Entries.TryGetValue(entry.Id, out var cached)) return cached;
        if (!review.Pending.TryGetValue(entry.Id, out var work))
        {
            work = AnalyzeReviewEntryAsync(review, entry);
            if (!work.IsCompleted) review.Pending.Add(entry.Id, work);
        }
        return await work.WaitAsync(waiting);
    }

    private async Task<UnannotatedEntry> AnalyzeReviewEntryAsync(SourceReview review, MethodEntry entry)
    {
        try
        {
            var token = review.Token;
            var flow = method?.Id == entry.Id && annotationDiagramSourceVersion == sourceAnnotationVersion && diagram is { } displayed
                ? new PreparedFlow(displayed, mermaid) : await PrepareFlowAsync(review.Loaded, entry.Id, token);
            token.ThrowIfCancellationRequested();
            var key = RuntimeAnnotationKey(review.Loaded, review.File.Label, entry, flow.Mermaid);
            while (true)
            {
                var revision = annotationRevision;
                if (key is not null) await RestoreReviewAnnotationsAsync(review, entry, flow, key);
                token.ThrowIfCancellationRequested();
                var stored = key is not null ? annotationHistory.GetValueOrDefault(key) : null;
                var snapshot = stored is null ? new NodeAnnotations()
                    : new NodeAnnotations { Marked = new(stored.Marked), GrayRoots = new(stored.GrayRoots) };
                var (sites, marks, gray) = await Task.Run(() =>
                {
                    var visible = snapshot.VisibleMarks(flow.Graph);
                    var grayed = snapshot.GrayNodes(flow.Graph);
                    var result = Collect(flow.Graph, review.File.Path, review.TextLength, snapshot.Marked, visible, grayed, token);
                    return (result, visible, grayed);
                }, token);
                token.ThrowIfCancellationRequested();
                // An import can add evidence while this shared producer is collecting an
                // unmarked entry. Equal raw root sets do not establish the evidence is current.
                if (revision != annotationRevision) continue;
                if (key is not null)
                {
                    if (!AnnotationRootsMatch(key, snapshot.Marked, snapshot.GrayRoots)) continue;
                    review.PaintPending |= SetSourceAnnotationGroup(key, flow.Graph, snapshot.Marked, snapshot.GrayRoots, marks, gray);
                    if (review.SavedPaintKeys.Remove(key) && review.SavedPaintKeys.Count == 0
                        || review.PaintPending && review.Restored.ContainsKey(entry.Id)) PaintReviewedSource(review);
                }
                var result = review.Entries[entry.Id] = new(key, sites);
                if (!closed && ReferenceEquals(sourceReview, review) && method?.Id == entry.Id
                    && annotationDiagramSourceVersion == sourceAnnotationVersion)
                {
                    // If this producer set the ranges first, ShowAnnotations sees identical roots and skips its redraw.
                    PaintReviewedSource(review);
                    PublishDiagramReviewCount(result);
                }
                // C# navigation can recover an entry without requesting the file-wide index.
                if (review.Loaded.CSharp is not null && review.IncompleteCoverage && review.Snapshot is null)
                    UpdateReviewCoverage(review);
                return result;
            }
        }
        finally { review.Pending.Remove(entry.Id); }
    }
}
