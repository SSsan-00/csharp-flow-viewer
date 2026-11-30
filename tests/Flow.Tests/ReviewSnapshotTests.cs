using Flow.Desktop;
using Flow.Model;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static Flow.Desktop.UnannotatedNodeNavigation;

namespace Flow.Tests;

[TestClass]
public sealed class ReviewSnapshotTests
{
    private const string File = @"C:\fixture\source.js";

    [TestMethod]
    public void SnapshotMatchesIndependentOldScanForShuffledSyntheticGraphs()
    {
        var random = new Random(6100);
        for (var seed = 0; seed < 35; ++seed)
        {
            var inputs = Enumerable.Range(0, seed % 9).Select(id => MakeInput(random, id)).ToArray();
            var partial = seed % 6 == 0;
            var legacy = Oracle(inputs, partial);
            foreach (var shuffled in new[] { inputs, inputs.OrderBy(_ => random.Next()).ToArray() })
            {
                var reviews = shuffled.Select(input => new ReviewEntry(input.Id, input.Scope,
                    Collect(input.Graph, File, 40, input.Explicit, input.Automatic, input.Gray, default))).ToArray();
                var snapshot = BuildSnapshot(reviews, partial, indexTargets: true, default);
                Assert.AreEqual(legacy.Coverage, snapshot.Coverage);
                CollectionAssert.AreEqual(legacy.Targets, snapshot.Targets);
                Assert.AreEqual(snapshot.Coverage, BuildSnapshot(reviews, partial, indexTargets: false, default).Coverage);
                var origins = legacy.Targets.Select(target => target.Position).Concat(
                    Enumerable.Range(0, 42).SelectMany(offset => new Position[]
                    {
                        new(offset, int.MinValue, default, ""), new(offset, int.MaxValue, default, "")
                    }));
                foreach (var origin in origins)
                {
                    ReviewTarget? previous = legacy.Targets.Reverse().Cast<ReviewTarget?>()
                        .FirstOrDefault(candidate => Earlier(candidate!.Value.Position, origin) < 0);
                    ReviewTarget? next = legacy.Targets.Cast<ReviewTarget?>()
                        .FirstOrDefault(candidate => Earlier(candidate!.Value.Position, origin) > 0);
                    Assert.AreEqual(previous, FindTarget(snapshot.Targets, origin, false), $"seed={seed}, previous {origin}");
                    Assert.AreEqual(next, FindTarget(snapshot.Targets, origin, true), $"seed={seed}, next {origin}");
                }
            }
        }
    }

    [TestMethod]
    public void DuplicateToneAndRankRemainCorrectWhenTheirContributionsAreRemoved()
    {
        var one = new Input(1, new(0, 90, 1),
            new([Node("auto", 5), Node("z", 10), Node("a", 10), Node("second-span", 10, length: 3)], [], []),
            [], ["auto"], []);
        var two = new Input(2, new(1, 45, 1), new([Node("gray", 5), Node("narrow", 10)], [], []), [], [], ["gray"]);
        var three = new Input(3, new(0, 45, 1),
            new([Node("explicit", 5), Node("narrow-earlier", 10), Node("other-kind", 10, kind: NodeKind.Condition),
                Node("other-label", 10, label: "次")], [], [], IsPartial: true), ["explicit"], ["explicit"], ["explicit"]);

        var withAll = Build(one, two, three);
        Assert.AreEqual(new ReviewCoverage(5, 1, 0, true), withAll.Coverage);
        Assert.AreEqual("narrow-earlier", withAll.Targets[0].NodeId);
        Assert.AreEqual(4, withAll.Targets.Length);
        Assert.IsNull(withAll.Coverage.Percent);
        var withoutExplicit = Build(one, two);
        Assert.AreEqual(new ReviewCoverage(3, 0, 1, false), withoutExplicit.Coverage);
        Assert.AreEqual("narrow", withoutExplicit.Targets[0].NodeId);
        var withoutGray = Build(one);
        Assert.AreEqual(new ReviewCoverage(3, 1, 0, false), withoutGray.Coverage);
        Assert.AreEqual("a", withoutGray.Targets[0].NodeId);
        var cleared = Build(one with { Automatic = [] }, two with { Gray = [] }, three with { Explicit = [], Gray = [], Automatic = [] });
        Assert.AreEqual(new ReviewCoverage(5, 0, 0, true), cleared.Coverage);
        Assert.AreEqual("explicit", cleared.Targets[0].NodeId);

        static ReviewSnapshot Build(params Input[] inputs) =>
            BuildSnapshot(inputs.Select(input => new ReviewEntry(input.Id, input.Scope,
                Collect(input.Graph, File, 40, input.Explicit, input.Automatic, input.Gray, default))).ToArray(), false, true, default);
    }

    [TestMethod]
    public void CanceledSnapshotBuildCannotCompleteEvenWithNoEntries()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.ThrowsExactly<OperationCanceledException>(() => BuildSnapshot([], false, true, cancellation.Token));
        Assert.ThrowsExactly<OperationCanceledException>(() => BuildSnapshot([], false, false, cancellation.Token));
    }

    private sealed record Input(int Id, SourceRange Scope, FlowDiagram Graph, HashSet<string> Explicit,
        HashSet<string> Automatic, HashSet<string> Gray);

    private static Input MakeInput(Random random, int id)
    {
        var nodes = Enumerable.Range(0, random.Next(10, 65)).Select(index =>
        {
            var bucket = random.Next(19);
            var node = Node($"n{index:D2}", bucket - 1, random.Next(0, 44), (NodeKind)random.Next(7),
                new[] { "同じ", "", "a", "A", "🦊" }[bucket % 5]);
            return node with
            {
                IsReachable = random.Next(5) != 0,
                Source = random.Next(12) switch
                {
                    0 => null,
                    1 => node.Source! with { FilePath = @"C:\fixture\other.js" },
                    2 => node.Source! with { FilePath = File.ToUpperInvariant() },
                    _ => node.Source
                }
            };
        }).OrderBy(_ => random.Next()).ToArray();
        return new Input(id, new(random.Next(3), random.Next(4, 7), 1), new(nodes, [], [], random.Next(5) == 0),
            Sample(9), Sample(4), Sample(7));
        HashSet<string> Sample(int every) => nodes.Where(_ => random.Next(every) == 0).Select(node => node.Id).ToHashSet();
    }

    // Independent linear oracle for original Collect / Summarize / cross-diagram navigation.
    private static (ReviewCoverage Coverage, ReviewTarget[] Targets) Oracle(Input[] inputs, bool partial)
    {
        var raw = new List<(Input Entry, FlowNode Node, Position Spot, int Tone)>();
        foreach (var entry in inputs)
        foreach (var node in entry.Graph.Nodes)
        {
            if (node.Source is not { } source || source.Length <= 0 || source.Offset < 0 || source.Offset + source.Length > 40
                || source.FilePath is not null && !File.Equals(source.FilePath, StringComparison.OrdinalIgnoreCase)
                || !node.IsReachable || node.Kind is NodeKind.Start or NodeKind.End or NodeKind.Junction) continue;
            var tone = entry.Explicit.Contains(node.Id) ? 3 : entry.Gray.Contains(node.Id) ? 2 : entry.Automatic.Contains(node.Id) ? 1 : 0;
            raw.Add((entry, node, new(source.Offset, source.Length, node.Kind, node.Label), tone));
        }
        var marked = 0;
        var gray = 0;
        var targets = new List<ReviewTarget>();
        foreach (var group in raw.GroupBy(row => row.Spot))
        {
            var tone = group.Max(row => row.Tone);
            if (tone == 2) ++gray;
            else if (tone > 0) ++marked;
            else
            {
                var best = group.OrderBy(row => row.Entry.Scope.Length).ThenBy(row => row.Entry.Scope.Offset)
                    .ThenBy(row => row.Entry.Id).ThenBy(row => row.Node.Id, StringComparer.Ordinal).First();
                targets.Add(new(group.Key, best.Entry.Id, best.Node.Id));
            }
        }
        targets.Sort((left, right) => Earlier(left.Position, right.Position));
        return (new(targets.Count + marked + gray, marked, gray, partial || inputs.Any(input => input.Graph.IsPartial)), targets.ToArray());
    }

    private static int Earlier(Position left, Position right)
    {
        if (left.Offset != right.Offset) return left.Offset.CompareTo(right.Offset);
        if (left.Length != right.Length) return left.Length.CompareTo(right.Length);
        if (left.Kind != right.Kind) return ((int)left.Kind).CompareTo((int)right.Kind);
        return StringComparer.Ordinal.Compare(left.Label, right.Label);
    }

    private static FlowNode Node(string id, int offset, int length = 2, NodeKind kind = NodeKind.Call, string label = "処理")
        => new(id, kind, label, new(offset, length, 1));
}
