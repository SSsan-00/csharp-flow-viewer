using Flow.Model;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Flow.Tests;

[TestClass]
public sealed class SourceTagCaretTests
{
    [TestMethod]
    public void OnlyTagNamesAndDelimitersActivateTheHighlight()
    {
        const string source = """<article data-id="@(value)">body</ARTICLE >""";
        var close = source.IndexOf("</", StringComparison.Ordinal);
        var openingEnd = source.IndexOf('>') + 1;
        var index = new SourceTagCaretIndex([new(0, openingEnd, close, source.Length, 7)]);

        for (var caret = 0; caret <= 8; caret++)
            Assert.AreEqual((1, close + 2, 7), index.AtCaret(caret));
        Assert.AreEqual((1, close + 2, 7), index.AtCaret(openingEnd - 1));
        for (var caret = close; caret <= close + 9; caret++)
            Assert.AreEqual((close + 2, 1, 7), index.AtCaret(caret));
        Assert.AreEqual((close + 2, 1, 7), index.AtCaret(source.Length - 1));
        foreach (var caret in new[] { -1, 9, source.IndexOf('@'), source.IndexOf("value", StringComparison.Ordinal), openingEnd, close - 1, source.Length })
            Assert.IsNull(index.AtCaret(caret), $"Unexpected tag at caret {caret}.");
    }

    [TestMethod]
    public void NestedAndAdjacentTagsSelectTheirOwnPairs()
    {
        // <main><p>1</p><p>2</p></main>
        var index = new SourceTagCaretIndex([new(14, 17, 18, 22, 1), new(0, 6, 22, 29, 4), new(6, 9, 10, 14, 1)]);

        Assert.AreEqual((1, 24, 4), index.AtCaret(0));
        Assert.AreEqual((7, 12, 1), index.AtCaret(6));
        Assert.AreEqual((12, 7, 1), index.AtCaret(13));
        Assert.AreEqual((15, 20, 1), index.AtCaret(14));
        Assert.AreEqual((24, 1, 4), index.AtCaret(22));
        Assert.IsNull(index.AtCaret(17));
        Assert.IsNull(new SourceTagCaretIndex([]).AtCaret(14));
    }
}
