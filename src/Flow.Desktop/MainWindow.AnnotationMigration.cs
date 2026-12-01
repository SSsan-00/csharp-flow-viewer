using System.IO;
using System.Text.Json;
using Flow.Analysis;
using Flow.Model;

namespace Flow.Desktop;

public partial class MainWindow
{
    private sealed record AnnotationExport(int Version, string Format, AnchoredDiagramState Diagram);
    private const string ExportFormat = "flow-annotation-export";
    private sealed record ImportedDiagram(string Hash, AnchoredDiagramState State);
    private sealed record OpenedAnnotations(AnnotationStateStore Store, PersistedAnnotationState State,
        List<LegacyAnnotationRecord> Legacy, List<ImportedDiagram> Imports, FileViewState? View,
        string? LegacyViewHash, bool Unreadable, FileViewState? LegacyView = null);
    private sealed record CandidateDecision(string? Original, string Diagram, AnnotationDecision Decision, bool Current);
    private sealed record RestoredView(string? Node, PreviewViewport? Viewport);
    private sealed record Projection(PreparedAnnotationDiagram Current, List<CandidateDecision> Decisions,
        RestoredView? View, IReadOnlyList<LegacyAnnotationReview> LegacyReviews,
        Dictionary<string, RestoredView> ImportedViews);
    private sealed record SavedRecords(ILookup<AnnotationOwner, KeyValuePair<string, AnchoredDiagramState>> Local,
        ILookup<AnnotationOwner, ImportedDiagram> Imported, LegacyAnnotationRecord[] Legacy);

    private OpenedAnnotations? annotationFiles;
    private PreparedAnnotationDiagram? activeAnchors;
    private bool fitAfterRender;
    private long viewportInteraction;

    private static string DispositionLabel(string value) => value switch
    {
        "Applied" or "Manual" => "適用", "Hidden" => "現在は非表示", "Ambiguous" => "曖昧",
        "InputMismatch" => "入力・文脈不一致", "Conflict" => "競合", "Invalid" => "不正な記録",
        "ExpandedRange" => "派生範囲変更", "Incompatible" => "互換性未確認", _ => "情報不足"
    };

    private static void RegisterPendingReceipts(OpenedAnnotations files)
    {
        void Register(string hash, string diagram, string id, AnnotationRootKind kind)
        {
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(diagram)) return;
            files.State.Receipts.TryAdd(MigrationReceipt.Key(hash, diagram, id, kind.ToString()),
                new(hash, diagram, id, kind.ToString(), AnnotationDisposition.Insufficient.ToString(), null));
        }
        foreach (var item in files.Legacy)
        {
            foreach (var id in item.Roots.Marked) Register(item.OriginalHash, item.Diagram, id, AnnotationRootKind.Mark);
            foreach (var id in item.Roots.GrayRoots) Register(item.OriginalHash, item.Diagram, id, AnnotationRootKind.Gray);
            if (item.Selected is { } selected) Register(item.OriginalHash, item.Diagram, selected, AnnotationRootKind.Selection);
        }
        foreach (var item in files.Imports)
        {
            foreach (var id in item.State.Marked ?? []) Register(item.Hash, item.Hash, id, AnnotationRootKind.Mark);
            foreach (var id in item.State.GrayRoots ?? []) Register(item.Hash, item.Hash, id, AnnotationRootKind.Gray);
        }
    }

    private static bool ValidRoots(NodeAnnotations? roots) => roots is { Marked: not null, GrayRoots: not null }
        && !roots.Marked.Any(string.IsNullOrEmpty) && !roots.GrayRoots.Any(string.IsNullOrEmpty);

    private static bool StorageError(Exception error) =>
        error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException;

    private static OpenedAnnotations OpenAnnotationFiles(string path, FileViewState? fallback = null)
    {
        var store = new AnnotationStateStore(path);
        var state = store.Read() ?? store.Empty();
        state = state.CopyForEdit();
        string? fileHash = null;
        if (File.Exists(path))
        {
            fileHash = ArchiveAnnotationFile(store, state, path);
        }
        var result = new OpenedAnnotations(store, state, [], [], state.View ?? fallback, state.LegacyViewHash, false);
        var proofHashes = state.LegacyProofs.Values.ToHashSet(StringComparer.Ordinal);
        foreach (var hash in state.Originals.Where(hash => !proofHashes.Contains(hash)).Order(StringComparer.Ordinal))
        {
            try
            {
                var bytes = store.ReadOriginal(hash);
                var legacyView = ReadOriginalAnnotations(result, hash, bytes);
                if (legacyView is not null && (hash == fileHash && state.View is null || hash == state.LegacyViewHash))
                    result = result with { View = state.View ?? fallback ?? legacyView, LegacyViewHash = hash, LegacyView = legacyView };
            }
            catch (Exception error) when (StorageError(error))
            {
                result = result with { Unreadable = true };
            }
        }
        RegisterPendingReceipts(result);
        return result;
    }

    private static string ArchiveAnnotationFile(AnnotationStateStore store, PersistedAnnotationState state, string path)
    {
        var hash = store.ArchiveOriginal(File.ReadAllBytes(path));
        state.Originals.Add(hash);
        var proofPath = path + LegacyAnnotationProof.Suffix;
        if (File.Exists(proofPath))
        {
            var proof = store.ArchiveOriginal(File.ReadAllBytes(proofPath));
            state.Originals.Add(proof);
            // Associate the original historical evidence once. Later imports cannot replace it.
            state.LegacyProofs.TryAdd(hash, proof);
        }
        return hash;
    }

    private static FileViewState? ReadOriginalAnnotations(OpenedAnnotations files, string hash, byte[] bytes)
    {
        using var reader = new StreamReader(new MemoryStream(bytes));
        using var document = JsonDocument.Parse(reader.ReadToEnd());
        var json = document.RootElement;
        if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty("Version", out var version) || version.ValueKind != JsonValueKind.Number
            || !version.TryGetInt32(out var number)) throw new JsonException();
        if (number == 2 && json.Deserialize<AnnotationExport>() is { Format: ExportFormat, Diagram: { Owner: not null, Scope: not null } } imported)
        {
            files.Imports.Add(new(hash, imported.Diagram));
            return null;
        }
        if (number != 1) throw new JsonException();
        var proof = files.State.LegacyProofs.TryGetValue(hash, out var proofHash)
            ? LegacyAnnotationProof.Read(files.Store.ReadOriginal(proofHash)) : null;
        if (json.TryGetProperty("MethodLine", out _))
        {
            var view = json.Deserialize<FileViewState>();
            if (view?.Annotations is null) throw new JsonException();
            LegacyAnnotationProof? ProofFor(string key) => proof is { Version: 1, Diagram.Length: > 0 } && proof.Diagram != key
                && view.Annotations.ContainsKey(proof.Diagram) ? null : proof;
            foreach (var (key, roots) in view.Annotations)
                if (ValidRoots(roots))
                    files.Legacy.Add(new(hash, key, roots, view.Diagram == key ? view.Node : null, ProofFor(key)));
            if (view.Diagram is { } last && !view.Annotations.ContainsKey(last))
                files.Legacy.Add(new(hash, last, new(), view.Node, ProofFor(last)));
            return view;
        }
        if (json.Deserialize<AnnotationFile>() is not { Diagram: { Length: > 0 } keyValue } file || !ValidRoots(file.Annotations))
            throw new JsonException();
        files.Legacy.Add(new(hash, keyValue, file.Annotations, null, proof));
        return null;
    }

    private static string LocalRecordId(PreparedAnnotationDiagram current)
    {
        var scope = current.Scope;
        var owner = current.Owner;
        return FileViewState.Key("anchored-diagram.v2", scope.Project, scope.File, scope.Language, scope.Configuration,
            scope.TargetFramework, scope.Tracking, scope.Dependencies, scope.InputHash,
            owner.Signature, owner.Offset.ToString(System.Globalization.CultureInfo.InvariantCulture),
            owner.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), owner.Origin, current.LayoutHash);
    }

    private static PreparedAnnotationDiagram PrepareAnchors(AnnotationScope scope, AnnotationOwner owner,
        LoadedSource loaded, PreparedFlow flow, string key)
    {
        using var timing = FlowTiming.Log.Measure("annotation-migration-prepare");
        var layout = FileViewState.Key("preview-layout.v1", key,
            IsLargeLayout(flow.Graph, flow.Mermaid) ? "large" : "mermaid");
        return AnnotationMatcher.Prepare(scope, owner, AnnotationMatcher.Projection, layout, loaded.Text, flow.Graph);
    }

    private PreparedAnnotationDiagram? ActiveAnchors()
    {
        if (activeAnchors is not null) return activeAnchors;
        if (sourceReview is not { } review || AnnotationKey is not { } key || diagram is not { } graph
            || method is not { } entry || annotationDiagramSourceVersion != sourceAnnotationVersion) return null;
        return activeAnchors = PrepareAnchors(BuildAnnotationScope(review.File, review.Loaded),
            BuildAnnotationOwner(review.Loaded, entry), review.Loaded, new(graph, mermaid), key);
    }

    private static IEnumerable<AnnotationDecision> ExactLegacyDecisions(LegacyAnnotationRecord record, FlowDiagram graph)
    {
        var ids = graph.Nodes.Select(node => node.Id).ToHashSet(StringComparer.Ordinal);
        var valid = record.Roots.Marked.Concat(record.Roots.GrayRoots).All(ids.Contains);
        foreach (var (roots, kind) in new[] { (record.Roots.Marked, AnnotationRootKind.Mark), (record.Roots.GrayRoots, AnnotationRootKind.Gray) })
            foreach (var id in roots)
                yield return new(id, kind, valid ? AnnotationDisposition.Applied : AnnotationDisposition.Invalid, valid ? id : null);
    }

    private static Projection PrepareProjection(OpenedAnnotations files, AnnotationScope scope, AnnotationOwner owner,
        LoadedSource loaded, MethodEntry entry, PreparedFlow flow, string key, string title, CallExclusions exclusions,
        SavedRecords records, CancellationToken token)
    {
        var current = PrepareAnchors(scope, owner, loaded, flow, key);
        var decisions = new List<CandidateDecision>();
        var localKey = LocalRecordId(current);
        RestoredView? view = null;
        var importedViews = new Dictionary<string, RestoredView>();
        void AddAnchored(string? hash, string recordId, AnchoredDiagramState saved)
        {
            if (saved.Owner != owner) return;
            using var measure = FlowTiming.Log.Measure("annotation-migration-match");
            var match = AnnotationMatcher.Match(saved, current, token);
            decisions.AddRange(match.Decisions.Select(item => new CandidateDecision(hash, recordId, item, hash is null && recordId == localKey)));
            if (hash is null && recordId == files.State.ActiveDiagram)
                view = new(match.Selected, match.Viewport);
            if (hash is not null && (match.Selected is not null || match.Viewport is not null))
                importedViews[hash] = new(match.Selected, match.Viewport);
        }
        foreach (var (id, saved) in records.Local[owner]) AddAnchored(null, id, saved);
        foreach (var imported in records.Imported[owner]) AddAnchored(imported.Hash, imported.Hash, imported.State);
        foreach (var old in records.Legacy.Where(item => item.Diagram == key))
        {
            decisions.AddRange(ExactLegacyDecisions(old, flow.Graph).Select(item => new CandidateDecision(old.OriginalHash, key, item, false)));
            if (old.OriginalHash == files.LegacyViewHash && files.LegacyView?.Diagram == key)
                view = new(old.Selected, files.LegacyView.Viewport is { IsValid: true } viewport ? viewport : null);
            if (old.Selected is { } selected)
                decisions.Add(new(old.OriginalHash, key, flow.Graph.Nodes.Any(node => node.Id == selected)
                    ? new(selected, AnnotationRootKind.Selection, AnnotationDisposition.Applied, selected)
                    : new(selected, AnnotationRootKind.Selection, AnnotationDisposition.Invalid, null), false));
        }
        IReadOnlyList<LegacyAnnotationReview> reviews = [];
        var changed = records.Legacy.Where(item => item.Diagram != key).ToArray();
        if (changed.Length > 0 && !string.IsNullOrEmpty(owner.Origin))
        {
            using var measure = FlowTiming.Log.Measure("annotation-migration-replay");
            reviews = Pre63AnnotationRescue.Reconstruct(current, scope, owner, loaded.Text, title, entry,
                () => loaded.CSharp?.Analyze(entry.Id, token, exclusions) ?? loaded.Razor?.Analyze(entry.Id, token)
                    ?? loaded.JavaScript!.Analyze(entry.Id, token), changed, token);
            foreach (var review in reviews)
            {
                decisions.AddRange(review.Match.Decisions.Select(item => new CandidateDecision(review.OriginalHash, review.OldKey, item, false)));
                if (review.OriginalHash == files.LegacyViewHash && files.LegacyView?.Diagram == review.OldKey)
                    view = new(review.HasHistoricalProof ? review.Match.Selected : null, null);
            }
        }
        return new(current, decisions, view, reviews, importedViews);
    }

    private static string ExactTargetKey(string key, string id) => FileViewState.Key("edit.exact.v1", key, id);
    private static string ClearedTargetKey(string stableKey) => FileViewState.Key("cleared.v2", stableKey);

    private static SavedRecords Records(SourceReview review, OpenedAnnotations files) => review.SavedRecords ??= new(
        files.State.Diagrams.Where(item => item.Value.Owner is not null).ToLookup(item => item.Value.Owner),
        files.Imports.ToLookup(item => item.State.Owner), [.. files.Legacy]);

    private static bool MayHaveSavedAnnotations(OpenedAnnotations files, MethodEntry entry, SourceReview review)
    {
        if (files.Legacy.Count != 0) return true;
        if (files.State.Diagrams.Count == 0 && files.Imports.Count == 0) return false;
        var owner = BuildAnnotationOwner(review.Loaded, entry);
        var records = Records(review, files);
        return records.Local.Contains(owner) || records.Imported.Contains(owner);
    }

    private void MaterializeActiveAnnotations()
    {
        if (sourceReview is not { } review || annotationFiles is not { } files || method is not { } entry
            || diagram is not { } graph || AnnotationKey is not { } key || review.Restored.ContainsKey(entry.Id)
            || !MayHaveSavedAnnotations(files, entry, review)) return;
        // An edit can precede the shared background producer. Resolve the current diagram only,
        // then let the edit invalidate the producer's revision before publication.
        var projection = PrepareProjection(files, BuildAnnotationScope(review.File, review.Loaded),
            BuildAnnotationOwner(review.Loaded, entry), review.Loaded, entry, new(graph, mermaid), key,
            review.File.Label, excludedCalls, Records(review, files), review.Token);
        PublishProjection(files, review, entry, key, projection);
    }

    private void RecordEdit(string key, string id, bool clear)
    {
        if (annotationFiles?.State.EditedTargets is not { } edited) return;
        edited.Add(ExactTargetKey(key, id));
        if (ActiveAnchors()?.TargetKey(id) is not { } stable) return;
        edited.Add(stable);
        if (clear) edited.Add(ClearedTargetKey(stable));
        else edited.Remove(ClearedTargetKey(stable));
    }

    private void PublishProjection(OpenedAnnotations files, SourceReview review, MethodEntry entry,
        string key, Projection projection)
    {
        var roots = annotationHistory.GetValueOrDefault(key) ?? new();
        var current = projection.Current;
        var localId = LocalRecordId(current);
        var local = projection.Decisions.Where(item => item.Current && item.Decision.Kind != AnnotationRootKind.Selection && item.Decision.Disposition == AnnotationDisposition.Applied)
            .Select(item => item.Decision.NewId).ToHashSet();
        var conflicting = projection.Decisions.Where(item => item.Decision.Disposition == AnnotationDisposition.Applied
                && item.Decision.Kind != AnnotationRootKind.Selection && item.Decision.NewId is not null && !item.Current && !local.Contains(item.Decision.NewId))
            .GroupBy(item => item.Decision.NewId!).Where(group => group.Select(item => item.Decision.Kind).Distinct().Count() > 1)
            .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var addedLegacy = false;
        var localOutcomes = new Dictionary<string, int>();
        foreach (var candidate in projection.Decisions.OrderByDescending(item => item.Current))
        {
            var (original, from, decision, authoritative) = candidate;
            var (oldId, kind, disposition, id) = decision;
            var receiptKey = original is null ? null : MigrationReceipt.Key(original, from, oldId, kind.ToString());
            var stable = id is null ? null : current.TargetKey(id);
            if (id is not null && kind != AnnotationRootKind.Selection && disposition == AnnotationDisposition.Applied)
            {
                bool explicitEdit = files.State.EditedTargets.Contains(ExactTargetKey(key, id))
                    || stable is not null && files.State.EditedTargets.Contains(stable);
                bool cleared = stable is not null && files.State.EditedTargets.Contains(ClearedTargetKey(stable));
                bool conflicts = conflicting.Contains(id) || (!authoritative && local.Contains(id))
                    || kind == AnnotationRootKind.Gray && roots.Marked.Contains(id)
                    || kind == AnnotationRootKind.Mark && roots.GrayRoots.Contains(id);
                bool alreadyAccepted = receiptKey is not null && files.State.Receipts.TryGetValue(receiptKey, out var receipt)
                    && receipt.Disposition is "Manual" or "Applied" && receipt.Target == stable;
                if (alreadyAccepted && local.Contains(id) && !explicitEdit) continue;
                if (cleared || conflicts || original is not null && explicitEdit)
                    disposition = AnnotationDisposition.Conflict;
                else
                {
                    (kind == AnnotationRootKind.Mark ? roots.Marked : roots.GrayRoots).Add(id);
                    addedLegacy |= original is not null;
                }
            }
            if (original is not null && receiptKey is not null && !string.IsNullOrEmpty(oldId))
            {
                if (!files.State.Receipts.TryGetValue(receiptKey, out var old) || old.Disposition != "Manual")
                    files.State.Receipts[receiptKey] = new(original, from, oldId, kind.ToString(), disposition.ToString(), stable);
            }
            else if (original is null) localOutcomes[disposition.ToString()] = localOutcomes.GetValueOrDefault(disposition.ToString()) + 1;
        }
        if (roots.Marked.Count != 0 || roots.GrayRoots.Count != 0) annotationHistory[key] = roots;
        if (addedLegacy && current.Scope.Complete)
        {
            var previous = files.State.Diagrams.GetValueOrDefault(localId);
            files.State.Diagrams[localId] = CaptureAnchors(current, roots, previous?.Selected, previous?.Viewport);
        }
        review.Restored[entry.Id] = new(projection.View, projection.LegacyReviews, projection.ImportedViews, localOutcomes);
        if (annotationDiagramSourceVersion == sourceAnnotationVersion && method?.Id == entry.Id && AnnotationKey == key)
        {
            activeAnchors = current;
            ShowAnnotations();
        }
    }

    private static AnchoredDiagramState CaptureAnchors(PreparedAnnotationDiagram current, NodeAnnotations roots,
        string? selected, PreviewViewport? viewport)
    {
        using var timing = FlowTiming.Log.Measure("annotation-migration-capture");
        return AnnotationMatcher.Capture(current, roots, selected, viewport);
    }

    private sealed record ProjectedEntry(RestoredView? View, IReadOnlyList<LegacyAnnotationReview> Legacy,
        Dictionary<string, RestoredView> Imported, Dictionary<string, int> LocalOutcomes);

    private void ShowMigrationReport(object sender, System.Windows.RoutedEventArgs args)
    {
        var counts = new Dictionary<string, int>();
        void Add(string reason, int count) => counts[reason] = counts.GetValueOrDefault(reason) + count;
        if (annotationFiles is { } files)
            foreach (var record in files.State.Receipts.Values) Add(record.Disposition, 1);
        if (sourceReview is { } review)
            foreach (var projected in review.Restored.Values)
                foreach (var (reason, count) in projected.LocalOutcomes) Add(reason, count);
        var text = counts.Count == 0 ? "判定した保存記録はありません。"
            : "このファイルの明示マーク・グレー根・選択について、保存記録ごとの判定を表示します。\n\n"
              + string.Join("\n", counts.OrderBy(item => item.Key).Select(item => $"{DispositionLabel(item.Key)}　{item.Value:N0}"));
        System.Windows.MessageBox.Show(this, text, "注釈の復元結果", System.Windows.MessageBoxButton.OK,
            System.Windows.MessageBoxImage.Information);
    }

    private async Task RestoreReviewAnnotationsAsync(SourceReview review, MethodEntry entry, PreparedFlow flow, string key)
    {
        if (review.Restored.ContainsKey(entry.Id) || annotationFiles is not { } files
            || (files.State.Diagrams.Count == 0 && files.Legacy.Count == 0 && files.Imports.Count == 0)) return;
        var session = project;
        var projectPath = path;
        var options = excludedCalls;
        var loaded = review.Loaded;
        var owner = BuildAnnotationOwner(loaded, entry);
        if (!MayHaveSavedAnnotations(files, entry, review)) return;
        while (true)
        {
            review.Token.ThrowIfCancellationRequested();
            var revision = annotationRevision;
            var sources = Records(review, files);
            var scope = session is null || projectPath is null ? BuildAnnotationScope(review.File, loaded) : null;
            var result = await Task.Run(() =>
            {
                var prepared = PrepareProjection(files, scope ?? BuildAnnotationScope(projectPath!, session!, review.File, loaded, options),
                    owner, loaded, entry, flow, key, review.File.Label, options, sources, review.Token);
                FlowTiming.Log.Count("annotation-migration-before-publish", entry.Id);
                return prepared;
            }, review.Token);
            review.Token.ThrowIfCancellationRequested();
            if (closed || !ReferenceEquals(sourceReview, review) || !ReferenceEquals(project, session)
                || !ReferenceEquals(excludedCalls, options)) throw new OperationCanceledException(review.Token);
            if (review.Restored.ContainsKey(entry.Id)) return;
            if (revision != annotationRevision || !ReferenceEquals(annotationFiles, files))
            {
                if (annotationFiles is not { } updated) return;
                files = updated;
                continue;
            }
            PublishProjection(files, review, entry, key, result);
            return;
        }
    }

    private async Task<LegacyAnnotationReview?> PrepareManualLegacyReviewAsync()
    {
        if (sourceReview is not { } review || method is not { } entry || annotationFiles is not { } files) return null;
        var revision = annotationRevision;
        var displayed = diagramRevision;
        var caret = Editor.CaretOffset;
        var selection = selectedNode;
        await ReadReviewEntryAsync(review, entry, review.RevisionToken);
        if (closed || revision != annotationRevision || displayed != diagramRevision || !ReferenceEquals(sourceReview, review)
            || caret != Editor.CaretOffset || selectedNode != selection || !review.Restored.TryGetValue(entry.Id, out var result)) return null;
        var roots = AnnotationKey is { } key ? annotationHistory.GetValueOrDefault(key) : null;
        foreach (var item in result.Legacy.Where(item => item.Evidence == LegacyEvidenceStatus.Missing))
        {
            var eligible = item.Match.Decisions.Where(d => d is { Kind: not AnnotationRootKind.Selection,
                Disposition: AnnotationDisposition.Insufficient, NewId: { } id } && !string.IsNullOrEmpty(AnnotationKey)
                && roots?.Marked.Contains(id) != true && roots?.GrayRoots.Contains(id) != true
                && !files.State.EditedTargets.Contains(ExactTargetKey(AnnotationKey, id))
                && ActiveAnchors()?.TargetKey(id) is { } stable && !files.State.EditedTargets.Contains(stable)
                && files.State.Receipts.GetValueOrDefault(MigrationReceipt.Key(item.OriginalHash, item.OldKey, d.OldId, d.Kind.ToString()))?.Disposition != "Manual").ToArray();
            if (eligible.Length > 0) return item with { Match = item.Match with { Decisions = eligible } };
        }
        return result.Legacy.FirstOrDefault(item => item.Evidence == LegacyEvidenceStatus.Mismatch);
    }

    private bool AcceptLegacyRoot(string originalHash, string diagramKey, string oldId, AnnotationRootKind kind, string newId, string reason)
    {
        if (AnnotationKey is not { } key || annotationFiles is not { } files || ActiveAnchors() is not { } current
            || !nodes.ContainsKey(newId) || kind == AnnotationRootKind.Selection || !files.State.Originals.Contains(originalHash)) return false;
        var stable = current.TargetKey(newId);
        var receipt = MigrationReceipt.Key(originalHash,diagramKey,oldId,kind.ToString());
        var roots = annotationHistory.GetValueOrDefault(key) ?? new();
        if (stable is null || files.State.EditedTargets.Contains(stable) || files.State.EditedTargets.Contains(ExactTargetKey(key,newId))
            || roots.Marked.Contains(newId) || roots.GrayRoots.Contains(newId) || files.State.Receipts.GetValueOrDefault(receipt)?.Disposition == "Manual") return false;
        (kind == AnnotationRootKind.Mark ? roots.Marked : roots.GrayRoots).Add(newId);
        annotationHistory[key] = roots;
        RecordEdit(key, newId, clear: false);
        files.State.Receipts[receipt] = new(originalHash,diagramKey,oldId,kind.ToString(),reason,stable);
        InvalidateUnannotatedEntry(key);
        ShowAnnotations();
        SaveFileState();
        return true;
    }
}
