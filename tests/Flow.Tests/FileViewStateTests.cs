using System.Text.Json;
using Flow.Model;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Flow.Tests;

[TestClass]
public sealed class FileViewStateTests
{
    [TestMethod]
    public void CurrentStoreRoundTripsSourceViewWithoutDuplicatingGraphState()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var store = new AnnotationStateStore(Path.Combine(directory.FullName, "input.json"));
            var view = new FileViewState(1, FileViewState.Key("Review()"), 17, 23, 11, 320.5)
            {
                SourceFolds = new FoldViewState("content", [1, 10])
            };
            store.Commit(store.Empty() with { View = view });
            var restored = store.Read()!.View!;
            Assert.AreEqual(view with { SourceFolds = null }, restored with { SourceFolds = null });
            Assert.AreEqual(view.SourceFolds.ContentHash, restored.SourceFolds!.ContentHash);
            CollectionAssert.AreEqual(view.SourceFolds.Starts, restored.SourceFolds.Starts);
            using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(store.StatePath));
            var source = json.RootElement.GetProperty("View");
            foreach (var field in new[] { "Annotations", "Diagram", "Node", "Viewport" })
                Assert.IsFalse(source.TryGetProperty(field, out _), field);
        }
        finally { directory.Delete(recursive: true); }
    }
}
