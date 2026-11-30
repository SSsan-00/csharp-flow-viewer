using Flow.Desktop;
using Flow.Model;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Flow.Tests;

[TestClass]
public sealed class SourceGuideRangeTests
{
    [TestMethod]
    public void SortedGuidesRetainNestedDepthAndExcludeUnsafeAnchors()
    {
        SourceBracket[] brackets =
        [
            new(50, 70), new(0, 99), new(20, 30), new(10, 40), new(10, 40, true),
            new(22, 47), new(75, 76), new(-1, 100), new(8, 100), new(88, 89), new(94, 95)
        ];
        var guides = SourceGuideRange.Create(brackets, 100, offset => offset / 10 + 1,
            close => close is 47 or 30 ? null : new string(' ', close / 30)).ToArray();

        CollectionAssert.AreEqual(new[] { 0, 10, 50 }, guides.Select(guide => guide.Bracket.Open).ToArray());
        CollectionAssert.AreEqual(new[] { 0, 1, 1 }, guides.Select(guide => guide.Depth).ToArray());
        CollectionAssert.AreEqual(new[] { 10, 5, 8 }, guides.Select(guide => guide.CloseLine).ToArray());
    }

    [TestMethod]
    public void MixedIndentationUsesTheNextTabStop()
    {
        var guide = new SourceGuideRange(new SourceBracket(0, 20), 1, 3, " \t  \t ", 0);
        Assert.AreEqual(9, guide.IndentationColumn(4));
        Assert.AreEqual(7, guide.IndentationColumn(2));
        Assert.AreEqual(0, (guide with { Indentation = "" }).IndentationColumn(4));
    }
}
