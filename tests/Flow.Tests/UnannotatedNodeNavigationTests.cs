using Flow.Desktop;
using Flow.Model;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Flow.Tests;

[TestClass]
public sealed class UnannotatedNodeNavigationTests
{
    private const string File = @"C:\Project\Review.cshtml";

    [TestMethod]
    public void AnnotationInAnotherDiagramSuppressesOnlyTheEquivalentAction()
    {
        var reviewed = UnannotatedNodeNavigation.Collect(new([Node("marked", 30, label: "Save()")], [], []),
            File, 100, new NodeAnnotations { Marked = ["marked"] }, CancellationToken.None).Reviewed;
        var sorted = Eligible(new([Node("duplicate", 30, label: "Save()"), Node("different", 30, label: "Send()")], [], []));
        var start = new UnannotatedNodeNavigation.Position(0, int.MinValue, default, "");
        Assert.AreEqual("different", UnannotatedNodeNavigation.Find(sorted, start, true, reviewed)?.Id);
        Assert.IsNull(UnannotatedNodeNavigation.Find(sorted, UnannotatedNodeNavigation.Position.For(sorted[^1]), false, reviewed));
    }

    [TestMethod]
    public void EffectiveMarksAndGrayAreExcludedWithoutChangingTheRoots()
    {
        var graph = new FlowDiagram(
            [Node("entry", 0, NodeKind.Start), Node("upstream", 10), Node("marked", 20), Node("available", 30),
             Node("gray-root", 40), Node("gray-child", 50)],
            [new("entry", "upstream"), new("upstream", "marked"), new("marked", "available"),
             new("available", "gray-root"), new("gray-root", "gray-child")],
            []);
        var annotations = new NodeAnnotations { Marked = ["marked"], GrayRoots = ["gray-root"] };
        CollectionAssert.AreEqual(new[] { "available" }, Eligible(graph, annotations).Select(node => node.Id).ToArray());
        CollectionAssert.AreEqual(new[] { "marked" }, annotations.Marked.ToArray());
        CollectionAssert.AreEqual(new[] { "gray-root" }, annotations.GrayRoots.ToArray());
        CollectionAssert.AreEqual(new[] { "upstream", "marked", "available", "gray-root", "gray-child" },
            Eligible(graph).Select(node => node.Id).ToArray());
    }

    [TestMethod]
    public void SourceOrderAndDuplicateSpotsAreStableInBothDirections()
    {
        var sorted = Eligible(new(
            [Node("late", 60), Node("two", 30, label: "second"), Node("dupe", 30, label: "first"),
             Node("a", 30, label: "first"), Node("early", 10)], [], []));
        CollectionAssert.AreEqual(new[] { "early", "a", "two", "late" }, sorted.Select(node => node.Id).ToArray());
        Assert.AreEqual("two", Next(sorted, sorted[1])?.Id);
        Assert.AreEqual("a", Next(sorted, sorted[2], forward: false)?.Id);
        Assert.IsNull(Next(sorted, sorted[^1]));
        Assert.IsNull(Next(sorted, sorted[0], forward: false));
        Assert.AreEqual("early", UnannotatedNodeNavigation.Find(sorted, new(0, int.MinValue, default, ""), true)?.Id);
        Assert.AreEqual("late", UnannotatedNodeNavigation.Find(sorted, new(100, int.MaxValue, default, ""), false)?.Id);
    }

    [TestMethod]
    public void InvalidOrSyntheticAnchorsAndNodesInOtherFilesAreNotCandidates()
    {
        var valid = Node("local", 95);
        var sorted = Eligible(new(
            [valid with { Source = valid.Source! with { FilePath = File.ToUpperInvariant() } },
             Node("foreign", 4) with { Source = new(4, 5, 1, @"C:\Project\Other.cshtml") },
             Node("not-mapped", 9) with { Source = null }, Node("unreachable", 14) with { IsReachable = false },
             Node("outside", 96), Node("empty", 60) with { Source = new(60, 0, 1) },
             Node("start", 65, NodeKind.Start), Node("end", 80, NodeKind.End), Node("junction", 90, NodeKind.Junction)], [], []));
        Assert.AreEqual("local", sorted.Single().Id);
    }

    [TestMethod]
    public void CanceledCollectionDoesNotProduceCandidates()
    {
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.ThrowsExactly<OperationCanceledException>(() =>
            UnannotatedNodeNavigation.Collect(new([Node("available", 30)], [], []), File, 100, null, canceled.Token));
    }

    private static FlowNode Node(string id, int offset, NodeKind kind = NodeKind.Call, string? label = null) =>
        new(id, kind, label ?? id, new(offset, 5, 1));

    private static FlowNode[] Eligible(FlowDiagram graph, NodeAnnotations? annotations = null) =>
        UnannotatedNodeNavigation.Collect(graph, File, 100, annotations, CancellationToken.None).Candidates;

    private static FlowNode? Next(FlowNode[] sorted, FlowNode origin, bool forward = true) =>
        UnannotatedNodeNavigation.Find(sorted, UnannotatedNodeNavigation.Position.For(origin), forward);
}
