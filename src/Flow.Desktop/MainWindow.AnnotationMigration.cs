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
        List<ImportedDiagram> Imports, FileViewState? View, bool Unreadable);
    private sealed record CandidateDecision(string? Original, string Diagram, AnnotationDecision Decision, bool Current);
    private readonly record struct BoundDecision(CandidateDecision Candidate, string? ReceiptKey, string? StableTarget,
        string? Binding, MigrationReceipt? Prior);
    private sealed record RestoredView(string? Node, PreviewViewport? Viewport);
    private sealed record HeldLocalRecord(AnchoredDiagramState Original, AnchoredDiagramState Held);
    private sealed record Projection(PreparedAnnotationDiagram Current, List<CandidateDecision> Decisions,
        RestoredView? View, Dictionary<string, RestoredView> ImportedViews, HeldLocalRecord? LocalHold, RestoredView? LocalView);
    private sealed record SavedRecords(ILookup<AnnotationOwner, KeyValuePair<string, AnchoredDiagramState>> Local,
        ILookup<AnnotationOwner, ImportedDiagram> Imported);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IReadOnlyList<MethodEntry>,
        HashSet<(string Signature, int Offset)>> overlappingEntries = new();

    private static bool OverlappingEntry(LoadedSource loaded, MethodEntry entry) =>
        overlappingEntries.GetValue(loaded.Entries, entries => entries.GroupBy(item => (item.Signature, item.Source.Offset))
            .Where(group => group.Skip(1).Any()).Select(group => group.Key).ToHashSet())
        .Contains((entry.Signature, entry.Source.Offset));

    private static string? RuntimeAnnotationKey(LoadedSource loaded, string title, MethodEntry entry, string? mermaid)
    {
        var raw = BuildAnnotationKey(title, entry, mermaid);
        // Generated entries may have the complete display key in common. Their live roots must still
        // belong to separate diagrams. This transient discriminator is never used as an anchor.
        return raw is not null && OverlappingEntry(loaded, entry)
            ? FileViewState.Key("runtime-diagram.v1", raw, entry.Id.ToString(System.Globalization.CultureInfo.InvariantCulture))
            : raw;
    }

    // Include the running analyzer contract. A rebuild with different analysis code
    // cannot treat old partial evidence as an authorization to restore by default.
    private static readonly string razorProofAnalyzer =
        typeof(RazorSourceFile).Module.ModuleVersionId.ToString("N");

    private string? ActiveRazorProofReason() =>
        project?.Notices.Count == 0 && method is { } entry && diagram is { } graph
        && sourceReview?.Loaded.Razor is { } razor ? razor.ExactLocalAnnotationReason(entry.Id, graph) : null;

    private bool SaveEditedAnnotations(IReadOnlyCollection<string> targets) => CommitFileState(null, targets);

    private OpenedAnnotations? annotationFiles;
    private PreparedAnnotationDiagram? activeAnchors;
    private bool fitAfterRender;
    private long viewportInteraction;

    private static string DispositionLabel(string value) => value switch
    {
        "Applied" => "適用", "Ambiguous" => "曖昧",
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
        foreach (var item in files.Imports)
        {
            foreach (var id in item.State.Marked ?? []) Register(item.Hash, item.Hash, id, AnnotationRootKind.Mark);
            foreach (var id in item.State.GrayRoots ?? []) Register(item.Hash, item.Hash, id, AnnotationRootKind.Gray);
            if (item.State.Selected is { } selected) Register(item.Hash, item.Hash, selected, AnnotationRootKind.Selection);
        }
    }

    private static bool StorageError(Exception error) =>
        error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException;

    private static OpenedAnnotations OpenAnnotationFiles(string path, FileViewState? fallback = null)
    {
        var store = new AnnotationStateStore(path);
        var state = (store.Read() ?? store.Empty()).CopyForEdit();
        var result = new OpenedAnnotations(store, state, [], state.View ?? fallback, false);
        foreach (var hash in state.Originals.Order(StringComparer.Ordinal))
        {
            try
            {
                // Old archived bytes are never decoded into annotations or deleted.
                if (ReadV2Export(store.ReadOriginal(hash)) is { } diagram)
                    result.Imports.Add(new(hash, diagram));
            }
            catch (Exception error) when (StorageError(error))
            {
                result = result with { Unreadable = true };
            }
        }
        RegisterPendingReceipts(result);
        return result;
    }

    private static AnchoredDiagramState? ReadV2Export(byte[] bytes)
    {
        using var reader = new StreamReader(new MemoryStream(bytes));
        using var document = JsonDocument.Parse(reader.ReadToEnd());
        var json = document.RootElement;
        if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty("Format", out var format)
            || format.ValueKind != JsonValueKind.String || format.GetString() != ExportFormat
            || !json.TryGetProperty("Version", out var version) || version.ValueKind != JsonValueKind.Number
            || !version.TryGetInt32(out var number) || number != 2) return null;
        return json.Deserialize<AnnotationExport>() is { Diagram: { Owner: not null, Scope: not null } diagram }
            ? diagram : throw new JsonException("Invalid v2 annotation export.");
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

    private static Projection PrepareProjection(OpenedAnnotations files, AnnotationScope scope, AnnotationOwner owner,
        LoadedSource loaded, MethodEntry entry, PreparedFlow flow, string key,
        SavedRecords records, ProjectSession? session, CancellationToken token)
    {
        var current = PrepareAnchors(scope, owner, loaded, flow, key);
        var decisions = new List<CandidateDecision>();
        var localKey = LocalRecordId(current);
        RestoredView? view = null;
        var importedViews = new Dictionary<string, RestoredView>();
        HeldLocalRecord? localHold = null;
        RestoredView? localView = null;
        void AddAnchored(string? hash, string recordId, AnchoredDiagramState saved)
        {
            if (saved.Owner != owner) return;
            using var measure = FlowTiming.Log.Measure("annotation-migration-match");
            var exactLocalRazor = hash is null && recordId == localKey && loaded.Razor is not null;
            var proofReason = exactLocalRazor && session?.Notices.Count == 0
                ? loaded.Razor!.ExactLocalAnnotationReason(entry.Id, flow.Graph) : null;
            var proof = proofReason is not null ? files.State.RazorEdits.GetValueOrDefault(recordId) : null;
            var pageModelIndependent = exactLocalRazor && session?.Notices.Count == 0 &&
                loaded.Razor!.CanRestoreExactLocalAnnotation(entry.Id);
            var match = proof is not null
                ? AnnotationMatcher.RestorePersistedLocalRazor(saved, current, proof, recordId,
                    files.State.Revision, proofReason!, razorProofAnalyzer, token)
                : pageModelIndependent
                    ? AnnotationMatcher.RestoreExactLocalRazor(saved, current, token)
                    : AnnotationMatcher.Match(saved, current, token);
            if (hash is null && recordId == localKey)
            {
                localView = new(match.Selected, match.Viewport);
                if (HeldAnnotationEvidence.From(saved, match) is { } held) localHold = new(saved, held);
            }
            decisions.AddRange(match.Decisions.Select(item => new CandidateDecision(hash, recordId, item, hash is null && recordId == localKey)));
            if (hash is null && recordId == files.State.ActiveDiagram)
                view = new(match.Selected, match.Viewport);
            if (hash is not null && (match.Selected is not null || match.Viewport is not null))
                importedViews[hash] = new(match.Selected, match.Viewport);
        }
        foreach (var (id, saved) in records.Local[owner]) AddAnchored(null, id, saved);
        var reviewKey = ReviewKey(current, loaded);
        if (loaded.Razor?.AnnotationInput?.EquivalentDependencies is { } equivalent
            && files.State.ReviewSnapshots.TryGetValue(reviewKey, out var reviewSnapshot)
            && AnnotationMatcher.RestoreReviewMarksAfterSourceEdit(reviewSnapshot, current, equivalent, token) is { } carried)
            decisions.AddRange(carried.Decisions.Select(decision => new CandidateDecision(null, localKey, decision, true)));
        foreach (var imported in records.Imported[owner]) AddAnchored(imported.Hash, imported.Hash, imported.State);
        return new(current, decisions, view, importedViews, localHold, localView);
    }

    private static string ExactTargetKey(string key, string id) => FileViewState.Key("edit.exact.v1", key, id);
    private static string ClearedTargetKey(string stableKey) => FileViewState.Key("cleared.v2", stableKey);
    private static string LocalClearKey(string recordId, string node) => FileViewState.Key("local-clear.v2", recordId, node);

    private static SavedRecords Records(SourceReview review, OpenedAnnotations files) => review.SavedRecords ??= new(
        files.State.Diagrams.Where(item => item.Value.Owner is not null).ToLookup(item => item.Value.Owner),
        files.Imports.ToLookup(item => item.State.Owner));

    private static bool MayHaveSavedAnnotations(OpenedAnnotations files, MethodEntry entry, SourceReview review)
    {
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
            Records(review, files), project, review.Token);
        PublishProjection(files, review, entry, key, projection);
    }

    private void RecordEdit(string key, string id, bool clear)
    {
        if (annotationFiles?.State.EditedTargets is not { } edited) return;
        edited.Add(ExactTargetKey(key, id));
        if (ActiveAnchors() is not { } current) return;
        var rawClear = LocalClearKey(LocalRecordId(current), id);
        if (clear) edited.Add(rawClear);
        else edited.Remove(rawClear);
        if (current.TargetKey(id) is not { } stable) return;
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
        var candidates = projection.Decisions.Select(BindReceipt).OrderByDescending(item => item.Candidate.Current).ToArray();
        // A raw ID may be reused after an input change. Only roots eligible for this target can compete.
        var appliedRoots = candidates.Select(item => item.Candidate).Where(item => item.Decision is
            { Kind: not AnnotationRootKind.Selection, Disposition: AnnotationDisposition.Applied, NewId: not null });
        var local = appliedRoots.Where(item => item.Current).Select(item => item.Decision.NewId!).ToHashSet(StringComparer.Ordinal);
        var conflicting = appliedRoots.Where(item => !item.Current && !local.Contains(item.Decision.NewId!))
            .GroupBy(item => item.Decision.NewId!).Where(group => group.Select(item => item.Decision.Kind).Distinct().Count() > 1)
            .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var sourceOwner = review.File.IsRazor && files.State.SourceMarks.Count > 0
            ? SourceMarkOwner(review.Loaded, entry) : null;
        var savedReview = files.State.ReviewSnapshots.GetValueOrDefault(ReviewKey(current, review.Loaded));
        var addedImport = false;
        var localOutcomes = new Dictionary<string, int>();
        var insufficientRoots = 0;
        var exactInsufficientRoots = 0;
        foreach (var (candidate, receiptKey, stable, binding, prior) in candidates)
        {
            var (original, from, decision, authoritative) = candidate;
            var (oldId, kind, disposition, id) = decision;
            if (id is not null && kind != AnnotationRootKind.Selection && disposition == AnnotationDisposition.Applied)
            {
                bool explicitEdit = files.State.EditedTargets.Contains(ExactTargetKey(key, id))
                    || stable is not null && files.State.EditedTargets.Contains(stable);
                bool cleared = files.State.EditedTargets.Contains(LocalClearKey(localId, id))
                    || stable is not null && files.State.EditedTargets.Contains(ClearedTargetKey(stable))
                    || kind == AnnotationRootKind.Mark && savedReview?.ClearedMarks.Contains(id, StringComparer.Ordinal) == true;
                if (!cleared && kind == AnnotationRootKind.Mark && sourceOwner is not null
                    && current.AnchorFor(id) is { Offset: >= 0, Length: > 0 } site)
                    cleared = files.State.SourceMarks.GetValueOrDefault(StoredSourceMark.CreateKey(
                        review.SourceMarkInputHash, sourceOwner, site.Offset, site.Length)) is { Marked: false };
                bool conflicts = conflicting.Contains(id) || (!authoritative && local.Contains(id))
                    || kind == AnnotationRootKind.Gray && roots.Marked.Contains(id)
                    || kind == AnnotationRootKind.Mark && roots.GrayRoots.Contains(id);
                bool represented = binding is not null && prior?.AppliedTarget == binding && local.Contains(id)
                    && (kind == AnnotationRootKind.Mark ? roots.Marked : roots.GrayRoots).Contains(id);
                if (represented && !explicitEdit)
                    disposition = AnnotationDisposition.Applied;
                else if (cleared || conflicts || original is not null && explicitEdit)
                    disposition = AnnotationDisposition.Conflict;
                else
                {
                    (kind == AnnotationRootKind.Mark ? roots.Marked : roots.GrayRoots).Add(id);
                    addedImport |= original is not null;
                }
            }
            if (original is not null && receiptKey is not null && !string.IsNullOrEmpty(oldId))
            {
                files.State.Receipts[receiptKey] = new(original, from, oldId, kind.ToString(), disposition.ToString(), stable)
                { AppliedTarget = prior?.AppliedTarget ?? (disposition == AnnotationDisposition.Applied ? binding : null) };
            }
            else if (original is null)
            {
                localOutcomes[disposition.ToString()] = localOutcomes.GetValueOrDefault(disposition.ToString()) + 1;
                if (kind != AnnotationRootKind.Selection && disposition == AnnotationDisposition.Insufficient)
                {
                    insufficientRoots++;
                    if (authoritative) exactInsufficientRoots++;
                }
            }
        }
        if (roots.Marked.Count != 0 || roots.GrayRoots.Count != 0) annotationHistory[key] = roots;
        if (addedImport && current.Scope.Complete)
        {
            var view = projection.LocalView ?? projection.View;
            ReplaceLocalDiagram(files.State, localId, CaptureAnchors(current, roots, view?.Node, view?.Viewport), projection.LocalHold);
        }
        if (files.State.ActiveDiagram == localId && projection.LocalView?.Viewport is not null)
            review.CompatibleViewportRecord = localId;
        review.Restored[entry.Id] = new(projection.View, projection.ImportedViews, localOutcomes, projection.LocalHold,
            insufficientRoots, exactInsufficientRoots);
        if (annotationDiagramSourceVersion == sourceAnnotationVersion && method?.Id == entry.Id && AnnotationKey == key)
        {
            activeAnchors = current;
            ShowAnnotations();
        }

        BoundDecision BindReceipt(CandidateDecision candidate)
        {
            var (original, from, decision, _) = candidate;
            var id = decision.NewId;
            var receiptKey = original is null ? null : MigrationReceipt.Key(original, from, decision.OldId, decision.Kind.ToString());
            var stable = id is null ? null : current.TargetKey(id);
            var binding = id is null ? null : stable ?? FileViewState.Key("legacy-exact-target.v1", localId, id);
            var prior = receiptKey is null ? null : files.State.Receipts.GetValueOrDefault(receiptKey);
            if (decision.Disposition == AnnotationDisposition.Applied && prior?.PermitsTarget(binding, current.Scope.Complete) == false)
                candidate = candidate with { Decision = decision with { Disposition = AnnotationDisposition.InputMismatch } };
            return new(candidate, receiptKey, stable, binding, prior);
        }
    }

    private static AnchoredDiagramState CaptureAnchors(PreparedAnnotationDiagram current, NodeAnnotations roots,
        string? selected, PreviewViewport? viewport)
    {
        using var timing = FlowTiming.Log.Measure("annotation-migration-capture");
        return AnnotationMatcher.Capture(current, roots, selected, viewport);
    }

    private static void ReplaceLocalDiagram(PersistedAnnotationState state, string id, AnchoredDiagramState replacement,
        HeldLocalRecord? pending)
    {
        if (state.Diagrams.TryGetValue(id, out var previous))
        {
            var held = ReferenceEquals(pending?.Original, previous) ? pending!.Held : null;
            if (held is null && (previous.Scope != replacement.Scope || previous.Owner != replacement.Owner
                || previous.Projection != replacement.Projection || previous.AnchorVersion != replacement.AnchorVersion
                || previous.Fingerprint != replacement.Fingerprint))
                held = previous;
            if (held is not null)
            {
                if (ReferenceEquals(held, previous) && replacement is { Marked.Length: 0, GrayRoots.Length: 0,
                    Selected: null, Viewport: null }) return;
                state.Diagrams.TryAdd(HeldAnnotationEvidence.Key(held), held);
            }
        }
        state.Diagrams[id] = replacement;
    }

    private sealed record ProjectedEntry(RestoredView? View,
        Dictionary<string, RestoredView> Imported, Dictionary<string, int> LocalOutcomes,
        HeldLocalRecord? LocalHold, int InsufficientRoots, int ExactInsufficientRoots);

    private void ShowMigrationReport(object sender, System.Windows.RoutedEventArgs args)
    {
        var counts = new Dictionary<string, int>();
        void Add(string reason, int count) => counts[reason] = counts.GetValueOrDefault(reason) + count;
        if (annotationFiles is { } files)
        {
            var imported = files.Imports.Select(item => item.Hash).ToHashSet(StringComparer.Ordinal);
            foreach (var record in files.State.Receipts.Values)
                if (imported.Contains(record.OriginalHash)) Add(record.Disposition, 1);
        }
        if (sourceReview is { } review)
            foreach (var projected in review.Restored.Values)
                foreach (var (reason, count) in projected.LocalOutcomes) Add(reason, count);
        var text = counts.Count == 0 ? "判定した保存記録はありません。"
            : "このファイルの明示マーク・グレー根・選択について、保存記録ごとの判定を表示します。\n\n"
              + string.Join("\n", counts.OrderBy(item => item.Key).Select(item => $"{DispositionLabel(item.Key)}　{item.Value:N0}"));
        if (annotationFiles is { } opened && ActiveAnchors() is { } current)
        {
            var differences = new HashSet<string>(StringComparer.Ordinal);
            foreach (var saved in opened.State.Diagrams.Values)
            {
                if (saved.Owner != current.Owner || saved.Scope is not { } scope
                    || !(saved.Marked is { Length: > 0 } || saved.GrayRoots is { Length: > 0 })) continue;
                if (scope.InputHash != current.Scope.InputHash) differences.Add("ソース本文");
                if (scope.Dependencies != current.Scope.Dependencies) differences.Add("解析に使った参照・依存関係");
                if (scope.Tracking != current.Scope.Tracking) differences.Add("追跡設定");
                if (scope.Configuration != current.Scope.Configuration || scope.TargetFramework != current.Scope.TargetFramework)
                    differences.Add("構成・対象フレームワーク");
                if (scope.Project != current.Scope.Project || scope.File != current.Scope.File) differences.Add("ファイル・プロジェクト");
                if (scope.Complete != current.Scope.Complete) differences.Add("解析情報の揃い方");
            }
            if (differences.Count != 0) text += "\n\nこの図の保存記録との違い： " + string.Join("、", differences.Order(StringComparer.Ordinal));
        }
        var sourceMarks = StoredSourceRanges().Distinct().Count();
        if (sourceMarks > 0) text += $"\n\nソースに保存した明示マーク：{sourceMarks:N0} 箇所。図の照合とは別に表示します。";
        if (DescribeActiveRazorHold() is { } detail) text += "\n\nこの図の復元保留： " + detail;
        System.Windows.MessageBox.Show(this, text, "注釈の復元結果", System.Windows.MessageBoxButton.OK,
            System.Windows.MessageBoxImage.Information);
    }

    // Report only fixed labels for the selected diagram. Never display source text, hashes or paths.
    private string? DescribeActiveRazorHold()
    {
        if (sourceReview is not { } review || review.Loaded.Razor is not { } razor || method is not { } entry
            || annotationFiles is not { } files || diagram is not { } graph
            || review.Restored.GetValueOrDefault(entry.Id) is not { InsufficientRoots: > 0 } restored
            || ActiveAnchors() is not { } current) return null;

        var recordId = LocalRecordId(current);
        if (restored.ExactInsufficientRoots == 0 || files.State.Diagrams.GetValueOrDefault(recordId) is not { } saved)
            return "保留されたマークは、現在の図と完全一致しない保存記録にあります。";

        if (project?.Notices.Count > 0)
            return "プロジェクトの読込に注意事項があり、解析の文脈を確定できません。";

        if (graph.IsPartial || !current.Scope.Complete && !razor.CanRestoreExactLocalAnnotation(entry.Id))
        {
            if (ActiveRazorProofReason() is not { } reason)
                return "このRazor候補図には照合できる解析証跡を作れません。"
                    + " 理由: " + razor.ExactLocalAnnotationHoldDetail(graph);
            if (!files.State.RazorEdits.TryGetValue(recordId, out var proof))
                return "保存記録に明示編集の証跡がありません。";
            if (!proof.Verifies(recordId, saved, files.State.Revision, reason, razorProofAnalyzer))
                return "保存時の編集証跡が、現在の解析方式または保存記録と一致しません。";
        }
        return "保存した位置・到達性・対象ごとの編集証跡のいずれかを確認できません。";
    }

    private async Task RestoreReviewAnnotationsAsync(SourceReview review, MethodEntry entry, PreparedFlow flow, string key)
    {
        if (review.Restored.ContainsKey(entry.Id) || annotationFiles is not { } files
            || (files.State.Diagrams.Count == 0 && files.Imports.Count == 0)) return;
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
                    owner, loaded, entry, flow, key, sources,
                    session, review.Token);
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
}
