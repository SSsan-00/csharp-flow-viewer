using System.Diagnostics;
using Flow.Model;

const int size = 5_000;
var nodes = Enumerable.Range(0, size).Select(i => new FlowNode(
    $"n{i}", i == 0 ? NodeKind.Start : NodeKind.Call, "", null)).ToArray();
var diagram = new FlowDiagram(nodes, Enumerable.Range(1, size - 1)
    .Select(i => new FlowEdge(nodes[(i - 1) / 2].Id, nodes[i].Id)).ToArray(), []);
var sparse = Enumerable.Range(0, 200).Select(i => new NodeAnnotations { GrayRoots = [nodes[2500 + i].Id] }).ToArray();
var disconnected = diagram with
{
    Nodes = [.. nodes, new FlowNode("cycle1", NodeKind.Call, "", null), new FlowNode("cycle2", NodeKind.Call, "", null)],
    Edges = [.. diagram.Edges, new FlowEdge("cycle1", "cycle2"), new FlowEdge("cycle2", "cycle1"), new FlowEdge("cycle2", nodes[1].Id)]
};
var cycle = new NodeAnnotations { GrayRoots = ["cycle1"] };
var dense = new NodeAnnotations { GrayRoots = [nodes[0].Id] };
Measure("new diagram, 1 leaf", 200, i => sparse[i % sparse.Length].GrayNodes(diagram with { }).Count, 1);
Measure("same diagram, 1 leaf", 200, i => sparse[i % sparse.Length].GrayNodes(diagram).Count, 1);
Measure("same diagram, all descendants", 200, _ => dense.GrayNodes(diagram).Count, size);
Measure("same diagram, unrelated disconnected cycle", 200, i => sparse[i % sparse.Length].GrayNodes(disconnected).Count, 1);
Measure("same diagram, disconnected root", 200, _ => cycle.GrayNodes(disconnected).Count, 2);

static void Measure(string name, int iterations, Func<int, int> run, int expected)
{
    for (var i = 0; i < 100; i++) Check(i);
    var time = new double[iterations];
    var bytes = new long[iterations];
    for (var i = 0; i < iterations; i++)
    {
        var start = Stopwatch.GetTimestamp();
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        Check(i);
        bytes[i] = GC.GetAllocatedBytesForCurrentThread() - allocated;
        time[i] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
    }
    Array.Sort(time);
    Array.Sort(bytes);
    Console.WriteLine($"{name}: p50={time[iterations / 2 - 1]:F3} us, p95={time[iterations * 95 / 100 - 1]:F3} us, median={bytes[iterations / 2 - 1]} B");

    void Check(int i)
    {
        var count = run(i);
        if (count != expected) throw new InvalidOperationException($"{name}: expected {expected} colors, got {count}");
    }
}
