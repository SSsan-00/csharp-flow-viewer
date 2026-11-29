using Flow.Analysis;
using Flow.Model;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Flow.Tests;

[TestClass]
public sealed class ControlFlowMarkProperties
{
    private static readonly string[] Names = ["A", "B", "Done"];

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void MarkedCallsMatchAllSimplePathsThroughTheSourceProgram(bool alternateEntry)
    {
        // Each of the four branch arms can jump to A, B or Done: 3^4 programs.
        var graphs = Enumerable.Range(0, 81).Select(i => new[] { i % 3, i / 3 % 3, i / 9 % 3, i / 27 }).ToArray();
        var methods = graphs.Select((arms, i) => Method(i, arms, alternateEntry));
        var file = AnalysisTests.File("class Demo { void A() {} void B() {} void Done() {} " + string.Join("\n", methods) + "}");
        for (var i = 0; i < graphs.Length; i++)
        {
            var graph = file.Analyze(file.Methods.Single(m => m.Name == $"Run{i}").Id);
            var calls = Calls(graph);
            var mandatory = CommonPaths(graphs[i], alternateEntry);
            var sample = $"entry={(alternateEntry ? "A|B" : "A")}, arms={string.Join(",", graphs[i])}";
            foreach (var (call, vertex) in calls.Select((node, index) => (node, index)))
                Assert.AreEqual(mandatory[vertex].HasValue, call.IsReachable, $"{sample}, {call.Label}");

            for (var marks = 1; marks < 8; marks++)
            {
                var expected = marks; // Explicit marks remain even on unreachable nodes.
                var roots = new HashSet<string>();
                for (var v = 0; v < Names.Length; v++)
                    if ((marks & (1 << v)) != 0)
                    {
                        roots.Add(calls[v].Id);
                        expected |= mandatory[v] ?? 0;
                    }
                Assert.AreEqual(expected, MarkedCalls(graph, calls, roots), $"{sample}, marked={marks}");
            }
        }
    }

    [TestMethod]
    public void AddingABypassIsDetectedAsLossOfAMandatoryCall()
    {
        int[] arms = [1, 1, 2, 2]; // A -> B -> Done.
        var file = AnalysisTests.File("class Demo { void A() {} void B() {} void Done() {} " + Method(0, arms, false) + "}");
        var graph = file.Analyze(file.Methods.Single(m => m.Name == "Run0").Id);
        var calls = Calls(graph);
        var expected = CommonPaths(arms, false)[2]!.Value;
        Assert.AreEqual(0b111, expected);
        Assert.AreEqual(expected, MarkedCalls(graph, calls, [calls[2].Id]));

        var bypass = graph with { Edges = [.. graph.Edges, new FlowEdge(calls[0].Id, calls[2].Id)] };
        Assert.AreEqual(expected & ~0b010, MarkedCalls(bypass, calls, [calls[2].Id]));
    }

    private static string Method(int id, int[] arms, bool alternateEntry) => $$"""
        void Run{{id}}(bool entry, bool left, bool right) {
            {{(alternateEntry ? "if (entry) goto L1;" : "")}}
            L0: A(); if (left) goto L{{arms[0]}}; goto L{{arms[1]}};
            L1: B(); if (right) goto L{{arms[2]}}; goto L{{arms[3]}};
            L2: Done();
        }
        """;

    private static FlowNode[] Calls(FlowDiagram graph) =>
        Names.Select(name => graph.Nodes.Single(n => n.Kind == NodeKind.Call && n.Label == $"Demo.{name}()")).ToArray();

    private static int MarkedCalls(FlowDiagram graph, FlowNode[] calls, HashSet<string> roots)
    {
        var visible = new NodeAnnotations { Marked = roots }.VisibleMarks(graph);
        return calls.Select((call, i) => visible.Contains(call.Id) ? 1 << i : 0).Sum();
    }

    // Removing a cycle never introduces a visit. A path that avoids a call has a simple witness.
    private static int?[] CommonPaths(int[] arms, bool alternateEntry)
    {
        var common = new int?[Names.Length];
        Visit(0, 0);
        if (alternateEntry) Visit(1, 0);
        return common;

        void Visit(int v, int path)
        {
            if ((path & (1 << v)) != 0) return;
            path |= 1 << v;
            common[v] = (common[v] ?? path) & path;
            if (v == 2) return;
            Visit(arms[2 * v], path);
            Visit(arms[2 * v + 1], path);
        }
    }
}
