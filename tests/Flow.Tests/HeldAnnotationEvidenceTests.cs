using System.Text.Json;
using Flow.Model;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Flow.Tests;

[TestClass]
public sealed class HeldAnnotationEvidenceTests
{
    private const string Source = "bool F(bool b){ if(b){ audit(); return true; } write(); return false; }";
    private static readonly PreviewViewport OldView = new(13, -27, 1.25);

    private static PreparedAnnotationDiagram Graph(bool before)
    {
        FlowNode Node(string id, string slice, NodeKind role = NodeKind.Call) =>
            new(id, role, "", new(Source.IndexOf(slice, StringComparison.Ordinal), slice.Length, 1));
        var condition = Node("guard", "if(b)", NodeKind.Condition);
        var audit = Node(before ? "a" : "new-a", "audit()");
        var write = Node(before ? "w" : "new-w", "write()");
        var nodes = new List<FlowNode> { new("start", NodeKind.Start, "", null), condition, audit, write,
            new("end", NodeKind.End, "", null) };
        var edges = new List<FlowEdge> { new("start", "guard"), new("guard", audit.Id, "True"), new("guard", write.Id, "False") };
        if (before)
        {
            nodes.Add(Node("ret1", "return true;", NodeKind.Transfer));
            nodes.Add(Node("ret2", "return false;", NodeKind.Transfer));
            edges.AddRange([new(audit.Id, "ret1"), new(write.Id, "ret2"), new("ret1", "end"), new("ret2", "end")]);
        }
        else edges.AddRange([new(audit.Id, "end"), new(write.Id, "end")]);
        var scope = new AnnotationScope("project", "test.cs", "C#", "Release", "net9.0", "all",
            new string('D', 64), AnnotationMatcher.InputHash(Source), true);
        return AnnotationMatcher.Prepare(scope, new("F(bool)", 0, Source.Length, "method"),
            before ? AnnotationMatcher.Pre63Projection : AnnotationMatcher.Projection, new string(before ? 'A' : 'B', 64),
            Source, new(nodes, edges, []));
    }

    [TestMethod]
    public void MixedRootsRetainOnlyUnresolvedOldIdsAndTheirGraph()
    {
        var current = Graph(before: false);
        var old = AnnotationMatcher.Capture(Graph(before: true), new() { Marked = ["a", "ret1"], GrayRoots = ["w", "ret2"] },
            "ret1", OldView);
        var match = AnnotationMatcher.Match(old, current);
        CollectionAssert.AreEqual(new[] { "new-a" }, match.Roots.Marked.ToArray());
        CollectionAssert.AreEqual(new[] { "new-w" }, match.Roots.GrayRoots.ToArray());
        Assert.IsNull(match.Selected);
        var held = HeldAnnotationEvidence.From(old, match);
        Assert.IsNotNull(held);
        CollectionAssert.AreEqual(new[] { "ret1" }, held.Marked);
        CollectionAssert.AreEqual(new[] { "ret2" }, held.GrayRoots);
        Assert.AreEqual("ret1", held.Selected);
        Assert.AreEqual(OldView, held.Viewport);
        Assert.AreEqual(old.Scope, held.Scope);
        Assert.AreEqual(old.Owner, held.Owner);
        Assert.AreEqual(old.LayoutHash, held.LayoutHash);
        CollectionAssert.AreEqual(old.Edges, held.Edges);
        CollectionAssert.AreEqual(old.Vertices, held.Vertices);
        Assert.AreEqual(2, old.Marked.Length);
        Assert.AreEqual(2, old.GrayRoots.Length);

        // Reopening, deserializing and closing a second time must not create another held record.
        var reopened = JsonSerializer.Deserialize<AnchoredDiagramState>(JsonSerializer.Serialize(held))!;
        var heldAgain = HeldAnnotationEvidence.From(reopened, AnnotationMatcher.Match(reopened, current));
        Assert.IsNotNull(heldAgain);
        Assert.AreEqual(HeldAnnotationEvidence.Key(held), HeldAnnotationEvidence.Key(heldAgain));
        Assert.AreNotEqual(HeldAnnotationEvidence.Key(held), HeldAnnotationEvidence.Key(held with { Marked = [] }));
    }

    [TestMethod]
    public void IncompatibleCoordinatesRemainSeparateFromAnAcceptedSelection()
    {
        var current = Graph(before: false);
        var saved = AnnotationMatcher.Capture(Graph(before: true), new(), "a", OldView);
        var match = AnnotationMatcher.Match(saved, current);
        Assert.AreEqual("new-a", match.Selected);
        Assert.IsNull(match.Viewport);
        var held = HeldAnnotationEvidence.From(saved, match);
        Assert.IsNotNull(held);
        Assert.IsNull(held.Selected);
        Assert.AreEqual(OldView, held.Viewport);
        Assert.IsEmpty(held.Marked);
        Assert.IsEmpty(held.GrayRoots);
    }

    [TestMethod]
    public void FullyAcceptedRootsSelectionAndCoordinatesDoNotLeaveAHeldCopy()
    {
        var current = Graph(before: false);
        var saved = AnnotationMatcher.Capture(current, new() { Marked = ["new-a"], GrayRoots = ["new-w"] }, "guard", OldView);
        var match = AnnotationMatcher.Match(saved, current);
        Assert.IsTrue(match.Decisions.All(d => d.Disposition == AnnotationDisposition.Applied));
        Assert.AreEqual(OldView, match.Viewport);
        Assert.IsNull(HeldAnnotationEvidence.From(saved, match));
    }
}
