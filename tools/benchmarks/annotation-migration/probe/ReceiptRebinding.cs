using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Flow.Model;

internal static class ReceiptRebinding
{
    public static object FirstUse(string statePath, string original, string key, string audit,
        NodeAnnotations roots, string source, string? selected, PreviewViewport? viewport)
    {
        string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        var originalSha = Hash(original);
        var saved = FileViewState.Read(original)!;
        var v2 = Path.Combine(Path.GetDirectoryName(statePath)!, "v2");
        var journal = Path.Combine(v2, Path.GetFileName(statePath));
        using var committed = JsonDocument.Parse(File.ReadAllBytes(journal));
        var receipt = committed.RootElement.GetProperty("Receipts").EnumerateObject().Select(p => p.Value)
            .Where(r => r.GetProperty("OriginalHash").GetString() == originalSha &&
                r.GetProperty("Diagram").GetString() == key && r.GetProperty("Node").GetString() == audit)
            .ToDictionary(r => r.GetProperty("Kind").GetString()!, r => r.GetProperty("Disposition").GetString());
        var archived = Directory.EnumerateFiles(v2, originalSha + ".json", SearchOption.AllDirectories).Single();
        if (Hash(statePath) != originalSha || Hash(archived) != originalSha || saved.Diagram != key ||
            saved.Node != audit || !saved.Annotations[key].Marked.SetEquals([audit]) ||
            saved.Viewport != new PreviewViewport(17, 29, 1.25))
            throw new InvalidDataException("Missing original/backup or changed historical key, raw ID, mark or viewport.");
        return new { key, audit, originalSha, journalSha = Hash(journal),
            inputSha = Convert.ToHexString(SHA256.HashData(Encoding.Unicode.GetBytes(source))),
            proofSha = File.Exists(statePath + ".v1-proof.json") ? Hash(statePath + ".v1-proof.json") : null,
            mark = roots.Marked.ToArray(), gray = roots.GrayRoots.ToArray(), selected, viewport, receipt };
    }

    public static object Rollback(string statePath, string key, string audit, Action clear)
    {
        var v2 = Path.Combine(Path.GetDirectoryName(statePath)!, "v2");
        Dictionary<string, string> Hashes() => Directory.EnumerateFiles(v2, "*.json", SearchOption.AllDirectories)
            .ToDictionary(p => Path.GetRelativePath(v2, p), p => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p))));
        var before = Hashes();
        var originalHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(statePath)));
        if (before.Count < 2 || !before.ContainsKey(Path.GetFileName(statePath)) ||
            !before.Any(pair => Path.GetFileName(pair.Key) == originalHash + ".json" && pair.Value == originalHash))
            throw new InvalidDataException("Missing committed v2 state or fixed original in rollback profile.");
        clear();
        var rewritten = FileViewState.Read(statePath)!;
        if (rewritten.Annotations[key].Marked.Contains(audit)) throw new InvalidDataException("Pre63 did not rewrite v1.");
        var rewrittenHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(statePath)));
        var after = Hashes();
        if (originalHash == rewrittenHash || before.Count != after.Count ||
            before.Any(pair => after.GetValueOrDefault(pair.Key) != pair.Value))
            throw new InvalidDataException("Rollback failed to isolate v1 writes from committed v2 or original backups.");
        return new { stage = "old-rollback", key, audit, originalHash, rewrittenHash, preserved = before };
    }

    public static object Check(string stage, string statePath, string original, string currentKey,
        string audit, NodeAnnotations roots, string source, string seeds)
    {
        var expectedMark = stage != "candidate-binding-b";
        if (!roots.Marked.SetEquals(expectedMark ? [audit] : Array.Empty<string>()) || roots.GrayRoots.Count != 0)
            throw new InvalidDataException($"{stage}: expected audit marked={expectedMark}, got {string.Join(',', roots.Marked)}");
        var old = FileViewState.Read(original)!;
        var originalSha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(original)));
        if (old.Diagram != currentKey || !old.Annotations[currentKey].Marked.SetEquals([audit]) ||
            !File.ReadAllBytes(statePath).SequenceEqual(File.ReadAllBytes(original)))
            throw new InvalidDataException("The experiment requires the same raw ID, legacy key and immutable original.");
        using var committed = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(statePath)!,
            "v2", Path.GetFileName(statePath))));
        var receipt = committed.RootElement.GetProperty("Receipts").EnumerateObject().Select(p => p.Value).Single(r =>
            r.GetProperty("OriginalHash").GetString() == originalSha && r.GetProperty("Diagram").GetString() == currentKey
            && r.GetProperty("Kind").GetString() == "Mark" && r.GetProperty("Node").GetString() == audit);
        var bound = receipt.GetProperty("AppliedTarget").GetString()!;
        var disposition = receipt.GetProperty("Disposition").GetString();
        var sourceHash = Convert.ToHexString(SHA256.HashData(Encoding.Unicode.GetBytes(source)));
        if (bound is not { Length: 64 } || disposition != (expectedMark ? "Applied" : "InputMismatch"))
            throw new InvalidDataException($"{stage}: incorrect committed receipt, {receipt}");
        if (stage != "candidate-binding-a")
        {
            using var previous = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(seeds, "..", "observed.json")));
            var prior = previous.RootElement.GetProperty("observations")[0];
            if (prior.GetProperty("bound").GetString() != bound || prior.GetProperty("key").GetString() != currentKey
                || prior.GetProperty("audit").GetString() != audit || prior.GetProperty("sourceHash").GetString() == sourceHash)
                throw new InvalidDataException("Rebinding experiment changed the witnessed target or kept identical inputs.");
        }
        return new { stage, key = currentKey, audit, originalSha, bound, disposition, sourceHash, marked = expectedMark };
    }
}
