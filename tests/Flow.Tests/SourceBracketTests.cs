using Flow.Analysis;
using Flow.Model;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Flow.Tests;

[TestClass]
public sealed class SourceBracketTests
{
    [TestMethod]
    public void TheBracketUnderTheCaretTakesPrecedenceOverAnAdjacentPair()
    {
        SourceBracket[] pairs = [new(2, 6), new(3, 5)];
        var index = new SourceBracketIndex(pairs);
        Assert.AreEqual((3, 5), index.AtCaret(3));
        Assert.AreEqual((6, 2), index.AtCaret(6));
        Assert.AreEqual((6, 2), index.AtCaret(7));
        Assert.IsNull(index.AtCaret(1));
        Assert.IsNull(index.AtCaret(8));
    }

    [TestMethod]
    public void OverlappingPairsRetainTheExactAndPrecedingJumpTargets()
    {
        var index = new SourceBracketIndex([new(2, 5), new(2, 9)]);
        Assert.AreEqual((2, 5), index.AtCaret(2));
        Assert.AreEqual((2, 9), index.AtCaret(3));
    }

    [TestMethod]
    public void CSharpPairsNestedTokensButNotCommentsAndLiteralText()
    {
        const string source = """
            class Demo
            {
                void Run(int[] values)
                {
                    var literal = "(fake)";
                    // [comment]
                    if ((values[0]) > 0) {
                        Run(values);
                    }
                }
            }
            """;
        var brackets = AnalysisTests.File(source).Brackets;
        AssertPair(source, brackets, "((values", 0, "> 0)", 3);
        AssertPair(source, brackets, "((values", 1, "[0])", 3);
        AssertPair(source, brackets, "[0]", 0, "[0]", 2);
        var block = AssertPair(source, brackets, "> 0) {", 5, "        }", 8);
        Assert.IsTrue(block.CanFold);
        var index = new SourceBracketIndex(brackets);
        Assert.IsNull(index.AtCaret(source.IndexOf("(fake)", StringComparison.Ordinal)));
        Assert.IsNull(index.AtCaret(source.IndexOf("[comment]", StringComparison.Ordinal)));
    }

    [TestMethod]
    [DataRow("\n")]
    [DataRow("\r\n")]
    public void RazorUsesOriginalOffsetsForCSharpAndJavaScript(string newline)
    {
        var source = """
            @if (Model.Add(Model.Values[0]))
            {
                <p>@(Model.Values[1])</p>
            }
            <script>
            function run(value) {
                const sample = "{literal}";
                // (comment)
                if (/[()]/.test(value)) {
                    const output = `{plain} ${select([value])}`;
                    save(output);
                }
            }
            </script>
            """.ReplaceLineEndings(newline);
        var page = new RazorSourceFile(source, Path.GetFullPath("Pair.cshtml"));
        var brackets = page.Brackets;
        var index = new SourceBracketIndex(brackets);
        AssertPair(source, brackets, "(Model.Add", 0, "0]))", 3);
        Assert.IsTrue(AssertPair(source, brackets, newline + "{", newline.Length,
            newline + "}" + newline + "<script>", newline.Length).CanFold);
        AssertPair(source, brackets, "@(Model", 1, "1])", 2);
        AssertPair(source, brackets, "[1]", 0, "[1]", 2);
        var js = AssertPair(source, brackets, "value) {", 7, "}" + newline + "</script>", 0);
        Assert.IsTrue(js.CanFold);
        Assert.IsFalse(AssertPair(source, brackets, "${select", 1, "value])}", 7).CanFold);
        AssertPair(source, brackets, "[value]", 0, "[value]", 6);

        foreach (var ignored in new[] { "{literal}", "(comment)", "[()]", "{plain}" })
            Assert.IsNull(index.AtCaret(source.IndexOf(ignored, StringComparison.Ordinal)), ignored);
    }

    [TestMethod]
    [DataRow("\n")]
    [DataRow("\r\n")]
    public void RazorStatementBlocksPairTheirOwnBraces(string newline)
    {
        var source = """
            @{
                var literal = "@{ ignored string }";
                // @{ ignored C# comment }
                if (Model.Visible)
                {
                    <section data-label="@@{ ignored attribute }">
                        @{
                            <p>@(Model.Values[0]) literal }</p>
                        }
                    </section>
                }
                @: line markup }
                <text>literal brace }</text>
            }
            @{}
            @* @{ ignored Razor comment } *@
            <p>@@{ ignored escaped transition }</p>
            @functions { string Format() { return "value"; } }
            @{
                var unfinished = "}";
            """.ReplaceLineEndings(newline);
        var brackets = new RazorSourceFile(source, Path.GetFullPath("RazorBlocks.cshtml")).Brackets;
        var index = new SourceBracketIndex(brackets);
        Assert.IsTrue(AssertPair(source, brackets, "@{" + newline, 1,
            "}" + newline + "@{}", 0).CanFold);
        Assert.IsTrue(AssertPair(source, brackets, "            @{" + newline, 13,
            "            }" + newline + "        </section>", 12).CanFold);
        Assert.IsTrue(AssertPair(source, brackets, "Model.Visible)" + newline + "    {", 18 + newline.Length,
            "    }" + newline + "    @:", 4).CanFold);
        AssertPair(source, brackets, "[0]", 0, "[0]", 2);
        AssertPair(source, brackets, "@{}", 1, "@{}", 2);

        foreach (var ignored in new[] { "ignored string", "ignored C# comment", "ignored attribute", "ignored Razor comment", "ignored escaped transition" })
            Assert.IsNull(index.AtCaret(source.IndexOf(ignored, StringComparison.Ordinal) - 2), ignored);
        Assert.IsNull(index.AtCaret(source.IndexOf("@functions {", StringComparison.Ordinal) + 11));
        Assert.IsNull(index.AtCaret(source.LastIndexOf("@{", StringComparison.Ordinal) + 1));
    }

    [TestMethod]
    [DataRow("\n")]
    [DataRow("\r\n")]
    public void RazorGeneratedTextAndConsecutiveMarkupLinesKeepJavaScriptBrackets(string newline)
    {
        var source = """
            <script>
            function render() {
                @if (Model.ShowText) {
                    <text>
                        function emitted() {
                            if (state.ready && @(Model.Ready)) {
                                const literal = "{unrelated}";
                                // {ignored comment}
                                run([1]);
                            } // inner text block
                        } // emitted function
                    </text>
                }
                else {
                    @:if (state.alternative) {
                    @:    alternate();
                    @:} // alternative block
                }
                @if (Model.Broken) {
                    <text>
                        if (state.incomplete) {
                            start();
                    </text>
                }
                else {
                    @:} // unbalanced sibling
                }
            }
            </script>
            @{
                <text>
                    if (state.markup) {
                        contentOnly();
                    }
                </text>
            }
            """.ReplaceLineEndings(newline);
        var brackets = new RazorSourceFile(source, Path.GetFullPath("GeneratedBrackets.cshtml")).Brackets;
        var index = new SourceBracketIndex(brackets);
        Assert.IsTrue(AssertPair(source, brackets, "emitted() {", 10, "} // emitted function", 0).CanFold);
        Assert.IsTrue(AssertPair(source, brackets, "Ready)) {", 8, "} // inner text block", 0).CanFold);
        Assert.IsTrue(AssertPair(source, brackets, "(state.alternative) {", 20, "} // alternative block", 0).CanFold);
        AssertPair(source, brackets, "[1]", 0, "[1]", 2);
        AssertPair(source, brackets, "(state.alternative)", 0, "(state.alternative)", 18);
        foreach (var (ignored, offset) in new[] { ("{unrelated}", 0), ("{ignored comment}", 0),
                     ("state.incomplete) {", 18), ("} // unbalanced sibling", 0), ("state.markup) {", 14) })
        {
            var start = source.IndexOf(ignored, StringComparison.Ordinal);
            Assert.IsGreaterThanOrEqualTo(0, start, ignored);
            Assert.IsNull(index.AtCaret(start + offset), ignored);
        }
    }

    [TestMethod]
    public void PiecesFromDifferentScriptsAndRecoveryDoNotPair()
    {
        const string source = """
            <script>function broken(</script>
            <script>function recover() { const value = ; }</script>
            <script>function valid() { if (true) { call(); } }</script>
            """;
        var brackets = new RazorSourceFile(source, Path.GetFullPath("Unbalanced.cshtml")).Brackets;
        var index = new SourceBracketIndex(brackets);
        Assert.IsNull(index.AtCaret(source.IndexOf("broken(", StringComparison.Ordinal) + 6));
        Assert.IsNull(index.AtCaret(source.IndexOf("recover()", StringComparison.Ordinal) + 7));
        AssertPair(source, brackets, "valid()", 5, "valid()", 6);
        AssertPair(source, brackets, "if (true)", 3, "if (true)", 8);
    }

    private static SourceBracket AssertPair(string source, IReadOnlyList<SourceBracket> pairs, string openText,
        int openOffset, string closeText, int closeOffset)
    {
        var begin = source.IndexOf(openText, StringComparison.Ordinal);
        var end = source.IndexOf(closeText, StringComparison.Ordinal);
        Assert.IsGreaterThanOrEqualTo(0, begin, openText);
        Assert.IsGreaterThanOrEqualTo(0, end, closeText);
        begin += openOffset;
        end += closeOffset;
        var index = new SourceBracketIndex(pairs);
        Assert.AreEqual((begin, end), index.AtCaret(begin), openText);
        Assert.AreEqual((end, begin), index.AtCaret(end), closeText);
        return pairs.Single(pair => pair.Open == begin && pair.Close == end);
    }
}
