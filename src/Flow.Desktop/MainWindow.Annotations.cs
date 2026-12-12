using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls.Primitives;
using Flow.Model;
using Microsoft.Win32;

namespace Flow.Desktop;

public partial class MainWindow
{
    private readonly Dictionary<string, NodeAnnotations> annotationHistory = new();
    private readonly SourceAnnotationColorizer editorAnnotations = new();
    private (FlowDiagram Graph, HashSet<string> Roots, Task<HashSet<string>> Work)? grayCalculation;
    private (FlowDiagram Graph, HashSet<string> Roots, Task<HashSet<string>> Work)? markCalculation;

    private string? AnnotationKey { get; set; }

    private void UpdateAnnotationKey()
    {
        annotationDiagramSourceVersion = sourceAnnotationVersion;
        AnnotationKey = method is { } entry && sourceReview is { } review
            ? RuntimeAnnotationKey(review.Loaded, SourceTitle.Text, entry, mermaid) : null;
    }

    private static string? BuildAnnotationKey(string title, Flow.Analysis.MethodEntry entry, string? graph)
    {
        if (graph is null) return null;
        using var timing = FlowTiming.Log.Measure("annotation-key");
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{title}\n{entry.Signature}\n{entry.Source.Offset}\n{graph}")));
    }

    private void OpenAnnotationsMenu(object sender, RoutedEventArgs args)
    {
        var menu = AnnotationsButton.ContextMenu;
        PreviousReviewMenu.IsEnabled = PreviousReview() is not null;
        menu.PlacementTarget = AnnotationsButton;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void ChangeAnnotation(JsonElement value)
    {
        if (AnnotationKey is not { } key || value.ValueKind != JsonValueKind.Object
            || !value.TryGetProperty("id", out var idValue) || idValue.GetString() is not { } id || !nodes.ContainsKey(id)
            || !value.TryGetProperty("action", out var actionValue))
            return;

        if (actionValue.GetString() is not ("mark" or "gray" or "clear")) return;
        MaterializeActiveAnnotations();
        RecordEdit(key, id, actionValue.GetString() == "clear");
        if (!annotationHistory.TryGetValue(key, out var annotations))
            annotationHistory[key] = annotations = new NodeAnnotations();

        switch (actionValue.GetString())
        {
            case "mark":
                annotations.GrayRoots.Remove(id);
                annotations.Marked.Add(id);
                break;
            case "gray":
                annotations.Marked.Remove(id);
                annotations.GrayRoots.Add(id);
                break;
            case "clear":
                annotations.Marked.Remove(id);
                annotations.GrayRoots.Remove(id);
                break;
        }
        InvalidateUnannotatedEntry(key);
        ShowAnnotations();
        SaveEditedAnnotations([id]);
    }

    private void ClearMarks(object sender, RoutedEventArgs args) => ClearAnnotations(gray: false);

    private void ClearGray(object sender, RoutedEventArgs args) => ClearAnnotations(gray: true);

    private void ClearAnnotations(bool gray)
    {
        if (AnnotationKey is not { } key) return;
        MaterializeActiveAnnotations();
        var annotations = annotationHistory.GetValueOrDefault(key) ?? new NodeAnnotations();
        var targets = gray ? annotations.GrayRoots : annotations.Marked;
        var label = gray ? "グレーアウト" : "マーク";
        if (targets.Count == 0 && (gray || !HasActiveSourceMarks()))
        {
            SetStatus($"この図に{label}はありません。");
            return;
        }
        if (MessageBox.Show(this, $"この図の{label}をすべてクリアしますか？", label + "のクリア",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        if (ClearConfirmedAnnotations(key, gray))
            SetStatus($"この図の{label}をクリアしました。");
    }

    private bool ClearConfirmedAnnotations(string key, bool gray)
    {
        if (key != AnnotationKey) return false;
        MaterializeActiveAnnotations();
        var annotations = annotationHistory.GetValueOrDefault(key) ?? new NodeAnnotations();
        var targets = gray ? annotations.GrayRoots : annotations.Marked;
        var edited = targets.ToArray();
        foreach (var id in edited) RecordEdit(key, id, clear: true);
        targets.Clear();
        InvalidateUnannotatedEntry(key);
        ShowAnnotations();
        return CommitFileState(null, edited, clearSourceMarks: !gray);
    }

    private async void ShowAnnotations()
    {
        if (diagram is not { } graph || AnnotationKey is not { } key) return;
        var sourceGeneration = annotationDiagramSourceVersion;
        var annotations = annotationHistory.GetValueOrDefault(key) ?? new NodeAnnotations();
        if (markCalculation is not { } marked || !ReferenceEquals(marked.Graph, graph)
            || !marked.Roots.SetEquals(annotations.Marked))
        {
            var snapshot = new NodeAnnotations { Marked = new HashSet<string>(annotations.Marked) };
            var work = snapshot.Marked.Count == 0 ? Task.FromResult(snapshot.Marked)
                : Task.Run(() => snapshot.VisibleMarks(graph), lifetime.Token);
            markCalculation = marked = (graph, snapshot.Marked, work);
        }
        if (grayCalculation is not { } grayed || !ReferenceEquals(grayed.Graph, graph)
            || !grayed.Roots.SetEquals(annotations.GrayRoots))
        {
            var snapshot = new NodeAnnotations { GrayRoots = new HashSet<string>(annotations.GrayRoots) };
            var work = snapshot.GrayRoots.Count == 0 ? Task.FromResult(snapshot.GrayRoots)
                : Task.Run(() => snapshot.GrayNodes(graph), lifetime.Token);
            grayCalculation = grayed = (graph, snapshot.GrayRoots, work);
        }

        HashSet<string> marks, gray;
        try
        {
            marks = await marked.Work;
            gray = await grayed.Work;
        }
        catch (OperationCanceledException) { return; }
        if (!closed && sourceGeneration == sourceAnnotationVersion
            && SetSourceAnnotationGroup(key, graph, marked.Roots, grayed.Roots, marks, gray))
            RefreshSourceAnnotations();
        if (closed || !ReferenceEquals(diagram, graph) || AnnotationKey != key
            || markCalculation?.Work != marked.Work || grayCalculation?.Work != grayed.Work) return;
        if (rendered)
            preview.Send(new { type = "annotations", marked = marks, gray, explicitMarks = marked.Roots, grayRoots = grayed.Roots });
    }

    private void ExportAnnotations(object sender, RoutedEventArgs args)
    {
        if (AnnotationKey is not { } key) return;
        var dialog = new SaveFileDialog
        {
            Filter = "JSON (*.json)|*.json", DefaultExt = ".json", FileName = "flow-annotations-v2.json"
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            ExportAnnotationsToFile(key, dialog.FileName);
            SetStatus("注釈を保存しました。");
        }
        catch (Exception error) when (StorageError(error))
        {
            SetStatus("注釈を保存できません。保存先とアクセス権を確認してください。", attention: true);
        }
    }

    private void ExportAnnotationsToFile(string key, string destination)
    {
        MaterializeActiveAnnotations();
        if (key != AnnotationKey || ActiveAnchors() is not { } current || annotationFiles is not { } files)
            throw new IOException("Missing annotation state.");
        var record = CaptureAnchors(current, annotationHistory.GetValueOrDefault(key) ?? new(), selectedNode?.Id, CompatibleViewport());
        files.Store.WriteExport(destination, JsonSerializer.SerializeToUtf8Bytes(new AnnotationExport(2, ExportFormat, record)));
    }

    private void ImportAnnotations(object sender, RoutedEventArgs args)
    {
        if (AnnotationKey is not { } key) return;
        var dialog = new OpenFileDialog { Filter = "JSON (*.json)|*.json" };
        if (dialog.ShowDialog(this) != true) return;
        ImportAnnotationsFromFile(key, dialog.FileName);
    }

    private async void ImportAnnotationsFromFile(string key, string path)
    {
        if (key != AnnotationKey || annotationFiles is not { } files || sourceReview is not { } review || method is not { } entry)
            return;
        var previous = files;
        var before = annotationHistory.ToDictionary(item => item.Key, item => new NodeAnnotations
            { Marked = new(item.Value.Marked), GrayRoots = new(item.Value.GrayRoots) });
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (ReadV2Export(bytes) is not { } imported)
            {
                SetStatus("現行形式（v2）の注釈JSONを選んでください。旧形式は読み込めません。", true);
                return;
            }
            files = files with { State = files.State.CopyForEdit(), Imports = [.. files.Imports] };
            var hash = files.Store.ArchiveOriginal(bytes);
            files.State.Originals.Add(hash);
            files.Imports.RemoveAll(item => item.Hash == hash);
            files.Imports.Add(new(hash, imported));
            annotationFiles = files;
            RegisterPendingReceipts(files);
            review.SavedRecords = null;
            review.Restored.Clear();
            review.Entries.Clear();
            InvalidateUnannotatedEntry(key);
            var revision = annotationRevision;
            var displayed = diagramRevision;
            var selection = (Editor.CaretOffset, Editor.SelectionStart, Editor.SelectionLength, selectedNode, viewportInteraction);
            // Commit the imported roots and receipts together after the current file aggregate has published.
            var result = await ReadReviewSnapshotAsync(review, revision, review.RevisionToken);
            if (result is null || closed || !ReferenceEquals(sourceReview, review) || displayed != diagramRevision || revision != annotationRevision) return;
            var restored = selection == (Editor.CaretOffset, Editor.SelectionStart, Editor.SelectionLength, selectedNode, viewportInteraction)
                ? review.Restored.GetValueOrDefault(entry.Id)?.Imported.GetValueOrDefault(hash) : null;
            if (fileStatePath is not null && !CommitFileState(restored))
            {
                annotationFiles = previous;
                annotationHistory.Clear();
                foreach (var (diagram, roots) in before) annotationHistory.Add(diagram, roots);
                review.SavedRecords = null;
                review.Entries.Clear();
                review.Restored.Clear();
                sourceAnnotationGroups.Clear();
                RefreshSourceAnnotations();
                InvalidateUnannotatedEntry(key);
                ShowAnnotations();
                SetStatus("注釈を確定できません。元の記録を保持しました。保存先を確認して、もう一度読み込んでください。", true);
                return;
            }
            if (restored is not null) ApplyRestoredView(restored);
            var results = (annotationFiles?.State ?? files.State).Receipts.Values.Where(item => item.OriginalHash == hash)
                .GroupBy(item => item.Disposition).Select(group => $"{DispositionLabel(group.Key)} {group.Count()}");
            var summary = string.Join(" / ", results.DefaultIfEmpty("明示根・選択の記録なし"));
            SetStatus("注釈の読込結果　" + summary + (result.Failure is null ? "" : "。解析できなかった図は再試行してください。"),
                attention: result.Failure is not null);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (StorageError(error))
        {
            if (!closed && ReferenceEquals(sourceReview, review)) SaveFileState();
            SetStatus("注釈の JSON を読み込めません。ファイルを確認してください。", attention: true);
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceWarning("Annotation import could not resolve the diagram: {0}", error.GetType().Name);
            if (!closed && ReferenceEquals(sourceReview, review))
                SetStatus("解析が完了しなかったため、注釈の読込を保留しました。もう一度お試しください。", true);
        }
    }
}
