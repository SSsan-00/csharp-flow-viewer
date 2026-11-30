using Flow.Analysis;
using Flow.Model;
using static Flow.Desktop.UnannotatedNodeNavigation;

namespace Flow.Desktop;

public partial class MainWindow
{
    private sealed class SourceReview
    {
        private readonly CancellationTokenSource cancellation;
        public ProjectFile File { get; }
        public LoadedSource Loaded { get; }
        public int TextLength { get; }
        public Dictionary<int, UnannotatedEntry> Entries { get; } = [];
        public Dictionary<int, Task<UnannotatedEntry>> Pending { get; } = [];
        public bool Updating { get; set; }
        public bool PaintPending { get; set; }
        public CancellationToken Token { get; }
        public HashSet<string> SavedPaintKeys { get; }

        public SourceReview(ProjectFile file, LoadedSource loaded, int textLength, CancellationToken lifetime, HashSet<string> savedPaintKeys)
        {
            File = file;
            Loaded = loaded;
            TextLength = textLength;
            SavedPaintKeys = savedPaintKeys;
            cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            Token = cancellation.Token;
        }

        public void Cancel()
        {
            cancellation.Cancel();
            cancellation.Dispose();
        }
    }

    private SourceReview? sourceReview;

    private void ResetSourceReview()
    {
        sourceReview?.Cancel();
        sourceReview = null;
        ShowReviewCoverage("確認済み —", "ソースファイルを開くと確認済みノードの割合を表示します。");
    }

    private void StartSourceReview(ProjectFile file, LoadedSource loaded)
    {
        var savedPaintKeys = annotationHistory.Where(item => item.Value.Marked.Count > 0 || item.Value.GrayRoots.Count > 0)
            .Select(item => item.Key).ToHashSet();
        sourceReview = new(file, loaded, Editor.Document.TextLength, lifetime.Token, savedPaintKeys);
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
                if (review.Loaded.Entries.Count > 0)
                    ShowReviewCoverage("確認済み 集計中…", "このファイルの対象ノードと注釈を確認しています。");
                var revision = annotationRevision;
                var statuses = new List<ReviewSites>(review.Loaded.Entries.Count);
                var partial = review.Loaded.Notices.Any(IsPartial);
                foreach (var entry in review.Loaded.Entries)
                {
                    try { statuses.Add((await ReadReviewEntryAsync(review, entry, token)).Sites); }
                    catch (Exception failure) when (!token.IsCancellationRequested)
                    {
                        partial = true;
                        System.Diagnostics.Trace.TraceWarning("Review coverage could not evaluate a diagram: {0}", failure.GetType().Name);
                    }
                }
                var coverage = await Task.Run(() => Summarize(statuses, partial, token), token);
                token.ThrowIfCancellationRequested();
                if (revision != annotationRevision) continue;
                var breakdown = $"マーク {coverage.Marked:N0} / グレーアウト {coverage.Gray:N0} / 未確認 {coverage.Total - coverage.Reviewed:N0}。";
                var detail = breakdown + "\nこのファイル内の注釈対象ノードを数え、同じ処理の重複は除きます。";
                var ratio = coverage.Percent is int percent
                    ? percent == 0 && coverage.Reviewed != 0 ? "<1%" : $"{percent}%"
                    : "参考";
                var label = coverage.Total == 0 ? (coverage.Partial ? "確認済み 未確定" : "確認済み 対象なし")
                    : $"確認済み {coverage.Reviewed:N0}/{coverage.Total:N0} · {ratio}";
                if (coverage.Partial) detail += "\n部分解析のため、解析できた範囲のみです。";
                ShowReviewCoverage(label, detail);
                break;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            review.Updating = false;
            PaintReviewedSource(review);
        }
    }

    private void PaintReviewedSource(SourceReview review)
    {
        if (closed || !ReferenceEquals(sourceReview, review) || !review.PaintPending) return;
        review.PaintPending = false;
        RefreshSourceAnnotations();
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
            review.Pending.Add(entry.Id, work = AnalyzeReviewEntryAsync(review, entry));
        try { return await work.WaitAsync(waiting); }
        finally
        {
            if (work.IsCompleted && review.Pending.TryGetValue(entry.Id, out var current) && ReferenceEquals(work, current))
                review.Pending.Remove(entry.Id);
        }
    }

    private async Task<UnannotatedEntry> AnalyzeReviewEntryAsync(SourceReview review, MethodEntry entry)
    {
        var token = review.Token;
        var flow = method?.Id == entry.Id && annotationDiagramSourceVersion == sourceAnnotationVersion && diagram is { } displayed
            ? new PreparedFlow(displayed, mermaid) : await PrepareFlowAsync(review.Loaded, entry.Id, token);
        token.ThrowIfCancellationRequested();
        var key = BuildAnnotationKey(review.File.Label, entry, flow.Mermaid);
        while (true)
        {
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
            if (key is not null)
            {
                if (!AnnotationRootsMatch(key, snapshot.Marked, snapshot.GrayRoots)) continue;
                review.PaintPending |= SetSourceAnnotationGroup(key, flow.Graph, snapshot.Marked, snapshot.GrayRoots, marks, gray);
                if (review.SavedPaintKeys.Remove(key) && review.SavedPaintKeys.Count == 0) PaintReviewedSource(review);
            }
            return review.Entries[entry.Id] = new(key, sites);
        }
    }
}
