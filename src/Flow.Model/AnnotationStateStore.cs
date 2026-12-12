using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Flow.Model;

public sealed record MigrationReceipt(string OriginalHash, string Diagram, string Node, string Kind,
    string Disposition, string? Target)
{
    public string? AppliedTarget { get; init; }
    public bool PermitsTarget(string? target, bool complete) =>
        AppliedTarget is null || complete && target == AppliedTarget;

    public static string Key(string originalHash, string diagram, string node, string kind) =>
        FileViewState.Key("migration-receipt-v1", originalHash, diagram, node, kind);
}

// A user's explicit source review, not a receipt for a matching execution graph.
public sealed record StoredSourceMark(string InputHash, string Owner, int Offset, int Length, bool Marked)
{
    [JsonIgnore] public string Key => CreateKey(InputHash, Owner, Offset, Length);

    public static string CreateKey(string inputHash, string owner, int offset, int length) =>
        FileViewState.Key("source-mark.v1", inputHash, owner,
            offset.ToString(System.Globalization.CultureInfo.InvariantCulture),
            length.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public bool Fits(string inputHash, int textLength) =>
        InputHash == inputHash && Offset >= 0 && Length > 0 && Length <= textLength - Offset;
}

public sealed record PersistedAnnotationState
{
    [JsonRequired] public int Version { get; init; } = 2;
    [JsonRequired] public long Revision { get; init; }
    public required string Scope { get; init; }
    public FileViewState? View { get; init; }
    public string? ActiveDiagram { get; init; }
    public string? LegacyViewHash { get; init; }
    [JsonRequired] public Dictionary<string, AnchoredDiagramState> Diagrams { get; init; } = [];
    [JsonRequired] public Dictionary<string, MigrationReceipt> Receipts { get; init; } = [];
    [JsonRequired] public HashSet<string> EditedTargets { get; init; } = [];
    [JsonRequired] public HashSet<string> Originals { get; init; } = [];
    [JsonRequired] public Dictionary<string, string> LegacyProofs { get; init; } = [];
    public Dictionary<string, RazorEditEvidence> RazorEdits { get; init; } = [];
    public Dictionary<string, StoredSourceMark> SourceMarks { get; init; } = [];
    public Dictionary<string, SavedReviewDiagram> ReviewSnapshots { get; init; } = [];

    // The hash describes the bytes we actually read, including unknown or externally changed data.
    [JsonIgnore] public string? CommittedHash { get; internal init; }
    internal FrozenSet<string> CommittedOriginals { get; init; } = FrozenSet<string>.Empty;

    public PersistedAnnotationState CopyForEdit() => this with
    {
        Diagrams = new(Diagrams), Receipts = new(Receipts), EditedTargets = new(EditedTargets),
        Originals = new(Originals), LegacyProofs = new(LegacyProofs), RazorEdits = new(RazorEdits),
        SourceMarks = new(SourceMarks), ReviewSnapshots = new(ReviewSnapshots)
    };
}

public sealed class AnnotationStateStore
{
    private readonly string scope;
    private readonly string directory;
    private readonly string originals;
    private readonly string legacyPath;
    public string StatePath { get; }

    public AnnotationStateStore(string legacyStatePath)
    {
        legacyPath = Path.GetFullPath(legacyStatePath);
        var name = Path.GetFileName(legacyPath);
        // The v1 filename already keys project, source file, configuration and target framework.
        scope = FileViewState.Key("annotation-state-v2", name.ToUpperInvariant());
        directory = Path.Combine(Path.GetDirectoryName(legacyPath)!, "v2");
        originals = Path.Combine(directory, "originals", scope);
        StatePath = Path.Combine(directory, name);
    }

    public PersistedAnnotationState Empty() => new() { Scope = scope };

    public PersistedAnnotationState? Read()
    {
        byte[] bytes;
        try { bytes = File.ReadAllBytes(StatePath); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        var state = JsonSerializer.Deserialize<PersistedAnnotationState>(bytes);
        if (state is null || state.Revision <= 0)
            throw new JsonException("Invalid annotation state revision.");
        Validate(state);
        return state with { CommittedHash = Hash(bytes), CommittedOriginals = state.Originals.ToFrozenSet() };
    }

    public PersistedAnnotationState Commit(PersistedAnnotationState state)
    {
        if (state.Scope != scope)
            throw new IOException("The annotation state belongs to another file.");
        Validate(state);
        Directory.CreateDirectory(directory);
        using var writer = AcquireWriter(StatePath + ".lock");
        string? previous;
        try
        {
            using var source = File.OpenRead(StatePath);
            previous = Convert.ToHexString(SHA256.HashData(source));
        }
        catch (FileNotFoundException) { previous = null; }
        if (previous != state.CommittedHash || (previous is null) != (state.Revision == 0))
            throw new IOException("The annotation state changed on disk. Reopen it before saving.");
        if (!state.CommittedOriginals.IsSubsetOf(state.Originals))
            throw new IOException("A previously archived original is missing from the new annotation state.");
        foreach (var hash in state.Originals)
            if (!state.CommittedOriginals.Contains(hash))
                VerifyOriginal(hash);
        var next = state with { Revision = checked(state.Revision + 1) };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(next);
        WriteAtomic(StatePath, bytes, overwrite: previous is not null);
        return next with
        {
            CommittedHash = Hash(bytes),
            CommittedOriginals = state.CommittedOriginals.Count == state.Originals.Count
                ? state.CommittedOriginals : state.Originals.ToFrozenSet()
        };
    }

    public string ArchiveOriginal(byte[] bytes)
    {
        var hash = Hash(bytes);
        var path = OriginalPath(hash);
        Directory.CreateDirectory(originals);
        if (!File.Exists(path))
        {
            try { WriteAtomic(path, bytes, overwrite: false); }
            catch (IOException) when (File.Exists(path)) { } // Another window may have archived these bytes.
        }
        VerifyOriginal(hash);
        return hash;
    }

    public byte[] ReadOriginal(string hash)
    {
        var bytes = File.ReadAllBytes(OriginalPath(hash));
        if (Hash(bytes) != hash)
            throw new IOException("The archived annotation original does not match its digest.");
        return bytes;
    }

    public void WriteExport(string path, byte[] bytes)
    {
        var fullPath = Path.GetFullPath(path);
        if (string.Equals(fullPath, legacyPath, StringComparison.OrdinalIgnoreCase)
            || fullPath.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose an export destination outside the saved annotation state.");
        // The selected export directory can contain unrelated user files, including "<name>.lock".
        var locks = Directory.CreateDirectory(Path.Combine(directory, "export-locks"));
        using var writer = AcquireWriter(Path.Combine(locks.FullName, FileViewState.Key(fullPath.ToUpperInvariant())));
        var overwrite = File.Exists(fullPath);
        if (overwrite)
        {
            using var existing = File.OpenRead(fullPath);
            try
            {
                using var document = JsonDocument.Parse(existing);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("Version", out var version) || version.ValueKind != JsonValueKind.Number
                    || !version.TryGetInt32(out var number) || number != 2
                    || !root.TryGetProperty("Format", out var format) || format.ValueKind != JsonValueKind.String
                    || format.GetString() != "flow-annotation-export")
                    throw new IOException("Choose a new file to preserve the original.");
            }
            catch (JsonException error) { throw new IOException("Choose a new file to preserve the original.", error); }
        }
        WriteAtomic(fullPath, bytes, overwrite);
    }

    private void Validate(PersistedAnnotationState state)
    {
        if (state.Version != 2 || state.Scope != scope || state.Revision < 0 || state.Revision == long.MaxValue
            || state.View is { Version: not 1 } or { Annotations: null }
            || state.Diagrams is null || state.Receipts is null || state.EditedTargets is null
            || state.Originals is null || state.LegacyProofs is null || state.RazorEdits is null
            || state.ReviewSnapshots is null || state.ReviewSnapshots.Any(pair => !IsHash(pair.Key)
                || pair.Value is not { } snapshot || snapshot.Revision <= 0 || snapshot.Revision > state.Revision + 1
                || snapshot.Witness is null || snapshot.Labels is null || snapshot.ExplicitMarks is null || snapshot.ClearedMarks is null
                || snapshot.EquivalentDependencies is not null && !IsHash(snapshot.EquivalentDependencies))
            || state.SourceMarks is null || state.SourceMarks.Any(pair => pair.Value is not { } mark
                || !IsHash(mark.InputHash) || !IsHash(mark.Owner) || mark.Offset < 0 || mark.Length <= 0
                || mark.Offset > int.MaxValue - mark.Length || pair.Key != mark.Key)
            || state.Diagrams.Any(pair => string.IsNullOrEmpty(pair.Key) || pair.Value is null)
            || state.ActiveDiagram is { } active && !state.Diagrams.ContainsKey(active)
            || state.LegacyViewHash is { } legacyView && !state.Originals.Contains(legacyView)
            || state.EditedTargets.Any(string.IsNullOrEmpty) || state.Originals.Any(hash => !IsHash(hash))
            || state.LegacyProofs.Any(pair => !state.Originals.Contains(pair.Key) || !state.Originals.Contains(pair.Value)))
            throw new JsonException("Invalid or unsupported annotation state.");
        foreach (var (key, receipt) in state.Receipts)
            if (receipt is null || !state.Originals.Contains(receipt.OriginalHash)
                || string.IsNullOrEmpty(receipt.Diagram) || string.IsNullOrEmpty(receipt.Node)
                || string.IsNullOrEmpty(receipt.Kind) || string.IsNullOrEmpty(receipt.Disposition)
                || key != MigrationReceipt.Key(receipt.OriginalHash, receipt.Diagram, receipt.Node, receipt.Kind))
                throw new JsonException("Invalid annotation migration receipt.");
    }

    private static FileStream AcquireWriter(string lockPath) => new(lockPath,
        FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);

    private void VerifyOriginal(string hash)
    {
        using var stream = File.OpenRead(OriginalPath(hash));
        if (Convert.ToHexString(SHA256.HashData(stream)) != hash)
            throw new IOException("The archived annotation original does not match its digest.");
    }

    private string OriginalPath(string hash) => IsHash(hash)
        ? Path.Combine(originals, hash + ".json")
        : throw new IOException("Invalid annotation original digest.");

    private static bool IsHash(string? value) =>
        value is { Length: 64 } && value.All(ch => ch is >= '0' and <= '9' or >= 'A' and <= 'F');

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static void WriteAtomic(string path, byte[] bytes, bool overwrite)
    {
        // Same-directory rename is the only publication step. Never remove the last committed file.
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite);
        }
        finally { File.Delete(temp); }
    }
}
