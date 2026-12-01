using System.Security.Cryptography;
using System.Text;
using Flow.Analysis;
using Flow.Desktop;
using Flow.Mermaid;
using Flow.Model;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Flow.Tests;

[TestClass]
public sealed class LegacyAnnotationRescueTests
{
    private static readonly string Original = Convert.ToHexString(SHA256.HashData("archived v1 bytes"u8));
    private const string Input = "class Demo { bool Review() { int value=1; audit(); return false; } void audit(){} }";

    // Scope and owner are captured by the analyzer in production. These witnesses intentionally
    // use the protocol's literal field order, independently of the proof reader.
    private static LegacyAnnotationProof Witness(Scene scene) => new(1,
        "77b1f2ce0b9e029be89a2720210f4ad8375569eb", Original, scene.Key,
        Convert.ToHexString(SHA256.HashData(Encoding.Unicode.GetBytes(scene.Text))),
        FileViewState.Key("legacy-proof-context-v1", "project", "demo.cs", "C#", "Debug", "net9.0", "all",
            new string('D', 64)),
        FileViewState.Key("legacy-proof-owner-v1", scene.Entry.Signature, scene.Entry.Source.Offset.ToString(),
            scene.Entry.Source.Length.ToString(), "method"));

    private sealed class Scene
    {
        public Scene(string text, string configuration = "Debug")
        {
            Text = text;
            var source = AnalysisTests.File(text);
            Entry = source.Methods.Single(m => m.Name == "Review");
            Analyze = () => source.Analyze(Entry.Id);
            var legacy = Pre63Projection.Reconstruct(Analyze);
            Key = KeyOf(legacy);
            OldAudit = legacy.Nodes.Single(n => n.Kind == NodeKind.Call && n.Source?.Offset == text.IndexOf("audit();", StringComparison.Ordinal)).Id;
            OldReturn = legacy.Nodes.Single(n => n.Kind == NodeKind.Transfer && n.Label == "return").Id;
            Scope = new("project", "demo.cs", "C#", configuration, "net9.0", "all", new string('D', 64),
                AnnotationMatcher.InputHash(text), true);
            Owner = new(Entry.Signature, Entry.Source.Offset, Entry.Source.Length, "method");
            var graph = Analyze();
            Assert.DoesNotContain(n => n.Kind == NodeKind.Transfer, graph.Nodes);
            Assert.AreNotEqual(Key, KeyOf(graph));
            Current = AnnotationMatcher.Prepare(Scope, Owner, AnnotationMatcher.Projection, KeyOf(graph), text, graph);
            Audit = graph.Nodes.Single(n => n.Kind == NodeKind.Call).Id;
        }

        public string Text { get; }
        public string OldAudit { get; }
        public string OldReturn { get; }
        public string Audit { get; }
        public MethodEntry Entry { get; }
        public AnnotationScope Scope { get; }
        public AnnotationOwner Owner { get; }
        public PreparedAnnotationDiagram Current { get; }
        public Func<FlowDiagram> Analyze { get; }
        public string Key { get; }
        private string KeyOf(FlowDiagram graph) => Pre63AnnotationRescue.DiagramKey("demo.cs", Entry, MermaidWriter.Write(graph));

        public LegacyAnnotationReview Rescue(LegacyAnnotationProof? proof, string? marked = null)
        {
            var record = new LegacyAnnotationRecord(Original, Key,
                new() { Marked = [marked ?? OldAudit], GrayRoots = [OldReturn] }, OldAudit, proof);
            return Pre63AnnotationRescue.Reconstruct(Current, Scope, Owner, Text, "demo.cs", Entry, Analyze,
                [record], default).Single();
        }
    }

    [TestMethod]
    public void VerifiedReplayTransfersOnlyTheSurvivingRootAndSelection()
    {
        var scene = new Scene(Input);
        var review = scene.Rescue(Witness(scene));
        Assert.IsTrue(review.HasHistoricalProof);
        Assert.IsTrue(review.Match.Roots.Marked.SetEquals([scene.Audit]));
        Assert.IsEmpty(review.Match.Roots.GrayRoots);
        Assert.AreEqual(scene.Audit, review.Match.Selected);
        Assert.IsNull(review.Match.Viewport);
        Assert.Contains(new AnnotationDecision(scene.OldReturn, AnnotationRootKind.Gray, AnnotationDisposition.Hidden, null),
            review.Match.Decisions);
    }

    [TestMethod]
    public void KeyAloneMaySuggestANewDecisionButCannotColorOrSelect()
    {
        var scene = new Scene(Input);
        var review = scene.Rescue(null);
        Assert.AreEqual(LegacyEvidenceStatus.Missing, review.Evidence);
        Assert.IsEmpty(review.Match.Roots.Marked);
        Assert.IsEmpty(review.Match.Roots.GrayRoots);
        Assert.IsNull(review.Match.Selected);
        Assert.IsTrue(review.Match.Decisions.All(d => d.Disposition == AnnotationDisposition.Insufficient));
        Assert.Contains(new AnnotationDecision(scene.OldAudit, AnnotationRootKind.Mark,
            AnnotationDisposition.Insufficient, scene.Audit), review.Match.Decisions);
    }

    [TestMethod]
    public void SameLengthInvisibleEditAndContextChangeBothReproduceOldKeyWithoutProvingHistory()
    {
        var old = new Scene(Input);
        foreach (var changed in new[] { new Scene(Input.Replace("value=1", "value=2")), new Scene(Input, "Release") })
        {
            Assert.AreEqual(old.Key, changed.Key);
            var result = changed.Rescue(Witness(old));
            Assert.AreEqual(LegacyEvidenceStatus.Mismatch, result.Evidence);
            Assert.IsEmpty(result.Match.Roots.Marked);
            Assert.IsNull(result.Match.Selected);
            Assert.IsTrue(result.Match.Decisions.All(d => d is { Disposition: AnnotationDisposition.InputMismatch, NewId: null }));
        }
    }

    [TestMethod]
    public void RejectsBrokenWitnessAndAMissingOldId()
    {
        var scene = new Scene(Input);
        var witness = Witness(scene);
        byte[] encoded = [.. Encoding.UTF8.GetPreamble(), .. System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(witness)];
        Assert.AreEqual(witness, LegacyAnnotationProof.Read(encoded));
        foreach (var proof in new[] { Witness(scene) with { GeneratorCommit = "unknown" },
            Witness(scene) with { OriginalSha256 = new string('0', 64) },
            LegacyAnnotationProof.Read("{"u8.ToArray()), LegacyAnnotationProof.Read(new byte[17 * 1024]) })
        {
            var result = scene.Rescue(proof);
            Assert.AreEqual(LegacyEvidenceStatus.Mismatch, result.Evidence);
            Assert.IsTrue(result.Match.Decisions.All(d => d.NewId is null));
        }
        var missingId = scene.Rescue(Witness(scene), "old-id-not-in-replay");
        Assert.IsTrue(missingId.Match.Decisions.All(d => d is { Disposition: AnnotationDisposition.Invalid, NewId: null }));
    }

    [TestMethod]
    public void FailedReplayNeverChangesSubsequentNormalProjection()
    {
        var scene = new Scene(Input);
        Assert.ThrowsExactly<InvalidOperationException>(() => Pre63Projection.Reconstruct(() => throw new InvalidOperationException()));
        Assert.DoesNotContain(n => n.Kind == NodeKind.Transfer, scene.Analyze().Nodes);
    }

    [TestMethod]
    public void ReplayUsesPre63TransferMarkersAndUngroupedGuardsForCSharpAndScript()
    {
        const string cs = "class Demo { void Run(bool a, bool b) { while(a) { if(a && b) break; Work(); } return; } void Work(){} }";
        const string js = "function Run(a,b) { while(a) { if(a && b) break; Work(); } return; }";
        var file = AnalysisTests.File(cs);
        var script = new RazorJavaScript(js, "guard.js", [new(js, new(0, js.Length, 1, "guard.js"))]);
        foreach (var analyze in new Func<FlowDiagram>[]
        {
            () => file.Analyze(file.Methods.Single(m => m.Name == "Run").Id),
            () => script.Analyze(script.Entries.Single(e => e.Name == "Run").Id)
        })
        {
            var replay = Pre63Projection.Reconstruct(analyze);
            Assert.Contains(n => n.Kind == NodeKind.Transfer && n.Label == "break", replay.Nodes);
            Assert.Contains(n => n.Kind == NodeKind.Transfer && n.Label.StartsWith("return", StringComparison.Ordinal), replay.Nodes);
            Assert.Contains(n => n.Kind == NodeKind.Condition && n.Label == "b", replay.Nodes);
            var current = analyze();
            Assert.DoesNotContain(n => n.Kind == NodeKind.Transfer, current.Nodes);
            Assert.Contains(n => n.Kind == NodeKind.Condition && n.Label.Contains("&&", StringComparison.Ordinal), current.Nodes);
        }
    }

    [TestMethod]
    public void ServerRenderingReplayRetainsTheOriginalReturnTarget()
    {
        const string text = "@if (Model.Ready) { return; }";
        var page = new RazorSourceFile(text, Path.GetFullPath("Legacy.cshtml"));
        var old = Pre63Projection.Reconstruct(() => page.Analyze(-1));
        var node = old.Nodes.Single(n => n.Kind == NodeKind.Transfer && n.Label == "return");
        Assert.AreEqual("return;", text.Substring(node.Source!.Offset, node.Source.Length));
        Assert.AreEqual(NodeKind.End, old.Nodes.Single(n => n.Id == old.Edges.Single(e => e.From == node.Id).To).Kind);
        Assert.DoesNotContain(n => n.Kind == NodeKind.Transfer, page.Analyze(-1).Nodes);
    }
}
