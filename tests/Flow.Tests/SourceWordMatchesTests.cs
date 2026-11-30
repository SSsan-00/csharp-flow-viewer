using Flow.Desktop;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Flow.Tests;

[TestClass]
public sealed class SourceWordMatchesTests
{
    [TestMethod]
    public void OnlyWholeCaseSensitiveOccurrencesMatchIncludingAtLineEnds()
    {
        const string line = "count discount Count _count count2 count_count (count);count";
        CollectionAssert.AreEqual(new[] { 0, line.IndexOf("(count)", StringComparison.Ordinal) + 1, line.Length - 5 },
            SourceWordMatches.InLine(line, "count").ToArray());
    }

    [TestMethod]
    public void UnicodeIdentifiersAndCombiningMarksAreNotSplit()
    {
        const string line = "個数 旧個数 個数_ 個数\u0301 𠮷個数 (個数)";
        CollectionAssert.AreEqual(new[] { 0, line.Length - 3 }, SourceWordMatches.InLine(line, "個数").ToArray());
        Assert.IsTrue(SourceWordMatches.IsWord("𠮷_個数2\u0301"));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("!")]
    [DataRow("a b")]
    [DataRow("a\nb")]
    public void NonWordSelectionsAreNotActivated(string text) => Assert.IsFalse(SourceWordMatches.IsWord(text));
}
