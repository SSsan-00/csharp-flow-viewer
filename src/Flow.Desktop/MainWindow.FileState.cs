using System.IO;
using System.Text.Json;
using Flow.Analysis;
using Flow.Model;

namespace Flow.Desktop;

public partial class MainWindow
{
    private static readonly string FileStatesDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "csharp-flow-viewer", "file-states");
    private string? fileStatePath;
    private PreviewViewport? viewport;

    private void ApplyFileState(string statePath, FileViewState? state, OpenedAnnotations? opened)
    {
        fileStatePath = statePath;
        annotationFiles = opened;
        // Benchmarks and in-memory reloads may supply an exact-v1 snapshot without a file.
        // Durable v2 state is restored by the entry producer after context validation.
        if (state is not null && project is null && opened?.View is null)
            foreach (var (key, annotations) in state.Annotations)
                if (annotations is { Marked: { } marked, GrayRoots: { } roots }
                    && !marked.Any(string.IsNullOrEmpty) && !roots.Any(string.IsNullOrEmpty))
                    annotationHistory[key] = annotations;
    }

    private string GetFileStatePath(ProjectFile file)
    {
        var options = project!.Options;
        return Path.Combine(FileStatesDirectory,
            FileViewState.Key(Path.GetFullPath(path!).ToUpperInvariant(), Path.GetFullPath(file.Path).ToUpperInvariant(),
                options.Configuration, options.TargetFramework) + ".json");
    }

    private static OpenedAnnotations? ReadFileAnnotations(string statePath)
    {
        try
        {
            return OpenAnnotationFiles(statePath);
        }
        catch (Exception error) when (StorageError(error))
        {
            return null;
        }
    }

    private bool SaveFileState() => CommitFileState(null);

    private bool CommitFileState(RestoredView? importedView, IReadOnlyCollection<string>? explicitTargets = null)
    {
        if (fileStatePath is null || !HasSource || annotationFiles is not { } files) return false;
        try
        {
            var next = files.State.CopyForEdit();
            var view = CaptureFileState() with { Annotations = [], Node = null, Viewport = null };
            var active = next.ActiveDiagram;
            var legacyView = files.LegacyViewHash;
            var savedViewport = false;
            // If a close or reload races with restore, keep the committed anchor selection
            // and roots. An explicit edit materializes the current entry before it is saved.
            if (method is { } entry && AnnotationKey is { } key && sourceReview is { } review
                && (review.Restored.ContainsKey(entry.Id) || !MayHaveSavedAnnotations(files, entry, review))
                && ActiveAnchors() is { } current)
            {
                active = LocalRecordId(current);
                legacyView = null;
                var capture = CaptureAnchors(current, annotationHistory.GetValueOrDefault(key) ?? new(),
                    importedView is null ? selectedNode?.Id : importedView.Node,
                    importedView is null ? CompatibleViewport() : importedView.Viewport);
                ReplaceLocalDiagram(next, active, capture, review.Restored.GetValueOrDefault(entry.Id)?.LocalHold);
                if (explicitTargets is not null)
                    UpdateRazorEditEvidence(next, active, current, capture, explicitTargets);
                savedViewport = current.Scope.Complete && !capture.Partial && capture.Viewport is not null;
            }
            if (method is null) (active, legacyView) = (null, null);
            if (next.ActiveDiagram is { } previous && previous != active && next.Diagrams[previous] is
                { Marked.Length: 0, GrayRoots.Length: 0, Selected: null } old
                && (old.Viewport is null || previous == sourceReview?.CompatibleViewportRecord))
            {
                next.Diagrams.Remove(previous);
                next.RazorEdits.Remove(previous);
            }
            using var timing = FlowTiming.Log.Measure("annotation-migration-save");
            var committed = files.Store.Commit(next with { ActiveDiagram = active, View = view, LegacyViewHash = legacyView });
            annotationFiles = files with { State = committed, LegacyViewHash = legacyView };
            if (explicitTargets is not null && sourceReview is { } updated) updated.SavedRecords = null;
            if (savedViewport && sourceReview is { } showing) showing.CompatibleViewportRecord = active;
            return true;
        }
        catch (Exception error) when (StorageError(error))
        {
            SetStatus("ファイルの表示状態を保存できません。", attention: true);
            return false;
        }
    }

    private void UpdateRazorEditEvidence(PersistedAnnotationState next, string recordId,
        PreparedAnnotationDiagram current, AnchoredDiagramState capture, IReadOnlyCollection<string> explicitTargets)
    {
        next.RazorEdits.Remove(recordId, out var previousProof);
        if (ActiveRazorProofReason() is not { } reason || next.Diagrams.GetValueOrDefault(recordId) != capture)
            return;
        var prior = annotationFiles?.State.Diagrams.GetValueOrDefault(recordId);
        var retainPrior = prior is not null && previousProof?.Verifies(recordId, prior, next.Revision,
            reason, razorProofAnalyzer) == true;
        var marks = retainPrior ? previousProof!.Marked.ToHashSet(StringComparer.Ordinal) : new HashSet<string>(StringComparer.Ordinal);
        var gray = retainPrior ? previousProof!.Gray.ToHashSet(StringComparer.Ordinal) : new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in explicitTargets)
        {
            marks.Remove(id);
            gray.Remove(id);
            if (current.AnchorFor(id) is null) continue;
            if (capture.Marked.Contains(id, StringComparer.Ordinal)) marks.Add(id);
            if (capture.GrayRoots.Contains(id, StringComparer.Ordinal)) gray.Add(id);
        }
        marks.IntersectWith(capture.Marked);
        gray.IntersectWith(capture.GrayRoots);
        if (RazorEditEvidence.Capture(recordId, capture, checked(next.Revision + 1),
            reason, razorProofAnalyzer, marks, gray) is { } proof)
            next.RazorEdits.Add(recordId, proof);
    }

    private FileViewState CaptureFileState()
    {
        var caret = Editor.TextArea.Caret;
        return new FileViewState(1, method is { } entry ? FileViewState.Key(entry.Signature) : null,
            method?.Source.Line ?? 0, caret.Line, caret.Column, Editor.VerticalOffset,
            AnnotationKey, selectedNode?.Id, viewport, annotationHistory)
        {
            SourceFolds = SavedSourceFolds()
        };
    }

    private static MethodEntry? FindSavedMethod(IReadOnlyList<MethodEntry> methods, FileViewState state)
    {
        if (state.Method is null) return null;
        var entries = methods.Where(entry => FileViewState.Key(entry.Signature) == state.Method).ToArray();
        return entries.Length == 1 ? entries[0] : entries.FirstOrDefault(entry => entry.Source.Line == state.MethodLine);
    }

    private void RestoreFileState(FileViewState state)
    {
        if (state.SourceLine > 0)
        {
            var line = Editor.Document.GetLineByNumber(Math.Min(state.SourceLine, Editor.LineCount));
            var offset = line.Offset + Math.Clamp(state.SourceColumn, 1, line.Length + 1) - 1;
            NavigateSource(new SourceRange(offset, 0, line.LineNumber));
            Editor.UpdateLayout();
            if (double.IsFinite(state.SourceScroll) && state.SourceScroll >= 0)
                Editor.ScrollToVerticalOffset(state.SourceScroll);
        }

        if (AnnotationKey is not { } key) return;
        if (annotationFiles is { } files && (files.State.ActiveDiagram is not null || files.LegacyViewHash is not null))
            RestoreAnchoredViewAsync();
        else if (project is null && state.Diagram == key && annotationFiles?.State.View is null)
        {
            viewport = state.Viewport is { IsValid: true } saved ? saved : null;
            if (state.Node is { } id && nodes.TryGetValue(id, out var node))
                SelectNode(node, navigateSource: false);
        }
    }

    private async void RestoreAnchoredViewAsync()
    {
        if (sourceReview is not { } review || method is not { } entry) return;
        var revision = diagramRevision;
        var annotations = annotationRevision;
        var caret = (Editor.CaretOffset, Editor.SelectionStart, Editor.SelectionLength, selectedNode, viewportInteraction);
        try { await ReadReviewEntryAsync(review, entry, review.RevisionToken); }
        catch (OperationCanceledException) { return; }
        catch (Exception error) { System.Diagnostics.Trace.TraceWarning("Annotation view: {0}", error.GetType().Name); return; }
        if (closed || !ReferenceEquals(sourceReview, review) || revision != diagramRevision || annotations != annotationRevision
            || caret != (Editor.CaretOffset, Editor.SelectionStart, Editor.SelectionLength, selectedNode, viewportInteraction)) return;
        ApplyRestoredView(review.Restored.GetValueOrDefault(entry.Id)?.View);
    }

    private void ApplyRestoredView(RestoredView? restored)
    {
        viewport = restored?.Viewport;
        if (restored?.Node is { } id && nodes.TryGetValue(id, out var node))
        {
            SelectNode(node, navigateSource: false);
            selectingFromSource = true;
            try
            {
                NodesBox.SelectedItem = node;
                if (showList) NodesBox.ScrollIntoView(node);
            }
            finally { selectingFromSource = false; }
            pendingNodeCenter = viewport is null;
        }
        else fitAfterRender = viewport is null;
        // Rendering may already have begun while the old graph was replayed.
        if (ready) RequestRender();
    }

    private PreviewViewport? CompatibleViewport() => diagram is { } graph && renderedLayout is { } actual
        && actual != (UseLargeLayout(graph) ? "large" : "mermaid") ? null : viewport;
}
