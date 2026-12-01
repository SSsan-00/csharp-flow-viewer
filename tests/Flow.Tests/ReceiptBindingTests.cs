using Flow.Model;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Flow.Tests;

[TestClass]
public sealed class ReceiptBindingTests
{
    [TestMethod]
    public void AcceptedOriginalCannotMoveWhenSameDiagramKeyAndRawIdAreReused()
    {
        const string sourceA = "audit(); const hidden=1;";
        const string sourceB = "audit(); const hidden=2;";
        var layout = new string('A', 64);
        static string Target(string layout, string text, string id, string dependency)
        {
            var scope = new AnnotationScope("project", "audit.js", "javascript", "Debug", "net9.0",
                "default", dependency, AnnotationMatcher.InputHash(text), true);
            var owner = new AnnotationOwner("run", 0, text.Length, "standalone");
            var graph = new FlowDiagram([new(id, NodeKind.Call, "audit()", new(0, 7, 1))], [], []);
            var prepared = AnnotationMatcher.Prepare(scope, owner, AnnotationMatcher.Projection, layout, text, graph);
            return prepared.TargetKey(id)!;
        }

        var context = new string('B', 64);
        var originalTarget = Target(layout, sourceA, "n7", context);
        var reusedId = Target(layout, sourceB, "n7", context);
        var rebound = Target(layout, sourceA, "n7", new string('C', 64));
        var renumbered = Target(layout, sourceA, "n20", context);
        Assert.AreNotEqual(originalTarget, reusedId);
        Assert.AreNotEqual(originalTarget, rebound);
        Assert.AreEqual(originalTarget, renumbered);

        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var store = new AnnotationStateStore(Path.Combine(directory.FullName, "legacy.json"));
            var hash = store.ArchiveOriginal("original v1"u8.ToArray());
            var receiptKey = MigrationReceipt.Key(hash, layout, "n7", "Mark");
            var pending = new MigrationReceipt(hash, layout, "n7", "Mark", "Insufficient", null);
            Assert.IsTrue(pending.PermitsTarget(originalTarget, true));
            var state = store.Empty();
            state.Originals.Add(hash);
            state.Receipts.Add(receiptKey, pending with { Disposition = "Applied", Target = originalTarget,
                AppliedTarget = originalTarget });
            store.Commit(state);

            var reopened = store.Read()!;
            var receipt = reopened.Receipts[receiptKey];
            Assert.IsTrue(receipt.PermitsTarget(originalTarget, true));
            Assert.IsFalse(receipt.PermitsTarget(reusedId, true));
            Assert.IsFalse(receipt.PermitsTarget(rebound, true));
            Assert.IsFalse(receipt.PermitsTarget(null, true));
            Assert.IsFalse(receipt.PermitsTarget(originalTarget, false));
            reopened.Receipts[receiptKey] = receipt with { Disposition = "InputMismatch", Target = null };
            store.Commit(reopened);
            var afterMismatch = store.Read()!.Receipts[receiptKey];
            Assert.IsFalse(afterMismatch.PermitsTarget(reusedId, true));
            Assert.IsTrue(afterMismatch.PermitsTarget(renumbered, true));
        }
        finally { directory.Delete(recursive: true); }
    }
}
