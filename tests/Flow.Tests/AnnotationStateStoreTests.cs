using System.Text.Json;
using Flow.Model;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Flow.Tests;

[TestClass]
public sealed class AnnotationStateStoreTests
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
    private string LegacyPath => Path.Combine(directory.FullName, "source.json");
    private static FileViewState View(int line) =>
        new(1, null, 0, line, 1, 0, null, null, null, []);

    [TestCleanup]
    public void Cleanup() => directory.Delete(recursive: true);

    [TestMethod]
    public void OriginalBytesKeepTheirFixedDigestAcrossRetryAndRollback()
    {
        // UTF-8 BOM, spaces and CRLF. The digest was computed independently on these literal bytes.
        var bytes = Convert.FromHexString("EFBBBF7B0D0A20202256657273696F6E223A20310D0A7D0D0A");
        const string digest = "3E38CBABA03F3B842B035680CED641B1E58924EDCB86B661BE902D4D4FC14AAC";
        File.WriteAllBytes(LegacyPath, bytes);
        var store = new AnnotationStateStore(LegacyPath);
        Assert.AreEqual(digest, store.ArchiveOriginal(File.ReadAllBytes(LegacyPath)));
        Assert.AreEqual(digest, store.ArchiveOriginal(bytes));
        var saved = store.Empty() with { View = View(11) };
        saved.Originals.Add(digest);
        store.Commit(saved);

        // This is the actual legacy writer, as used on rollback to the earlier binary.
        View(5).Write(LegacyPath);
        Assert.AreEqual(5, FileViewState.Read(LegacyPath)?.SourceLine);
        Assert.AreEqual(11, store.Read()?.View?.SourceLine);
        CollectionAssert.AreEqual(bytes, store.ReadOriginal(digest));
        Assert.ThrowsExactly<IOException>(() => store.ReadOriginal("../source"));
    }

    [TestMethod]
    public void StaleWriterCannotUndoACommittedClearOrResumeWithAChangedFile()
    {
        var store = new AnnotationStateStore(LegacyPath);
        var original = store.ArchiveOriginal("old record"u8.ToArray());
        var first = store.Empty() with { View = View(1) };
        first.Originals.Add(original);
        var receipt = new MigrationReceipt(original, "old diagram", "n7", "mark", "applied", "current target");
        var key = MigrationReceipt.Key(original, "old diagram", "n7", "mark");
        first.Receipts.Add(key, receipt);
        store.Commit(first);
        var stale = store.Read()!;
        var edit = stale.CopyForEdit() with { View = View(7) };
        edit.EditedTargets.Add("current target");
        edit.Receipts[key] = receipt with { Disposition = "cleared" };
        store.Commit(edit);

        Assert.ThrowsExactly<IOException>(() => store.Commit(stale));
        var after = new AnnotationStateStore(LegacyPath).Read()!;
        Assert.AreEqual(7, after.View!.SourceLine);
        Assert.IsTrue(after.EditedTargets.Contains("current target"));
        Assert.AreEqual("cleared", after.Receipts[key].Disposition);
        Assert.AreEqual("applied", stale.Receipts[key].Disposition);
        Assert.IsFalse(stale.EditedTargets.Contains("current target"));

        var other = new AnnotationStateStore(Path.Combine(directory.FullName, "other.json"));
        Assert.ThrowsExactly<IOException>(() => other.Commit(after));
        Assert.IsNull(other.Read());
    }

    [TestMethod]
    public void SourceMarkIsLocalToExactTextAndCommittedClearCannotBeUndoneByAStaleWriter()
    {
        var store = new AnnotationStateStore(LegacyPath);
        var originalHash = AnnotationMatcher.InputHash("abcd");
        var mark = new StoredSourceMark(originalHash, FileViewState.Key("owner"), 1, 2, true);
        var first = store.Empty();
        first.SourceMarks.Add(mark.Key, mark);
        store.Commit(first);
        var before = store.Read()!;
        Assert.AreEqual(mark, before.SourceMarks[mark.Key]);
        Assert.IsTrue(mark.Fits(originalHash, 4));
        Assert.IsFalse(mark.Fits(AnnotationMatcher.InputHash("abXd"), 4));
        Assert.IsFalse(mark.Fits(originalHash, 2));
        var next = before.CopyForEdit();
        next.SourceMarks[mark.Key] = mark with { Marked = false };
        store.Commit(next);
        Assert.ThrowsExactly<IOException>(() => store.Commit(before));
        Assert.IsFalse(store.Read()!.SourceMarks[mark.Key].Marked);

        var invalid = store.Read()!.CopyForEdit();
        invalid.SourceMarks.Add("not-this-mark", mark);
        Assert.ThrowsExactly<JsonException>(() => store.Commit(invalid));
        Assert.IsFalse(store.Read()!.SourceMarks[mark.Key].Marked);
    }

    [TestMethod]
    public void AcceptedLegacyTargetStaysBoundAcrossLaterPendingDecisions()
    {
        var store = new AnnotationStateStore(LegacyPath);
        var original = store.ArchiveOriginal("unchanged legacy key"u8.ToArray());
        var state = store.Empty();
        state.Originals.Add(original);
        var initial = new MigrationReceipt(original, "diagram", "n1", "mark", "applied", "first");
        Assert.IsTrue(initial.PermitsTarget("first", false));
        var key = MigrationReceipt.Key(original, "diagram", "n1", "mark");
        state.Receipts.Add(key, initial with { AppliedTarget = "first", Disposition = "inputMismatch", Target = null });
        store.Commit(state);
        var restored = store.Read()!.Receipts[key];
        Assert.IsFalse(restored.PermitsTarget("same visible id in a different context", true));
        Assert.IsFalse(restored.PermitsTarget("first", false));
        Assert.IsTrue(restored.PermitsTarget("first", true));
    }

    [TestMethod]
    public void FailedPublicationPreservesOriginalAndLastRevisionAndAllowsRetry()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Inconclusive("This test exercises Windows delete sharing at the atomic replacement.");

        View(21).Write(LegacyPath);
        var original = File.ReadAllBytes(LegacyPath);
        var store = new AnnotationStateStore(LegacyPath);
        var digest = store.ArchiveOriginal(original);
        var state = store.Empty() with { View = View(22) };
        state.Originals.Add(digest);
        var committed = store.Commit(state);
        var next = committed.CopyForEdit() with { View = View(23) };
        var key = MigrationReceipt.Key(digest, "d", "n1", "gray");
        next.Receipts.Add(key, new(digest, "d", "n1", "gray", "hidden", null));
        using (File.Open(store.StatePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            try
            {
                store.Commit(next);
                Assert.Fail("A reader without delete sharing must block Windows file replacement.");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }

        Assert.IsTrue(File.Exists(LegacyPath), "The interrupted save erased the v1 original before commit.");
        CollectionAssert.AreEqual(original, File.ReadAllBytes(LegacyPath));
        CollectionAssert.AreEqual(original, store.ReadOriginal(digest));
        var prior = store.Read()!;
        Assert.AreEqual(22, prior.View!.SourceLine);
        Assert.AreEqual(committed.Revision, prior.Revision);
        Assert.IsFalse(prior.Receipts.ContainsKey(key));
        File.WriteAllText(store.StatePath + ".lock", "unheld private lock");
        store.Commit(next);
        Assert.AreEqual("hidden", store.Read()!.Receipts[key].Disposition);
        Assert.AreEqual(23, store.Read()!.View!.SourceLine);
        Assert.IsFalse(directory.EnumerateFiles("*.tmp", SearchOption.AllDirectories).Any());
    }

    [TestMethod]
    public void CorruptOrUnsupportedStateCannotOverwritePreviousBytes()
    {
        var store = new AnnotationStateStore(LegacyPath);
        var saved = store.Commit(store.Empty() with { View = View(8) });
        var text = File.ReadAllText(store.StatePath);
        foreach (var invalid in new[] { "{", text.Replace("\"Version\":2", "\"Version\":3", StringComparison.Ordinal) })
        {
            File.WriteAllText(store.StatePath, invalid);
            Assert.Throws<JsonException>(() => store.Read());
            Assert.ThrowsExactly<IOException>(() => store.Commit(saved));
            Assert.AreEqual(invalid, File.ReadAllText(store.StatePath));
        }
    }

    [TestMethod]
    public void ANewReceiptCannotCommitAgainstAMissingOrCorruptBackup()
    {
        var store = new AnnotationStateStore(LegacyPath);
        var initial = store.Commit(store.Empty() with { View = View(4) });
        var bytes = "unresolved old JSON"u8.ToArray();
        var digest = store.ArchiveOriginal(bytes);
        var backup = directory.EnumerateFiles(digest + ".json", SearchOption.AllDirectories).Single();
        var next = initial.CopyForEdit() with { View = View(7) };
        next.Originals.Add(digest);
        var key = MigrationReceipt.Key(digest, "unresolved", "n1", "mark");
        next.Receipts.Add(key, new(digest, "unresolved", "n1", "mark", "pending", null));
        File.WriteAllText(backup.FullName, "changed original");
        Assert.ThrowsExactly<IOException>(() => store.Commit(next));
        Assert.ThrowsExactly<IOException>(() => store.ArchiveOriginal(bytes));
        Assert.AreEqual("changed original", File.ReadAllText(backup.FullName));
        backup.Delete();
        Assert.Throws<FileNotFoundException>(() => store.Commit(next));
        Assert.IsFalse(store.Read()!.Receipts.ContainsKey(key));
        Assert.AreEqual(4, store.Read()!.View!.SourceLine);
        store.ArchiveOriginal(bytes);
        store.Commit(next);
        Assert.AreEqual("pending", store.Read()!.Receipts[key].Disposition);
    }

    [TestMethod]
    public void ExportOnlyReplacesAnAnnotationExportAndNeverTheOriginal()
    {
        var store = new AnnotationStateStore(LegacyPath);
        var export = Path.Combine(directory.FullName, "export.json");
        var data = """{"Version":2,"Format":"flow-annotation-export","Diagram":"A"}"""u8.ToArray();
        var replacement = """{"Version":2,"Format":"flow-annotation-export","Diagram":"B"}"""u8.ToArray();
        View(15).Write(export);
        var original = File.ReadAllBytes(export);
        Assert.ThrowsExactly<IOException>(() => store.WriteExport(export, data));
        CollectionAssert.AreEqual(original, File.ReadAllBytes(export));
        var fresh = Path.Combine(directory.FullName, "new.json");
        File.WriteAllText(fresh + ".lock", "unrelated file");
        store.WriteExport(fresh, data);
        store.WriteExport(fresh, replacement);
        CollectionAssert.AreEqual(replacement, File.ReadAllBytes(fresh));
        Assert.AreEqual("unrelated file", File.ReadAllText(fresh + ".lock"));
    }
}
