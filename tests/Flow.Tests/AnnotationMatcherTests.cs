using Flow.Model;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Flow.Tests;

[TestClass]
public class AnnotationMatcherTests
{
    private const string Text = "void F(){ first(); audit(); return false; last(); }";
    private const string Modern = AnnotationMatcher.Projection;
    private static readonly string Layout = new('A', 64);
    private static readonly AnnotationScope Scope = new("project", "source.cs", "C#", "Debug", "net9.0", "all",
        new string('B', 64), AnnotationMatcher.InputHash(Text), true);
    private static readonly AnnotationOwner Owner = new("C.F()", 0, Text.Length, "CSharp.Method");
    private static readonly FlowNode Start = new("start", NodeKind.Start, "", null);
    private static readonly FlowNode End = new("end", NodeKind.End, "", null);
    private static readonly FlowNode First = Site("first", "first()");
    private static readonly FlowNode Audit = Site("old-audit", "audit()");
    private static readonly FlowNode Last = Site("last", "last()");
    private static readonly FlowNode Return = Site("x", "return false;", NodeKind.Transfer);
    private static readonly PreviewViewport View = new(30, 40, .75);

    private static FlowNode Site(string id, string slice, NodeKind kind = NodeKind.Call) =>
        new(id, kind, "same shortened label", new(Text.IndexOf(slice, StringComparison.Ordinal), slice.Length, 1));
    private static FlowDiagram Line(params FlowNode[] nodes) => new(nodes,
        nodes.Zip(nodes.Skip(1), (a, b) => new FlowEdge(a.Id, b.Id)).ToArray(), []);
    private static PreparedAnnotationDiagram Prepare(FlowDiagram graph, string projection = Modern,
        AnnotationScope? scope = null, AnnotationOwner? owner = null, string? layout = null, string text = Text) =>
        AnnotationMatcher.Prepare(scope ?? Scope, owner ?? Owner, projection, layout ?? Layout, text, graph);
    private static AnchoredDiagramState Save(FlowDiagram graph, string projection = Modern,
        NodeAnnotations? roots = null, string? selection = null) =>
        AnnotationMatcher.Capture(Prepare(graph, projection), roots ?? new() { Marked = [Audit.Id] }, selection, View);

    [TestMethod]
    public void SavedReviewCarriesOnlyProvenMarksAfterTextEdit()
    {
        var scope = Scope with { File = "page.cshtml", Language = "Razor" };
        var graph = Line(Start, First, Audit, End);
        var before = Prepare(graph, scope: scope);
        var saved = AnnotationMatcher.Capture(before, new() { Marked = [First.Id, Audit.Id] }, null, null);
        var normalized = new string('C', 64);
        var snapshot = new SavedReviewDiagram(1, saved, [], [First.Id], [], normalized);
        var changed = scope with { InputHash = new string('D', 64), Dependencies = Layout };
        var target = Prepare(graph, scope: changed);
        CollectionAssert.AreEqual(new[] { First.Id },
            AnnotationMatcher.RestoreReviewMarksAfterSourceEdit(snapshot, target, normalized)!.Roots.Marked.ToArray());
        Assert.IsEmpty(AnnotationMatcher.RestoreReviewMarksAfterSourceEdit(
            snapshot with { ClearedMarks = [First.Id] }, target, normalized)!.Roots.Marked);
        Assert.IsNull(AnnotationMatcher.RestoreReviewMarksAfterSourceEdit(snapshot, target, Layout));
        Assert.IsNull(AnnotationMatcher.RestoreReviewMarksAfterSourceEdit(snapshot,
            Prepare(Line(Start, Audit, First, End), scope: changed), normalized));
    }

    [TestMethod]
    public void EquivalentRazorReplayExhaustsTwoRootEvidenceAndRejectsMismatchedScope()
    {
        var scope = Scope with { File = "page.cshtml", Language = "Razor" };
        var graph = Line(Start, First, Audit, End);
        var original = Prepare(graph, scope: scope);
        var changed = scope with { InputHash = new string('D', 64), Dependencies = Layout };
        var current = Prepare(graph, scope: changed);
        var equivalent = new string('C', 64);
        var mismatch = new[]
        {
            Prepare(graph, scope: changed with { Project = "different project" }),
            Prepare(graph, scope: changed with { File = "different.cshtml" }),
            Prepare(graph, scope: changed with { Configuration = "Release" }),
            Prepare(graph, scope: changed with { TargetFramework = "net10.0" }),
            Prepare(graph, scope: changed with { Tracking = "different exclusions" }),
            Prepare(graph, scope: changed, owner: Owner with { Origin = "different origin" }),
            Prepare(graph with { IsPartial = true }, scope: changed),
            Prepare(Line(Start, Audit, First, End), scope: changed)
        };
        for (int marks = 0; marks < 4; marks++)
        for (int explicitMarks = 0; explicitMarks < 4; explicitMarks++)
        for (int clears = 0; clears < 4; clears++)
        {
            var witness = AnnotationMatcher.Capture(original, new() { Marked = [.. Ids(marks)], GrayRoots = [End.Id] },
                Audit.Id, View);
            var evidence = new SavedReviewDiagram(1, witness, [], Ids(explicitMarks), Ids(clears), equivalent);
            var actual = AnnotationMatcher.RestoreReviewMarksAfterSourceEdit(evidence, current, equivalent)!;
            Assert.IsNotNull(actual);
            Assert.IsTrue(actual.Roots.Marked.SetEquals(Ids(marks & explicitMarks & ~clears)));
            Assert.IsEmpty(actual.Roots.GrayRoots);
            Assert.IsNull(actual.Selected);
            Assert.IsNull(actual.Viewport);
            Assert.IsNull(AnnotationMatcher.RestoreReviewMarksAfterSourceEdit(evidence, current, Layout));
            foreach (var candidate in mismatch)
                Assert.IsNull(AnnotationMatcher.RestoreReviewMarksAfterSourceEdit(evidence, candidate, equivalent));
        }

        static string[] Ids(int mask) => [.. new[] { First.Id, Audit.Id }.Where((_, bit) => (mask & (1 << bit)) != 0)];
    }

    [TestMethod]
    public void IdenticalMatcherAgreesWithCheckedFallbackForEveryThreeVertexGraph()
    {
        FlowNode[] nodes = [Start, First, Audit];
        var possible = (from a in nodes from b in nodes where a != b select new FlowEdge(a.Id, b.Id)).ToArray();
        for (int edges = 0; edges < 1 << possible.Length; edges++)
        {
            var graph = new FlowDiagram(nodes, possible.Where((_, bit) => (edges & (1 << bit)) != 0).ToArray(), []);
            var current = Prepare(graph);
            // Reordering forces the original, per-root verification without altering
            // flow semantics. Independently check expected roots and conflict decisions.
            var fallback = Prepare(graph with { Nodes = nodes.Reverse().ToArray(), Edges = graph.Edges.Reverse().ToArray() });
            for (int first = 0; first < 4; first++)
            for (int audit = 0; audit < 4; audit++)
            {
                var requested = new NodeAnnotations();
                foreach (var (id, flags) in new[] { (First.Id, first), (Audit.Id, audit) })
                {
                    if ((flags & 1) != 0) requested.Marked.Add(id);
                    if ((flags & 2) != 0) requested.GrayRoots.Add(id);
                }
                var saved = AnnotationMatcher.Capture(current, requested, null, null);
                var fast = AnnotationMatcher.Match(saved, current);
                var checkedMatch = AnnotationMatcher.Match(saved, fallback);
                CollectionAssert.AreEqual(checkedMatch.Decisions, fast.Decisions);
                Assert.IsTrue(fast.Roots.Marked.SetEquals(requested.Marked.Except(requested.GrayRoots)));
                Assert.IsTrue(fast.Roots.GrayRoots.SetEquals(requested.GrayRoots.Except(requested.Marked)));
            }
        }
    }

    [TestMethod]
    public void IdenticalDiagramStillRejectsColorSpreadToAnAmbiguousNonRoot()
    {
        var clone = First with { Id = "clone" };
        var graph = Line(Start, First, clone, Audit, End);
        var current = Prepare(graph);
        var saved = AnnotationMatcher.Capture(current, new() { Marked = [Audit.Id] }, null, null);
        var restored = AnnotationMatcher.Match(saved, current);
        Assert.AreEqual(AnnotationDisposition.ExpandedRange, restored.Decisions.Single().Disposition);
        Assert.IsEmpty(restored.Roots.Marked);
    }

    [TestMethod]
    public void IncompleteRazorRestoresOnlyAnExactLocalEditFromTheActiveSession()
    {
        var scope = Scope with { File = "page.cshtml", Language = "Razor", Complete = false };
        var graph = Line(Start, First, Audit, End) with { IsPartial = true };
        var current = Prepare(graph, scope: scope);
        var saved = AnnotationMatcher.Capture(current, new() { Marked = [First.Id], GrayRoots = [Audit.Id] }, null, null);
        Assert.IsEmpty(AnnotationMatcher.Match(saved, current).Roots.Marked);
        Assert.IsEmpty(AnnotationMatcher.RestoreExactLocalRazor(saved, current).Roots.Marked);
        var same = AnnotationMatcher.RestoreExactLocalRazor(saved, current, editedInSession: true);
        CollectionAssert.AreEqual(new[] { First.Id }, same.Roots.Marked.ToArray());
        CollectionAssert.AreEqual(new[] { Audit.Id }, same.Roots.GrayRoots.ToArray());

        foreach (var other in new[]
        {
            Prepare(graph with { IsPartial = false }, scope: scope),
            Prepare(graph, scope: scope with { File = "other.cshtml" }),
            Prepare(graph, scope: scope with { Dependencies = "" }),
            Prepare(graph, scope: scope with { Dependencies = Layout }),
            Prepare(graph, owner: Owner with { Origin = "" }, scope: scope),
            Prepare(graph, scope: scope with { InputHash = Layout }),
            Prepare(Line(Start, Audit, First, End) with { IsPartial = true }, scope: scope),
            Prepare(Line(Start, First, First with { Id = "duplicate" }, Audit, End) with { IsPartial = true }, scope: scope)
        })
        {
            var held = AnnotationMatcher.RestoreExactLocalRazor(saved, other, editedInSession: true);
            Assert.IsEmpty(held.Roots.Marked);
            Assert.IsEmpty(held.Roots.GrayRoots);
        }

        var ambiguous = Prepare(Line(Start, First, First with { Id = "duplicate" }, End) with { IsPartial = true }, scope: scope);
        var ambiguousSave = AnnotationMatcher.Capture(ambiguous, new() { Marked = [First.Id] }, null, null);
        Assert.AreEqual(AnnotationDisposition.Ambiguous,
            AnnotationMatcher.RestoreExactLocalRazor(ambiguousSave, ambiguous, editedInSession: true).Decisions.Single().Disposition);
    }

    [TestMethod]
    public void ExactLocalRazorRestoresReorderedGraphButNotChangedControlOrLayout()
    {
        var scope = Scope with { File = "page.cshtml", Language = "Razor", Complete = false };
        var graph = Line(Start, First, Audit, End) with { IsPartial = true };
        var before = Prepare(graph, scope: scope);
        var saved = AnnotationMatcher.Capture(before, new() { Marked = [First.Id], GrayRoots = [Audit.Id] }, Audit.Id, View);
        var reordered = graph with { Nodes = graph.Nodes.Reverse().ToArray(), Edges = graph.Edges.Reverse().ToArray() };

        var restored = Restore(Prepare(reordered, scope: scope));
        CollectionAssert.AreEqual(new[] { First.Id }, restored.Roots.Marked.ToArray());
        CollectionAssert.AreEqual(new[] { Audit.Id }, restored.Roots.GrayRoots.ToArray());
        Assert.AreEqual(Audit.Id, restored.Selected);
        Assert.AreEqual(View, restored.Viewport);

        var changedEdges = graph.Edges.ToArray();
        changedEdges[1] = changedEdges[1] with { Label = "changed" };
        foreach (var current in new[]
        {
            Prepare(graph with { Edges = changedEdges }, scope: scope),
            Prepare(graph, scope: scope, layout: new string('F', 64))
        })
        {
            var held = Restore(current);
            Assert.AreEqual(3, held.Decisions.Length);
            Assert.IsTrue(held.Decisions.All(d => d.Disposition == AnnotationDisposition.InputMismatch));
            Assert.IsEmpty(held.Roots.Marked);
            Assert.IsEmpty(held.Roots.GrayRoots);
            Assert.IsNull(held.Selected);
            Assert.IsNull(held.Viewport);
        }

        AnnotationMatch Restore(PreparedAnnotationDiagram current) =>
            AnnotationMatcher.RestoreExactLocalRazor(saved, current, editedInSession: true);
    }

    [TestMethod]
    public void DurableRazorEvidenceAppliesOnlyExplicitRootsOnTheSameGraphAndContract()
    {
        const string reason = "razor-static-overview-no-model-v1";
        const string analyzer = "test-analyzer";
        var scope = Scope with { File = "page.cshtml", Language = "Razor", Complete = false };
        var graph = Line(Start, First, Audit, End) with { IsPartial = true };
        var current = Prepare(graph, scope: scope);
        var record = AnnotationMatcher.Capture(current, new() { Marked = [First.Id], GrayRoots = [Audit.Id] }, null, null);
        var proof = RazorEditEvidence.Capture("local", record, 5, reason, analyzer, [First.Id], [])!;
        var restored = Apply();
        CollectionAssert.AreEqual(new[] { First.Id }, restored.Roots.Marked.ToArray());
        Assert.IsEmpty(restored.Roots.GrayRoots, "an unrelated root is not certified by an explicit edit");
        Assert.AreEqual(AnnotationDisposition.Insufficient,
            restored.Decisions.Single(d => d.Kind == AnnotationRootKind.Gray).Disposition);

        foreach (var (name, held) in new[]
        {
            ("unknown-proof-version", Apply(receipt: WithFutureVersion())),
            ("mismatched-proof-digest", Apply(receipt: proof with { Digest = Layout })),
            ("changed-proof-revision", Apply(receipt: proof with { SavedRevision = 4 })),
            ("unverified-root-substitution", Apply(receipt: proof with { Marked = [], Gray = [Audit.Id] })),
            ("future-proof-revision", Apply(revision: 4)),
            ("other-local-record", Apply(recordId: "other")),
            ("different-partial-reason", Apply(partialReason: "other")),
            ("different-analyzer-contract", Apply(analyzerVersion: "other")),
            ("removed-root", Apply(saved: record with { Marked = [] })),
            ("different-saved-owner", Apply(saved: record with { Owner = Owner with { Signature = "other" } })),
            ("different-saved-control-edges", Apply(saved: record with { Edges = [] })),
            ("different-saved-dependency", Apply(saved: record with { Scope = scope with { Dependencies = Layout } })),
            ("different-current-dependency", Apply(target: Prepare(graph, scope: scope with { Dependencies = Layout }))),
            ("different-current-control-edges", Apply(target: Prepare(graph with { Edges = [] }, scope: scope)))
        })
        {
            Assert.IsEmpty(held.Roots.Marked, name);
            Assert.IsEmpty(held.Roots.GrayRoots, name);
        }

        RazorEditEvidence WithFutureVersion()
        {
            var future = proof with { Version = 99 };
            // A newer writer could have produced a self-consistent receipt. The version
            // gate must reject it even when a digest mismatch would not catch it.
            var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
            {
                Contract = "local-razor-edit/v1", future.Version, future.SavedRevision, future.Reason, future.Analyzer,
                Record = "local", record.Scope, record.Owner, record.AnchorVersion, record.Fingerprint,
                record.Projection, record.LayoutHash, record.Partial, record.Vertices, record.Edges,
                future.Marked, future.Gray
            });
            return future with { Digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)) };
        }

        AnnotationMatch Apply(RazorEditEvidence? receipt = null, AnchoredDiagramState? saved = null,
            PreparedAnnotationDiagram? target = null, long revision = 5, string recordId = "local",
            string partialReason = reason, string analyzerVersion = analyzer) =>
            AnnotationMatcher.RestorePersistedLocalRazor(saved ?? record, target ?? current,
                receipt ?? proof, recordId, revision, partialReason, analyzerVersion);
    }

    [TestMethod]
    public void ACommitNeverPublishesRazorRootsWithoutTheirProof()
    {
        var dir = Directory.CreateTempSubdirectory("razor-proof-commit-");
        try
        {
            var store = new AnnotationStateStore(Path.Combine(dir.FullName, "legacy.json"));
            var committed = store.Commit(store.Empty());
            var state = committed.CopyForEdit() with { ActiveDiagram = "local" };
            var scope = Scope with { File = "page.cshtml", Language = "Razor", Complete = false };
            var graph = Line(Start, First, Audit, End) with { IsPartial = true };
            var record = AnnotationMatcher.Capture(Prepare(graph, scope: scope),
                new() { Marked = [First.Id] }, null, null);
            const string reason = "razor-static-overview-no-model-v1";
            const string analyzer = "test-analyzer";
            state.Diagrams.Add("local", record);
            state.RazorEdits.Add("local", RazorEditEvidence.Capture("local", record, committed.Revision + 1,
                reason, analyzer, [First.Id], [])!);
            state.EditedTargets.Add("clear-witness");
            try { store.Commit(state); }
            catch (IOException)
            {
                var failed = store.Read()!;
                Assert.IsFalse(failed.Diagrams.ContainsKey("local"),
                    "split commit exposed new roots without a matching proof");
                Assert.IsFalse(failed.EditedTargets.Contains("clear-witness"));
                Assert.AreEqual(committed.Revision, failed.Revision);
                throw;
            }
            var reopened = store.Read()!;
            Assert.AreEqual(committed.Revision + 1, reopened.Revision);
            Assert.IsTrue(reopened.EditedTargets.Contains("clear-witness"));
            var saved = reopened.Diagrams["local"];
            CollectionAssert.AreEqual(new[] { First.Id }, saved.Marked);
            Assert.IsTrue(reopened.RazorEdits["local"].Verifies("local", saved, reopened.Revision, reason, analyzer));
        }
        finally { dir.Delete(recursive: true); }
    }

    [TestMethod]
    public void ExactLocalRazorRequiresSameGraphAndDoesNotRelaxMigration()
    {
        var scope = Scope with { File = "page.cshtml", Language = "Razor", Complete = false };
        var graph = Line(Start, First, Audit, End);
        var current = Prepare(graph, scope: scope);
        var saved = AnnotationMatcher.Capture(current,
            new() { Marked = [First.Id], GrayRoots = [Audit.Id] }, First.Id, View);
        var restored = AnnotationMatcher.RestoreExactLocalRazor(saved, current);
        CollectionAssert.AreEqual(new[] { First.Id }, restored.Roots.Marked.ToArray());
        CollectionAssert.AreEqual(new[] { Audit.Id }, restored.Roots.GrayRoots.ToArray());
        Assert.AreEqual(First.Id, restored.Selected);
        Assert.AreEqual(View, restored.Viewport);
        Assert.IsTrue(AnnotationMatcher.Match(saved, current).Decisions
            .All(d => d.Disposition == AnnotationDisposition.Insufficient));

        var mismatches = new[]
        {
            Prepare(graph, scope: scope with { File = "other.cshtml" }),
            Prepare(graph, scope: scope with { Dependencies = Layout }),
            Prepare(graph, scope: scope with { Dependencies = "" }),
            Prepare(graph, scope: scope with { InputHash = Layout }),
            Prepare(graph, scope: scope with { Tracking = "different" }),
            Prepare(graph, scope: scope, owner: Owner with { Origin = "other" }),
            Prepare(graph, scope: scope, layout: new string('C', 64)),
            Prepare(graph with { IsPartial = true }, scope: scope),
            Prepare(graph with { IncompleteAnnotationEvidence = true }, scope: scope),
            Prepare(Line(Start, Audit, First, End), scope: scope),
            Prepare(Line(Start, First with { Id = Audit.Id }, Audit with { Id = First.Id }, End), scope: scope),
            Prepare(Line(Start, First, Audit with { TargetMethod = 19 }, End), scope: scope)
        };
        foreach (var mismatch in mismatches)
        {
            var held = AnnotationMatcher.RestoreExactLocalRazor(saved, mismatch);
            Assert.IsEmpty(held.Roots.Marked);
            Assert.IsEmpty(held.Roots.GrayRoots);
            Assert.IsNull(held.Selected);
            Assert.IsNull(held.Viewport);
        }
        var cleared = AnnotationMatcher.Capture(current, new(), null, null);
        Assert.IsEmpty(AnnotationMatcher.RestoreExactLocalRazor(cleared, current).Roots.Marked);
    }

    [TestMethod]
    public void UnsupportedProjectionDoesNotApplyRootsOrSelection()
    {
        var graph = Line(Start, First, Audit, End);
        var saved = Save(graph, roots: new() { Marked = [Audit.Id], GrayRoots = [First.Id] }, selection: Audit.Id);
        var match = AnnotationMatcher.Match(saved with { Projection = "unsupported-projection" }, Prepare(graph));
        Assert.IsEmpty(match.Roots.Marked);
        Assert.IsEmpty(match.Roots.GrayRoots);
        Assert.IsNull(match.Selected);
        Assert.IsNull(match.Viewport);
        Assert.IsTrue(match.Decisions.All(d => d.Disposition == AnnotationDisposition.Incompatible));
    }

    [TestMethod]
    public void SameSourceAndUniqueNodes_DoNotImplySameOwnerInputOrContext()
    {
        var graph = Line(Start, Audit, End);
        var saved = Save(graph);
        var changed = new[]
        {
            Scope with { Project = "other" }, Scope with { File = "other.cs" },
            Scope with { Language = "JavaScript" }, Scope with { Configuration = "Release" },
            Scope with { TargetFramework = "net8.0" }, Scope with { Tracking = "minimal" },
            Scope with { Dependencies = new string('F', 64) },
            Scope with { InputHash = AnnotationMatcher.InputHash(Text.Replace("false", "FALSE", StringComparison.Ordinal)) }
        };
        foreach (var scope in changed)
            Assert.AreEqual(AnnotationDisposition.InputMismatch, AnnotationMatcher.Match(saved,
                Prepare(graph, scope: scope)).Decisions.Single().Disposition);
        Assert.AreEqual(AnnotationDisposition.InputMismatch, AnnotationMatcher.Match(saved,
            Prepare(graph, owner: Owner with { Origin = "JS.InlineEvent" })).Decisions.Single().Disposition);
        Assert.AreEqual(AnnotationDisposition.Insufficient, AnnotationMatcher.Match(saved,
            Prepare(graph, scope: Scope with { Complete = false })).Decisions.Single().Disposition);
        Assert.AreEqual(AnnotationDisposition.Insufficient, AnnotationMatcher.Match(saved,
            Prepare(graph, owner: Owner with { Origin = "" })).Decisions.Single().Disposition);
        Assert.AreEqual(AnnotationDisposition.Insufficient, AnnotationMatcher.Match(saved with { Partial = true },
            Prepare(graph)).Decisions.Single().Disposition);
        Assert.AreEqual(AnnotationDisposition.Incompatible, AnnotationMatcher.Match(saved with { Projection = "future" },
            Prepare(graph)).Decisions.Single().Disposition);
    }

    [TestMethod]
    public void RoleRangeResolutionAndFullSlice_DisambiguateWithoutDisplayLabels()
    {
        var graph = Line(Start, Audit, End);
        var saved = Save(graph);
        var changed = new[] { Audit with { Kind = NodeKind.Transfer }, Audit with { Source = Audit.Source! with { Length = 3 } },
            Audit with { TargetMethod = 19 }, Audit with { Source = Audit.Source! with { Offset = 2 } },
            Audit with { IsCaseTest = true }, Audit with { IsIndependentEntry = true },
            Audit with { SyntaxRole = "generated-call" }, Audit with { GeneratedFrom = new(1, 2, 3) } };
        foreach (var change in changed)
        {
            Assert.AreEqual(0, AnnotationMatcher.Match(saved, Prepare(Line(Start, change, End))).Roots.Marked.Count);
            Assert.IsNull(AnnotationMatcher.Match(saved with { Selected = Audit.Id }, Prepare(Line(Start, change, End))).Selected);
        }
        Assert.AreEqual(0, AnnotationMatcher.Match(saved, Prepare(graph, text: Text.Replace("audit", "AUDIT"))).Roots.Marked.Count);
        Assert.AreEqual(1, AnnotationMatcher.Match(saved, Prepare(Line(Start, Audit with { Label = "localized caption" }, End))).Roots.Marked.Count);
        var duplicate = Audit with { Id = "clone" };
        foreach (var graphWithClones in new[] { Line(Start, duplicate, Audit, End), Line(Start, Audit, duplicate, End) })
        {
            Assert.AreEqual(AnnotationDisposition.Ambiguous, AnnotationMatcher.Match(saved, Prepare(graphWithClones)).Decisions.Single().Disposition);
            Assert.AreEqual(AnnotationDisposition.Ambiguous, AnnotationMatcher.Match(Save(graphWithClones), Prepare(graph)).Decisions.Single().Disposition);
        }
    }

    [TestMethod]
    public void UnreachableRecoveredAndAmbiguousFinallyOccurrencesHoldWithoutGuessing()
    {
        foreach (var special in new[] { Audit with { IsReachable = false }, Audit with { IsDefinitionCandidate = true } })
        {
            var graph = Line(Start, special, End);
            var match = AnnotationMatcher.Match(Save(graph, selection: Audit.Id), Prepare(graph));
            Assert.IsTrue(match.Decisions.All(d => d.Disposition == AnnotationDisposition.Insufficient));
        }
        var current = Line(Start, Audit, End);
        Assert.AreEqual(AnnotationDisposition.Insufficient, AnnotationMatcher.Match(Save(current),
            Prepare(current with { IsPartial = true })).Decisions.Single().Disposition);
        Assert.AreEqual(AnnotationDisposition.Insufficient, AnnotationMatcher.Match(Save(current),
            Prepare(current with { IncompleteAnnotationEvidence = true })).Decisions.Single().Disposition);
        var finallyClone = Audit with { Id = "second-finally" };
        var twoExits = new FlowDiagram([Start, Audit, finallyClone, End],
            [new(Start.Id, Audit.Id, "True"), new(Start.Id, finallyClone.Id, "False"),
                new(Audit.Id, End.Id), new(finallyClone.Id, End.Id)], []);
        var matchFinally = AnnotationMatcher.Match(Save(twoExits, roots: new() { GrayRoots = [Audit.Id] }, selection: finallyClone.Id),
            Prepare(twoExits with { Nodes = twoExits.Nodes.Reverse().ToArray() }));
        Assert.IsTrue(matchFinally.Decisions.All(d => d.Disposition == AnnotationDisposition.Ambiguous));
        Assert.IsTrue(matchFinally.Roots.GrayRoots.Count == 0);
        Assert.IsNull(matchFinally.Selected);
    }

    [TestMethod]
    public void ViewportOnlyDoesNotKeepGraphAndStillChecksLayoutAndInput()
    {
        var graph = Line(Start, Audit, End);
        var saved = Save(graph, roots: new());
        Assert.IsEmpty(saved.Vertices);
        Assert.IsEmpty(saved.Edges);
        Assert.AreEqual(View, AnnotationMatcher.Match(saved, Prepare(graph)).Viewport);
        Assert.IsNull(AnnotationMatcher.Match(saved, Prepare(graph, layout: new string('F', 64))).Viewport);
        Assert.IsNull(AnnotationMatcher.Match(saved, Prepare(graph, scope: Scope with { File = "other.cs" })).Viewport);
    }

    [TestMethod]
    public void SuppressExpansionOfDominatorsOrGrayRegion_KeepOnlyExplicitRoots()
    {
        var graph = Line(Start, First, Audit, End);
        var saved = Save(graph);
        var expanded = AnnotationMatcher.Match(saved, Prepare(Line(Start, First, Last, Audit, End)));
        Assert.AreEqual(AnnotationDisposition.ExpandedRange, expanded.Decisions.Single().Disposition);
        var gray = Save(graph, roots: new() { GrayRoots = [Audit.Id] });
        Assert.AreEqual(AnnotationDisposition.ExpandedRange, AnnotationMatcher.Match(gray,
            Prepare(Line(Start, First, Audit, Last, End))).Decisions.Single().Disposition);
        CollectionAssert.AreEqual(new[] { Audit.Id }, AnnotationMatcher.Match(saved, Prepare(graph)).Roots.Marked.ToArray());
        CollectionAssert.AreEqual(new[] { Audit.Id }, AnnotationMatcher.Match(gray, Prepare(graph)).Roots.GrayRoots.ToArray());
    }

    [TestMethod]
    public void MergedOrSplitConditionsHoldPartialReview()
    {
        var a = First with { Kind = NodeKind.Condition };
        var b = Audit with { Kind = NodeKind.Condition };
        var compound = a with { Id = b.Id, Source = a.Source! with { Length = b.Source!.Offset + b.Source.Length - a.Source!.Offset } };
        var before = Line(Start, a, b, End);
        var after = Line(Start, compound, End);
        Assert.AreEqual(0, AnnotationMatcher.Match(Save(before, roots: new() { Marked = [a.Id] }), Prepare(after)).Roots.Marked.Count);
        Assert.AreEqual(0, AnnotationMatcher.Match(Save(before, roots: new() { GrayRoots = [b.Id] }), Prepare(after)).Roots.GrayRoots.Count);
        Assert.AreEqual(0, AnnotationMatcher.Match(Save(after, roots: new() { Marked = [compound.Id] }), Prepare(before)).Roots.Marked.Count);
    }

    [TestMethod]
    public void PolarityEntryAndReachabilityAreCheckedEvenWhenRootAndMarkedSetsSurvive()
    {
        var branch = First with { Kind = NodeKind.Condition, IsCaseTest = true };
        var flow = new FlowDiagram([Start, branch, Audit, Last, End],
            [new(Start.Id, branch.Id), new(branch.Id, Audit.Id, "True"), new(branch.Id, Last.Id, "False"),
                new(Audit.Id, End.Id), new(Last.Id, End.Id)], []);
        var saved = Save(flow, roots: new() { Marked = [Audit.Id] });
        var changed = new[] {
            flow with { Edges = flow.Edges.Select(e => e.Label switch { "True" => e with { Label = "False" },
                "False" => e with { Label = "True" }, _ => e }).ToArray() },
            flow with { Nodes = flow.Nodes.Select(n => n == Last ? n with { IsIndependentEntry = true } : n).ToArray() },
            flow with { Nodes = flow.Nodes.Select(n => n == Last ? n with { IsReachable = false } : n).ToArray() },
            flow with { Edges = flow.Edges.Select(e => e.From == Last.Id ? e with { IsReachable = false } : e).ToArray() } };
        foreach (var current in changed)
            Assert.AreEqual(0, AnnotationMatcher.Match(saved, Prepare(current)).Roots.Marked.Count);
    }

    [TestMethod]
    public void SourceUsesExactUtf16Units_IncludingUnpairedSurrogates()
    {
        Assert.AreNotEqual(AnnotationMatcher.InputHash("a\r\nb"), AnnotationMatcher.InputHash("a\nb"));
        Assert.AreNotEqual(AnnotationMatcher.InputHash("\ud800"), AnnotationMatcher.InputHash("\ufffd"));
        var text = "𝄞audit";
        var expectedBytes = new byte[] { 0x34, 0xd8, 0x1e, 0xdd, 0x61, 0, 0x75, 0, 0x64, 0, 0x69, 0, 0x74, 0 };
        Assert.AreEqual(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(expectedBytes)), AnnotationMatcher.InputHash(text));
        var invalid = new[] { new SourceRange(0, 0, 1), new(-1, 2, 1), new(int.MaxValue, 1, 1), new(0, int.MaxValue, 1),
            new(1, 2, 1, "different.cs") };
        foreach (var range in invalid)
        {
            var graph = Line(Start, Audit with { Source = range }, End);
            Assert.AreEqual(AnnotationDisposition.Insufficient, AnnotationMatcher.Match(Save(graph), Prepare(graph)).Decisions.Single().Disposition);
        }
    }

    [TestMethod]
    public void InvalidWitnessOrConflictingExplicitRecordsKeepEveryDecision()
    {
        var graph = Line(Start, Audit, End);
        var saved = Save(graph);
        foreach (var bad in new[] { saved with { LayoutHash = "oops" }, saved with { Edges = [new("unknown", "end")] },
            saved with { Vertices = [..saved.Vertices, saved.Vertices[0]] }, saved with { Marked = ["missing"] },
            saved with { Vertices = saved.Vertices.Select(v => v.Anchor is { } a ? v with { Anchor = a with { SliceHash = "bad" } } : v).ToArray() } })
            Assert.AreEqual(AnnotationDisposition.Invalid, AnnotationMatcher.Match(bad, Prepare(graph)).Decisions.Single().Disposition);
        foreach (var bad in new[] { saved with { Edges = [null!] }, saved with { Vertices = [null!] },
            saved with { Marked = [null!] }, saved with { Vertices = null! }, saved with { Edges = null! } })
            Assert.AreEqual(AnnotationDisposition.Invalid, AnnotationMatcher.Match(bad, Prepare(graph)).Decisions.Single().Disposition);
        var conflict = AnnotationMatcher.Match(saved with { GrayRoots = [Audit.Id] }, Prepare(graph));
        Assert.AreEqual(2, conflict.Decisions.Length);
        Assert.IsTrue(conflict.Decisions.All(d => d.Disposition == AnnotationDisposition.Conflict));
        Assert.AreEqual(0, conflict.Roots.Marked.Count + conflict.Roots.GrayRoots.Count);
    }

    [TestMethod]
    public void UnreachableCloneCountsForUniquenessInEitherEnumerationOrder()
    {
        var clone = Audit with { Id = "unreachable-clone", IsReachable = false };
        var original = Line(Start, Audit, End);
        var selected = Save(original, selection: Audit.Id);
        foreach (var nodes in new[] { new[] { Start, clone, Audit, End }, new[] { Start, Audit, clone, End } })
        {
            var match = AnnotationMatcher.Match(selected, Prepare(original with { Nodes = nodes }));
            Assert.IsTrue(match.Decisions.All(d => d.Disposition == AnnotationDisposition.Ambiguous));
            Assert.IsNull(match.Selected);
        }
    }

    [TestMethod]
    public void SameLayoutUnrelatedDuplicatesDoNotBlockAUniqueRootAfterEdgeShuffle()
    {
        var clone = Last with { Id = "second-branch" };
        var graph = new FlowDiagram([Start, Audit, Last, clone, End],
            [new(Start.Id, Audit.Id), new(Audit.Id, Last.Id, "True"), new(Audit.Id, clone.Id, "False"),
                new(Last.Id, End.Id), new(clone.Id, End.Id)], []);
        var match = AnnotationMatcher.Match(Save(graph), Prepare(graph with { Edges = graph.Edges.Reverse().ToArray() }));
        CollectionAssert.AreEqual(new[] { Audit.Id }, match.Roots.Marked.ToArray());
    }

    [TestMethod]
    public void ASerializedElisionFlagCannotAuthorizeContractionOfAnArbitraryOperation()
    {
        var transfer = First with { Kind = NodeKind.Transfer };
        var graph = Line(Start, Audit, transfer, End);
        var saved = Save(graph);
        var forged = saved with { Vertices = saved.Vertices.Select(v => v.Id == transfer.Id
            ? v with { OmissibleTransfer = true } : v).ToArray() };
        Assert.AreEqual(AnnotationDisposition.Invalid, AnnotationMatcher.Match(forged,
            Prepare(Line(Start, Audit, End))).Decisions.Single().Disposition);
    }

    [TestMethod]
    public void FixedSeedPermutationPreservesEveryRecordIndependentOfNodeIds()
    {
        var rng = new Random(67);
        var graph = Line(Start, First, Audit, Last, End);
        var saved = Save(graph, roots: new() { Marked = [First.Id, Audit.Id], GrayRoots = [Last.Id] }, selection: Audit.Id);
        for (var i = 0; i < 50; i++)
        {
            var names = graph.Nodes.Select(n => n.Id).OrderBy(_ => rng.Next()).ToArray();
            var map = graph.Nodes.Select((n,j) => (n.Id, New: names[j])).ToDictionary(n => n.Id, n => n.New);
            var current = graph with { Nodes = graph.Nodes.Select(n => n with { Id = map[n.Id] }).OrderBy(_ => rng.Next()).ToArray(),
                Edges = graph.Edges.Select(e => e with { From = map[e.From], To = map[e.To] }).OrderBy(_ => rng.Next()).ToArray() };
            var prepared = Prepare(current);
            var match = AnnotationMatcher.Match(saved, prepared);
            CollectionAssert.AreEquivalent(new[] { map[First.Id], map[Audit.Id] }, match.Roots.Marked.ToArray());
            CollectionAssert.AreEqual(new[] { map[Last.Id] }, match.Roots.GrayRoots.ToArray());
            Assert.AreEqual(map[Audit.Id], match.Selected);
            Assert.AreEqual(View, match.Viewport);
            Assert.AreEqual(4, match.Decisions.Length);
            var replay = AnnotationMatcher.Match(AnnotationMatcher.Capture(prepared, match.Roots, match.Selected, match.Viewport), prepared);
            Assert.AreEqual(4, replay.Decisions.Count(d => d.Disposition == AnnotationDisposition.Applied));
            Assert.IsNull(AnnotationMatcher.Match(saved, Prepare(current, layout: new string('C', 64))).Viewport);
        }
    }
}
