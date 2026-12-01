using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Flow.Analysis;
using Flow.Mermaid;
using Flow.Model;

namespace Flow.Desktop;

internal enum LegacyEvidenceStatus { Missing, Mismatch, Verified }

// Written alongside the v1 bytes at the time of the historical capture. All fields are data.
internal sealed record LegacyAnnotationProof(int Version, string GeneratorCommit, string OriginalSha256,
    string Diagram, string InputSha256, string ContextSha256, string OwnerSha256)
{
    public const string Suffix = ".v1-proof.json";
    private const int MaxBytes = 16 * 1024;
    private static readonly LegacyAnnotationProof Invalid = new(0, "", "", "", "", "", "");

    public static LegacyAnnotationProof Read(byte[] bytes)
    {
        if (bytes.Length > MaxBytes) return Invalid;
        ReadOnlySpan<byte> json = bytes;
        if (json.StartsWith(Encoding.UTF8.Preamble)) json = json[Encoding.UTF8.Preamble.Length..];
        try { return JsonSerializer.Deserialize<LegacyAnnotationProof>(json) ?? Invalid; }
        catch (JsonException) { return Invalid; }
    }

    public bool Verifies(string original, string oldKey, AnnotationScope scope, AnnotationOwner owner) =>
        Version == 1 && scope.Complete && GeneratorCommit == Pre63Projection.Commit
        && OriginalSha256 == original && Diagram == oldKey && InputSha256 == scope.InputHash
        && ContextSha256 == FileViewState.Key("legacy-proof-context-v1", scope.Project, scope.File,
            scope.Language, scope.Configuration, scope.TargetFramework, scope.Tracking, scope.Dependencies)
        && OwnerSha256 == FileViewState.Key("legacy-proof-owner-v1", owner.Signature,
            owner.Offset.ToString(CultureInfo.InvariantCulture), owner.Length.ToString(CultureInfo.InvariantCulture), owner.Origin);
}

internal sealed record LegacyAnnotationRecord(string OriginalHash, string Diagram, NodeAnnotations Roots,
    string? Selected, LegacyAnnotationProof? Proof);

internal sealed record LegacyAnnotationReview(string OriginalHash, string OldKey, LegacyEvidenceStatus Evidence,
    AnnotationMatch Match)
{
    public bool HasHistoricalProof => Evidence == LegacyEvidenceStatus.Verified;
}

internal static class Pre63AnnotationRescue
{
    public static string DiagramKey(string title, MethodEntry entry, string mermaid) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{title}\n{entry.Signature}\n{entry.Source.Offset}\n{mermaid}")));

    public static IReadOnlyList<LegacyAnnotationReview> Reconstruct(PreparedAnnotationDiagram current, AnnotationScope scope,
        AnnotationOwner owner, string sourceText, string title, MethodEntry entry, Func<FlowDiagram> analyze,
        IReadOnlyCollection<LegacyAnnotationRecord> records, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (records.Count == 0) return [];
        var graph = Pre63Projection.Reconstruct(analyze);
        if (graph.Nodes.Count == 0) return [];
        var key = DiagramKey(title, entry, MermaidWriter.Write(graph, token: token));
        var matching = records.Where(record => record.Diagram == key).ToArray();
        if (matching.Length == 0) return [];

        var old = AnnotationMatcher.Prepare(scope, owner, AnnotationMatcher.Pre63Projection, key, sourceText, graph);
        var ids = graph.Nodes.Select(node => node.Id).ToHashSet(StringComparer.Ordinal);
        var result = new List<LegacyAnnotationReview>();
        foreach (var record in matching)
        {
            token.ThrowIfCancellationRequested();
            var status = record.Proof is null ? LegacyEvidenceStatus.Missing
                : record.Proof.Verifies(record.OriginalHash, key, scope, owner) ? LegacyEvidenceStatus.Verified : LegacyEvidenceStatus.Mismatch;
            var saved = AnnotationMatcher.Capture(old, record.Roots, record.Selected, null);
            var match = AnnotationMatcher.Match(saved, current, token);
            var validIds = ids.Count == graph.Nodes.Count && record.Roots.Marked.All(ids.Contains)
                && record.Roots.GrayRoots.All(ids.Contains) && (record.Selected is null || ids.Contains(record.Selected));
            if (!validIds || status != LegacyEvidenceStatus.Verified)
            {
                // A replay on today's input can suggest a fresh decision. No root or selection is
                // published here unless an independent historical input/context witness also matched.
                var decisions = match.Decisions.Select(d =>
                {
                    if (!validIds) return d with { Disposition = AnnotationDisposition.Invalid, NewId = null };
                    if (status == LegacyEvidenceStatus.Mismatch)
                        return d with { Disposition = AnnotationDisposition.InputMismatch, NewId = null };
                    return d with { Disposition = AnnotationDisposition.Insufficient,
                        NewId = d.Disposition == AnnotationDisposition.Applied ? d.NewId : null };
                }).ToArray();
                match = new AnnotationMatch(new(), null, null, decisions);
            }
            result.Add(new(record.OriginalHash, key, status, match));
        }
        return result;
    }
}
