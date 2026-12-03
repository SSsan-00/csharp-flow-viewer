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
    private readonly record struct BoundDecision(CandidateDecision Candidate, string? ReceiptKey, string? StableTarget,
        string? Binding, MigrationReceipt? Prior);
    private sealed record RestoredView(string? Node, PreviewViewport? Viewport);
    private sealed record HeldLocalRecord(AnchoredDiagramState Original, AnchoredDiagramState Held);
    private sealed record Projection(PreparedAnnotationDiagram Current, List<CandidateDecision> Decisions,
        RestoredView? View, IReadOnlyList<LegacyAnnotationReview> LegacyReviews,
        Dictionary<string, RestoredView> ImportedViews, bool ReplayFailed, HeldLocalRecord? LocalHold, RestoredView? LocalView);
    private sealed record SavedRecords(ILookup<AnnotationOwner, KeyValuePair<string, AnchoredDiagramState>> Local,
        ILookup<AnnotationOwner, ImportedDiagram> Imported, LegacyAnnotationRecord[] Legacy);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IReadOnlyList<MethodEntry>,
        HashSet<(string Signature, int Offset)>> ambiguousLegacyEntries = new();

    private static bool AmbiguousLegacyOwner(LoadedSource loaded, MethodEntry entry) =>
        ambiguousLegacyEntries.GetValue(loaded.Entries, entries => entries.GroupBy(item => (item.Signature, item.Source.Offset))
            .Where(group => group.Skip(1).Any()).Select(group => group.Key).ToHashSet())
        .Contains((entry.Signature, entry.Source.Offset));

    private static string? RuntimeAnnotationKey(LoadedSource loaded, string title, MethodEntry entry, string? mermaid)
    {
        var raw = BuildAnnotationKey(title, entry, mermaid);
        // Generated entries may have the complete v1 key in common. Their live roots must still
        // belong to separate diagrams. This transient discriminator is never used as an anchor.
        return raw is not null && AmbiguousLegacyOwner(loaded, entry)
            ? FileViewState.Key("runtime-diagram.v1", raw, entry.Id.ToString(System.Globalization.CultureInfo.InvariantCulture))
            : raw;
    }

    // Keep only bounded proofs of explicit local edits, not diagrams or source text. The project
    // session owns the proofs: reopening a project cannot lift a hold on an incomplete diagram.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ProjectSession,
        BoundedCache<string, string>> razorEditProofs = new();

    private static string RazorRootProof(AnchoredDiagramState record) =>
        FileViewState.Key(JsonSerializer.Serialize(record.Marked), JsonSerializer.Serialize(record.GrayRoots));

    private void SaveEditedAnnotations()
    {
        if (!SaveFileState() || project is not { } session || annotationFiles?.State is not { ActiveDiagram: { } id } state
            || ActiveAnchors() is not { } edited || id != LocalRecordId(edited)
            || !state.Diagrams.TryGetValue(id, out var saved) || saved.Scope.Language != "Razor"
            || (saved.Scope.Complete && !saved.Partial)) return;
        var proofs = razorEditProofs.GetValue(session, _ => new(1024, 1024));
        lock (proofs) proofs.Add(id, RazorRootProof(saved), 1);
    }

    private static bool WasEditedInSession(ProjectSession? session, string id, AnchoredDiagramState saved)
    {
        if (session is null || !razorEditProofs.TryGetValue(session, out var proofs)) return false;
        lock (proofs) return proofs.TryGetValue(id, out var proof) && proof == RazorRootProof(saved);
    }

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
            if (item.State.Selected is { } selected) Register(item.Hash, item.Hash, selected, AnnotationRootKind.Selection);
        }
    }

    private static bool ValidRoots(NodeAnnotations? roots) => roots is { Marked: not null, GrayRoots: not null }
        && !roots.Marked.Any(string.IsNullOrEmpty) && !roots.GrayRoots.Any(string.IsNullOrEmpty);

    private static bool StorageError(Exception error) =>
        error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException;

    private static OpenedAnnotations OpenAnnotationFiles(string path, FileViewState? fallback = null)
    {
        var store = new AnnotationStateStore(path);
        // Freeze the input before inspecting a possibly newer or damaged envelope.
        var original = store.Empty();
        string? fileHash = File.Exists(path) ? ArchiveAnnotationFile(store, original, path) : null;
        var state = store.Read() ?? store.Empty();
        state = state.CopyForEdit();
        state.Originals.UnionWith(original.Originals);
        foreach (var (hash, proof) in original.LegacyProofs) state.LegacyProofs.TryAdd(hash, proof);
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
        SavedRecords records, ProjectSession? session, CancellationToken token)
    {
        var current = PrepareAnchors(scope, owner, loaded, flow, key);
        var decisions = new List<CandidateDecision>();
        var localKey = LocalRecordId(current);
        var ambiguousLegacy = AmbiguousLegacyOwner(loaded, entry);
        var legacyKey = ambiguousLegacy ? BuildAnnotationKey(title, entry, flow.Mermaid)! : key;
        RestoredView? view = null;
        var importedViews = new Dictionary<string, RestoredView>();
        HeldLocalRecord? localHold = null;
        RestoredView? localView = null;
        void AddAnchored(string? hash, string recordId, AnchoredDiagramState saved)
        {
            if (saved.Owner != owner) return;
            using var measure = FlowTiming.Log.Measure("annotation-migration-match");
            var exactLocalRazor = hash is null && recordId == localKey && loaded.Razor is not null;
            var editedHere = exactLocalRazor && WasEditedInSession(session, recordId, saved);
            var pageModelIndependent = exactLocalRazor && session?.Notices.Count == 0 &&
                loaded.Razor!.CanRestoreExactLocalAnnotation(entry.Id);
            var match = editedHere || pageModelIndependent
                ? AnnotationMatcher.RestoreExactLocalRazor(saved, current, token, editedInSession: editedHere)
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
        foreach (var imported in records.Imported[owner]) AddAnchored(imported.Hash, imported.Hash, imported.State);
        foreach (var old in records.Legacy.Where(item => item.Diagram == legacyKey))
        {
            var witness = old.Proof?.Verifies(old.OriginalHash, legacyKey, scope, owner);
            var identified = witness != false && (!ambiguousLegacy || witness == true);
            var hold = witness == false ? AnnotationDisposition.InputMismatch : AnnotationDisposition.Ambiguous;
            decisions.AddRange(ExactLegacyDecisions(old, flow.Graph).Select(item => new CandidateDecision(old.OriginalHash, legacyKey,
                identified ? item : item with { Disposition = hold, NewId = null }, false)));
            if (identified && old.OriginalHash == files.LegacyViewHash && files.LegacyView?.Diagram == legacyKey)
                view = new(old.Selected, files.LegacyView.Viewport is { IsValid: true } viewport ? viewport : null);
            if (old.Selected is { } selected)
                decisions.Add(new(old.OriginalHash, legacyKey, !identified
                    ? new(selected, AnnotationRootKind.Selection, hold, null)
                    : flow.Graph.Nodes.Any(node => node.Id == selected)
                    ? new(selected, AnnotationRootKind.Selection, AnnotationDisposition.Applied, selected)
                    : new(selected, AnnotationRootKind.Selection, AnnotationDisposition.Invalid, null), false));
        }
        IReadOnlyList<LegacyAnnotationReview> reviews = [];
        var replayFailed = false;
        var changed = records.Legacy.Where(item => item.Diagram != legacyKey && (!ambiguousLegacy ||
            item.Proof?.Verifies(item.OriginalHash, item.Diagram, scope, owner) == true)).ToArray();
        if (changed.Length > 0 && !string.IsNullOrEmpty(owner.Origin))
        {
            using var measure = FlowTiming.Log.Measure("annotation-migration-replay");
            try
            {
                reviews = Pre63AnnotationRescue.Reconstruct(current, scope, owner, loaded.Text, title, entry,
                    () => loaded.CSharp?.Analyze(entry.Id, token, exclusions) ?? loaded.Razor?.Analyze(entry.Id, token)
                        ?? loaded.JavaScript!.Analyze(entry.Id, token), changed, token);
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException or ProjectLoadException)
            {
                // The displayed graph and exact records remain usable if old projection fails.
                // A request to review legacy candidates can retry from the archived source.
                System.Diagnostics.Trace.TraceWarning("Historical diagram reconstruction failed: {0}", error.GetType().Name);
                replayFailed = true;
            }
            foreach (var review in reviews)
            {
                decisions.AddRange(review.Match.Decisions.Select(item => new CandidateDecision(review.OriginalHash, review.OldKey, item, false)));
                if (review.OriginalHash == files.LegacyViewHash && files.LegacyView?.Diagram == review.OldKey)
                    view = new(review.HasHistoricalProof ? review.Match.Selected : null, null);
            }
        }
        return new(current, decisions, view, reviews, importedViews, replayFailed, localHold, localView);
    }

    private static string ExactTargetKey(string key, string id) => FileViewState.Key("edit.exact.v1", key, id);
    private static string ClearedTargetKey(string stableKey) => FileViewState.Key("cleared.v2", stableKey);
    private static string LocalClearKey(string recordId, string node) => FileViewState.Key("local-clear.v2", recordId, node);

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
            review.File.Label, excludedCalls, Records(review, files), project, review.Token);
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
        var addedLegacy = false;
        var localOutcomes = new Dictionary<string, int>();
        var restoredView = projection.View;
        foreach (var (candidate, receiptKey, stable, binding, prior) in candidates)
        {
            var (original, from, decision, authoritative) = candidate;
            var (oldId, kind, disposition, id) = decision;
            if (original == files.LegacyViewHash && kind == AnnotationRootKind.Selection
                && original is not null && disposition != AnnotationDisposition.Applied)
                restoredView = new(null, null);
            if (id is not null && kind != AnnotationRootKind.Selection && disposition == AnnotationDisposition.Applied)
            {
                bool explicitEdit = files.State.EditedTargets.Contains(ExactTargetKey(key, id))
                    || stable is not null && files.State.EditedTargets.Contains(stable);
                bool cleared = files.State.EditedTargets.Contains(LocalClearKey(localId, id))
                    || stable is not null && files.State.EditedTargets.Contains(ClearedTargetKey(stable));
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
                    addedLegacy |= original is not null;
                }
            }
            if (original is not null && receiptKey is not null && !string.IsNullOrEmpty(oldId))
            {
                if (prior?.Disposition != "Manual")
                    files.State.Receipts[receiptKey] = new(original, from, oldId, kind.ToString(), disposition.ToString(), stable)
                    { AppliedTarget = prior?.AppliedTarget ?? (disposition == AnnotationDisposition.Applied ? binding : null) };
            }
            else if (original is null) localOutcomes[disposition.ToString()] = localOutcomes.GetValueOrDefault(disposition.ToString()) + 1;
        }
        if (roots.Marked.Count != 0 || roots.GrayRoots.Count != 0) annotationHistory[key] = roots;
        if (addedLegacy && current.Scope.Complete)
        {
            var view = projection.LocalView ?? restoredView;
            ReplaceLocalDiagram(files.State, localId, CaptureAnchors(current, roots, view?.Node, view?.Viewport), projection.LocalHold);
        }
        if (files.State.ActiveDiagram == localId && projection.LocalView?.Viewport is not null)
            review.CompatibleViewportRecord = localId;
        review.Restored[entry.Id] = new(restoredView, projection.LegacyReviews, projection.ImportedViews, localOutcomes, projection.ReplayFailed, projection.LocalHold);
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

    private sealed record ProjectedEntry(RestoredView? View, IReadOnlyList<LegacyAnnotationReview> Legacy,
        Dictionary<string, RestoredView> Imported, Dictionary<string, int> LocalOutcomes, bool ReplayFailed,
        HeldLocalRecord? LocalHold);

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
                    owner, loaded, entry, flow, key, review.File.Label, options, sources,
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

    private async Task<LegacyAnnotationReview?> PrepareManualLegacyReviewAsync()
    {
        if (sourceReview is not { } review || method is not { } entry || annotationFiles is not { } files) return null;
        var revision = annotationRevision;
        var displayed = diagramRevision;
        var caret = Editor.CaretOffset;
        var selection = selectedNode;
        if (review.Restored.GetValueOrDefault(entry.Id)?.ReplayFailed == true)
        {
            review.Restored.Remove(entry.Id);
            review.Entries.Remove(entry.Id);
        }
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
                && ManualReceiptAllows(files.State, item.OriginalHash, item.OldKey, d.OldId, d.Kind,
                    stable, ActiveAnchors()!.Scope.Complete)).ToArray();
            if (eligible.Length > 0) return item with { Match = item.Match with { Decisions = eligible } };
        }
        return result.Legacy.FirstOrDefault(item => item.Evidence == LegacyEvidenceStatus.Mismatch);
    }

    private static bool ManualReceiptAllows(PersistedAnnotationState state, string hash, string diagram,
        string id, AnnotationRootKind kind, string stable, bool complete)
    {
        var receipt = state.Receipts.GetValueOrDefault(MigrationReceipt.Key(hash, diagram, id, kind.ToString()));
        return receipt is null || receipt.Disposition != "Manual" && receipt.PermitsTarget(stable, complete);
    }

    private bool AcceptLegacyRoot(string originalHash, string diagramKey, string oldId, AnnotationRootKind kind, string newId, string reason)
    {
        if (AnnotationKey is not { } key || annotationFiles is not { } files || ActiveAnchors() is not { } current
            || !nodes.ContainsKey(newId) || kind == AnnotationRootKind.Selection || !files.State.Originals.Contains(originalHash)) return false;
        var stable = current.TargetKey(newId);
        var receipt = MigrationReceipt.Key(originalHash,diagramKey,oldId,kind.ToString());
        var roots = annotationHistory.GetValueOrDefault(key) ?? new();
        if (stable is null || files.State.EditedTargets.Contains(stable) || files.State.EditedTargets.Contains(ExactTargetKey(key,newId))
            || roots.Marked.Contains(newId) || roots.GrayRoots.Contains(newId)
            || !ManualReceiptAllows(files.State, originalHash, diagramKey, oldId, kind, stable, current.Scope.Complete)) return false;
        var pendingRoots = new NodeAnnotations { Marked = new(roots.Marked), GrayRoots = new(roots.GrayRoots) };
        (kind == AnnotationRootKind.Mark ? pendingRoots.Marked : pendingRoots.GrayRoots).Add(newId);
        annotationHistory[key] = pendingRoots;
        var staged = files with { State = files.State.CopyForEdit() };
        annotationFiles = staged;
        RecordEdit(key, newId, clear: false);
        staged.State.Receipts[receipt] = new(originalHash,diagramKey,oldId,kind.ToString(),reason,stable) { AppliedTarget = stable };
        if (!SaveFileState())
        {
            annotationFiles = files;
            annotationHistory[key] = roots;
            SetStatus("旧注釈の判断を保存できません。保存先を確認して、もう一度お試しください。", true);
            return false;
        }
        InvalidateUnannotatedEntry(key);
        ShowAnnotations();
        return true;
    }
}
