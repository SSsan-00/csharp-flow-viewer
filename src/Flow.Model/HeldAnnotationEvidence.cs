using System.Security.Cryptography;
using System.Text.Json;

namespace Flow.Model;

public static class HeldAnnotationEvidence
{
    // IDs in a held record belong exclusively to its original vertices and control edges.
    public static AnchoredDiagramState? From(AnchoredDiagramState saved, AnnotationMatch match)
    {
        if (saved.Marked is null || saved.GrayRoots is null) return saved;
        var accepted = match.Decisions.Where(decision => decision.Disposition == AnnotationDisposition.Applied)
            .Select(decision => (decision.OldId, decision.Kind)).ToHashSet();
        var marked = saved.Marked.Where(id => !accepted.Contains((id, AnnotationRootKind.Mark))).ToArray();
        var grays = saved.GrayRoots.Where(id => !accepted.Contains((id, AnnotationRootKind.Gray))).ToArray();
        var selected = match.Selected is null ? saved.Selected : null;
        var viewport = match.Viewport is null ? saved.Viewport : null;
        if (marked.Length == 0 && grays.Length == 0 && selected is null && viewport is null) return null;
        if (marked.Length == saved.Marked.Length && grays.Length == saved.GrayRoots.Length
            && selected == saved.Selected && viewport == saved.Viewport) return saved;
        return saved with { Marked = marked, GrayRoots = grays, Selected = selected, Viewport = viewport };
    }

    public static string Key(AnchoredDiagramState held) => "held-v2:" +
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { Contract = "held-source/1", State = held })));
}
