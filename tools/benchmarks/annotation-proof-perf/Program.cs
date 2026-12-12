using System.Diagnostics;
using Flow.Model;

const int size = 5000;
var text = new string('x', size);
var layout = new string('A', 64);
var scope = new AnnotationScope("project", "file.cs", "C#", "Debug", "net9.0", "all", layout, AnnotationMatcher.InputHash(text), true);
var owner = new AnnotationOwner("F", 0, size, "CSharp.Method");
var nodes = Enumerable.Range(0, size).Select(i => new FlowNode($"n{i}", i == 0 ? NodeKind.Start : NodeKind.Call, "", new SourceRange(i, 1, 1))).ToArray();
var graph = new FlowDiagram(nodes, Enumerable.Range(1, size - 1).Select(i => new FlowEdge(nodes[i - 1].Id, nodes[i].Id)).ToArray(), []);
var current = AnnotationMatcher.Prepare(scope, owner, AnnotationMatcher.Projection, layout, text, graph);
var cases = args.Length == 0 ? new[] { 1, 100, 1000, 5000 } : args.Select(int.Parse).ToArray();
foreach (var count in cases)
{
    var roots = nodes.Skip(size - count).Select(n => n.Id).ToHashSet();
    var saved = AnnotationMatcher.Capture(current, new NodeAnnotations { Marked = roots }, null, null);
    for (int i = 0; i < 2; ++i) Run();
    var elapsed = new double[20];
    var bytes = new long[elapsed.Length];
    for (int i = 0; i < elapsed.Length; ++i)
    {
        var at = Stopwatch.GetTimestamp();
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        Run();
        bytes[i] = GC.GetAllocatedBytesForCurrentThread() - allocated;
        elapsed[i] = Stopwatch.GetElapsedTime(at).TotalMilliseconds;
    }
    Array.Sort(elapsed);
    Array.Sort(bytes);
    Console.WriteLine($"{count} roots: p50={(elapsed[9]+elapsed[10])/2:F3} ms, p95={elapsed[18]:F3} ms, max={elapsed[^1]:F3} ms, median bytes={bytes[9]:N0}");
    void Run()
    {
        var result = AnnotationMatcher.Match(saved, current);
        if (!result.Roots.Marked.SetEquals(roots) || result.Decisions.Length != count)
            throw new InvalidDataException($"Mark mismatch: {count}");
    }
}
