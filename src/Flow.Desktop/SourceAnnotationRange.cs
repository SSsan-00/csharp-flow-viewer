using Flow.Model;

namespace Flow.Desktop;

internal enum SourceAnnotationTone { AutomaticMark, Gray, ExplicitMark }

internal readonly record struct SourceAnnotationRange(int Offset, int Length, SourceAnnotationTone Tone)
{
    public static SourceAnnotationRange? ForNode(FlowNode node, bool explicitMark, bool visibleMark, bool gray,
        int textLength, Func<int, int> lineEnd)
    {
        if (node.Source is not { } source || source.Offset < 0 || source.Offset >= textLength || source.Length < 0)
            return null;

        var automatic = !explicitMark && !gray && visibleMark && node.Kind is not (NodeKind.Start or NodeKind.End);
        if (!explicitMark && !gray && !automatic) return null;

        // An automatically marked control node can contain the rest of a function or an entire branch.
        var length = Math.Min(source.Length, textLength - source.Offset);
        if (automatic || length == 0)
        {
            var availableOnLine = lineEnd(source.Offset) - source.Offset;
            length = length == 0 ? availableOnLine : Math.Min(length, availableOnLine);
        }
        var tone = explicitMark ? SourceAnnotationTone.ExplicitMark : gray ? SourceAnnotationTone.Gray : SourceAnnotationTone.AutomaticMark;
        return length > 0 ? new SourceAnnotationRange(source.Offset, length, tone) : null;
    }

    public static IEnumerable<SourceAnnotationRange> Resolve(IEnumerable<SourceAnnotationRange> ranges)
    {
        var boundaries = new List<(int Offset, SourceAnnotationTone Tone, int Delta)>();
        foreach (var range in ranges)
        {
            boundaries.Add((range.Offset, range.Tone, 1));
            boundaries.Add((range.Offset + range.Length, range.Tone, -1));
        }
        boundaries.Sort(static (left, right) => left.Offset.CompareTo(right.Offset));
        var active = new int[(int)SourceAnnotationTone.ExplicitMark + 1];
        var end = 0;
        var tone = -1;
        for (var i = 0; i < boundaries.Count;)
        {
            var offset = boundaries[i].Offset;
            do
            {
                var boundary = boundaries[i++];
                active[(int)boundary.Tone] += boundary.Delta;
            } while (i < boundaries.Count && boundaries[i].Offset == offset);
            var next = Array.FindLastIndex(active, count => count > 0);
            if (next == tone) continue;
            if (tone >= 0) yield return new(end, offset - end, (SourceAnnotationTone)tone);
            end = offset;
            tone = next;
        }
    }
}
