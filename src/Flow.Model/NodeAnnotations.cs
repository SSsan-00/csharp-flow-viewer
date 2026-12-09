using System.Runtime.CompilerServices;

namespace Flow.Model;

public sealed class NodeAnnotations
{
    private static readonly ConditionalWeakTable<FlowDiagram, Lazy<UpstreamMarkIndex>> upstreamIndexes = new();

    private static readonly ConditionalWeakTable<FlowDiagram, Lazy<GrayIndex>> grayIndexes = new();

    public HashSet<string> Marked { get; init; } = [];
    public HashSet<string> GrayRoots { get; init; } = [];

    public HashSet<string> VisibleMarks(FlowDiagram diagram) => Marked.Count == 0 ? []
        : upstreamIndexes.GetValue(diagram, static graph => new Lazy<UpstreamMarkIndex>(() => new(graph))).Value.WithUpstream(Marked);

    private sealed class UpstreamMarkIndex
    {
        private readonly string[] ids;
        private readonly Dictionary<string, int> index;
        private readonly int[] dominators;

        public UpstreamMarkIndex(FlowDiagram diagram)
        {
            var nodes = diagram.Nodes.Where(node => node.IsReachable).ToArray();
            ids = ["", .. nodes.Select(node => node.Id)];
            index = nodes.Select((node, i) => (node.Id, Vertex: i + 1))
                .ToDictionary(item => item.Id, item => item.Vertex, StringComparer.Ordinal);
            var outgoing = Enumerable.Range(0, ids.Length).Select(_ => new List<int>()).ToArray();
            var incoming = Enumerable.Range(0, ids.Length).Select(_ => new List<int>()).ToArray();
            foreach (var edge in diagram.Edges)
                if (edge.IsReachable && index.TryGetValue(edge.From, out var from) && index.TryGetValue(edge.To, out var to))
                    Connect(from, to);

            // A Start reached from another visible node (e.g. Razor's render start) is not another entry.
            foreach (var node in nodes)
            {
                var vertex = index[node.Id];
                if (node.IsIndependentEntry || node.Kind == NodeKind.Start && incoming[vertex].Count == 0)
                    Connect(0, vertex);
            }
            var order = ReversePostorder(outgoing);
            dominators = ImmediateDominators(order, Ranks(order, ids.Length), incoming);

            void Connect(int from, int to)
            {
                outgoing[from].Add(to);
                incoming[to].Add(from);
            }
        }

        public HashSet<string> WithUpstream(IReadOnlySet<string> marks)
        {
            var result = new HashSet<string>(marks, StringComparer.Ordinal);
            var seen = new bool[ids.Length];
            foreach (var id in marks)
            {
                if (!index.TryGetValue(id, out var vertex)) continue;
                for (var parent = dominators[vertex]; parent > 0 && !seen[parent]; parent = dominators[parent])
                {
                    seen[parent] = true;
                    result.Add(ids[parent]);
                }
            }
            return result;
        }
    }

    public HashSet<string> GrayNodes(FlowDiagram diagram) => GrayRoots.Count == 0 ? []
        : grayIndexes.GetValue(diagram, static graph => new Lazy<GrayIndex>(() => new(graph))).Value.WithRoots(GrayRoots);

    private sealed class GrayIndex
    {
        private readonly Dictionary<string, int> ids = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> caseBranches = new(StringComparer.Ordinal);
        private readonly (int Start, int End)[] intervals;
        private readonly string?[] orderedIds;
        private readonly List<int>?[]? disconnectedGraph;
        private readonly string?[]? disconnectedIds;

        public GrayIndex(FlowDiagram diagram)
        {
            var outgoing = new List<List<int>> { new() };
            var incoming = new List<List<int>> { new() };
            foreach (var node in diagram.Nodes)
            {
                Id(node.Id);
                if (node.IsCaseTest) caseBranches[node.Id] = AddVertex();
            }
            foreach (var edge in diagram.Edges)
            {
                if (!edge.IsReachable) continue;
                var from = Id(edge.From);
                // Split matching edges of a case through one synthetic cut vertex.
                if (edge.Label == "True" && caseBranches.TryGetValue(edge.From, out var branch))
                {
                    if (incoming[branch].Count == 0) Connect(from, branch);
                    from = branch;
                }
                Connect(from, Id(edge.To));
            }
            foreach (var node in diagram.Nodes)
                if (node.IsReachable && (node.Kind == NodeKind.Start || incoming[ids[node.Id]].Count == 0))
                    Connect(0, Id(node.Id));

            var order = ReversePostorder(outgoing);
            var rank = Ranks(order, outgoing.Count);
            var parents = ImmediateDominators(order, rank, incoming);
            var sizes = new int[outgoing.Count];
            foreach (var vertex in order) sizes[vertex] = 1;
            for (var i = order.Count - 1; i > 0; i--)
                sizes[parents[order[i]]] += sizes[order[i]];
            // A dominator precedes its children in reverse postorder. Give each
            // child a disjoint slice of its parent's interval after the parent itself.
            intervals = new (int, int)[outgoing.Count];
            intervals[0] = (0, order.Count);
            var next = new int[outgoing.Count];
            for (var i = 1; i < order.Count; i++)
            {
                var vertex = order[i];
                var parent = parents[vertex];
                var start = intervals[parent].Start + 1 + next[parent];
                intervals[vertex] = (start, start + sizes[vertex]);
                next[parent] += sizes[vertex];
            }

            orderedIds = new string?[order.Count];
            if (order.Count != outgoing.Count)
            {
                disconnectedGraph = new List<int>?[outgoing.Count];
                disconnectedIds = new string?[outgoing.Count];
                Predicate<int> isReachable = vertex => rank[vertex] >= 0;
                for (var vertex = 0; vertex < outgoing.Count; vertex++)
                {
                    if (isReachable(vertex)) continue;
                    var children = outgoing[vertex];
                    children.RemoveAll(isReachable);
                    disconnectedGraph[vertex] = children;
                }
            }
            foreach (var (id, vertex) in ids)
                if (rank[vertex] >= 0) orderedIds[intervals[vertex].Start] = id;
                else disconnectedIds![vertex] = id;

            int Id(string id)
            {
                if (!ids.TryGetValue(id, out var vertex)) ids.Add(id, vertex = AddVertex());
                return vertex;
            }

            int AddVertex()
            {
                outgoing.Add([]);
                incoming.Add([]);
                return outgoing.Count - 1;
            }

            void Connect(int from, int to)
            {
                outgoing[from].Add(to);
                incoming[to].Add(from);
            }
        }

        public HashSet<string> WithRoots(IReadOnlySet<string> roots)
        {
            var result = new HashSet<string>(roots, StringComparer.Ordinal);
            var spans = new List<(int Start, int End)>(roots.Count);
            Queue<int>? pending = null;
            foreach (var root in roots)
            {
                if (!ids.TryGetValue(root, out var vertex)) continue;
                vertex = caseBranches.GetValueOrDefault(root, vertex);
                if (intervals[vertex].End != 0) spans.Add(intervals[vertex]);
                else (pending ??= new()).Enqueue(vertex);
            }
            spans.Sort();
            var end = 0;
            foreach (var span in spans)
            {
                for (var i = Math.Max(end, span.Start); i < span.End; i++)
                    if (orderedIds[i] is { } id) result.Add(id);
                end = Math.Max(end, span.End);
            }

            // Unreachable vertices have no dominator. Preserve the original
            // downstream walk for them, including disconnected cycles.
            if (pending is { Count: > 0 })
            {
                var seen = new bool[intervals.Length];
                while (pending.TryDequeue(out var vertex))
                {
                    if (seen[vertex]) continue;
                    seen[vertex] = true;
                    if (disconnectedIds![vertex] is { } id) result.Add(id);
                    foreach (var child in disconnectedGraph![vertex]!) pending.Enqueue(child);
                }
            }
            return result;
        }
    }

    private static int[] Ranks(IReadOnlyList<int> order, int count)
    {
        var ranks = Enumerable.Repeat(-1, count).ToArray();
        for (var i = 0; i < order.Count; ++i) ranks[order[i]] = i;
        return ranks;
    }

    private static List<int> ReversePostorder(IReadOnlyList<List<int>> outgoing)
    {
        var seen = new bool[outgoing.Count];
        var postorder = new List<int>(outgoing.Count);
        var stack = new Stack<(int Vertex, int Next)>();
        seen[0] = true;
        stack.Push((0, 0));
        while (stack.TryPop(out var frame))
        {
            var neighbors = outgoing[frame.Vertex];
            if (frame.Next == neighbors.Count)
            {
                postorder.Add(frame.Vertex);
                continue;
            }
            stack.Push((frame.Vertex, frame.Next + 1));
            var next = neighbors[frame.Next];
            if (seen[next]) continue;
            seen[next] = true;
            stack.Push((next, 0));
        }
        postorder.Reverse();
        return postorder;
    }

    private static int[] ImmediateDominators(IReadOnlyList<int> rpo, int[] rank, IReadOnlyList<List<int>> incoming)
    {
        var dominator = Enumerable.Repeat(-1, incoming.Count).ToArray();
        dominator[0] = 0;
        var changed = true;
        while (changed)
        {
            changed = false;
            for (var i = 1; i < rpo.Count; ++i)
            {
                var vertex = rpo[i];
                var parent = -1;
                foreach (var predecessor in incoming[vertex])
                {
                    if (dominator[predecessor] < 0) continue;
                    parent = parent < 0 ? predecessor : Intersect(parent, predecessor);
                }
                if (dominator[vertex] == parent) continue;
                dominator[vertex] = parent;
                changed = true;
            }
        }
        return dominator;

        int Intersect(int left, int right)
        {
            while (left != right)
            {
                while (rank[left] > rank[right]) left = dominator[left];
                while (rank[right] > rank[left]) right = dominator[right];
            }
            return left;
        }
    }
}
