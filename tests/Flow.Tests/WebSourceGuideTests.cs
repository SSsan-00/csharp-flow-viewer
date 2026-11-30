using Flow.Analysis;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Flow.Tests;

[TestClass]
public sealed class WebSourceGuideTests
{
    [TestMethod]
    public void RazorPairsExplicitTagNamesAndCssWithoutTreatingThemAsJumpBrackets()
    {
        const string text = """
            @page
            @{ var ignored = "<fake>hidden</fake>"; }
            <section title="a > b">
                <!-- <fake>hidden</fake> -->
                <input disabled />
                <custom-z />
                <article>
                    Content
                </ArTiClE>
                <script>const x = "<fake>hidden</fake>";</ScRiPt>
                <textarea><fake>hidden</fake></TeXtArEa>
                <title><fake>hidden</fake></TiTlE>
                <style>
                    @@media screen {
                        .sample[data-value="{}"] {
                            content: "}";
                            background: url(test{not-a-block});
                            /* { comment } */
                        }
                    }
                </StYlE>
                <style type="text/less">.not-css { x: 1; }</style>
            </section>
            """;
        var source = new RazorSourceFile(text, Path.Combine(Path.GetTempPath(), "GuideFixture.cshtml"));

        CollectionAssert.AreEquivalent(new[] { "section", "article", "script", "textarea", "title", "style", "style" },
            source.TagPairs.Select(pair => text.Substring(pair.OpenName, pair.NameLength)).ToArray());
        foreach (var pair in source.TagPairs)
        {
            Assert.AreEqual('<', text[pair.Open]);
            Assert.AreEqual('>', text[pair.OpenEnd - 1]);
            Assert.AreEqual('<', text[pair.Close]);
            Assert.AreEqual('/', text[pair.Close + 1]);
            Assert.AreEqual('>', text[pair.CloseEnd - 1]);
            Assert.IsTrue(text.AsSpan(pair.OpenName, pair.NameLength).Equals(
                text.AsSpan(pair.CloseName, pair.NameLength), StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(bracket => bracket.Open == pair.OpenName || bracket.Close == pair.OpenName, source.Brackets);
        }
        var article = Assert.ContainsSingle(source.TagPairs.Where(pair => text.AsSpan(pair.OpenName, pair.NameLength).SequenceEqual("article")));
        Assert.AreEqual(text.IndexOf("</ArTiClE>", StringComparison.Ordinal), article.Close);
        var opens = source.MarkupBrackets.Select(pair => pair.Open).Order().ToArray();
        CollectionAssert.AreEqual(new[] { text.IndexOf("screen {", StringComparison.Ordinal) + "screen ".Length,
            text.IndexOf("\"] {", StringComparison.Ordinal) + "\"] ".Length }, opens);
        foreach (var pair in source.MarkupBrackets)
        {
            Assert.AreEqual('{', text[pair.Open]);
            Assert.AreEqual('}', text[pair.Close]);
            Assert.IsFalse(pair.CanFold);
            Assert.DoesNotContain(bracket => bracket.Open == pair.Open || bracket.Close == pair.Open, source.Brackets);
        }
    }

    [TestMethod]
    public void DoesNotInventHtmlPairsAcrossMalformedTagsOrRazorBranches()
    {
        const string text = """
            @if (true)
            {
                @:<cross>
            }
            else
            {
                @:</cross>
            }
            <bad><nested></bad></nested>
            <broken></broken extra>
            <valid>Text</valid>
            """;
        var source = new RazorSourceFile(text, Path.Combine(Path.GetTempPath(), "MalformedGuideFixture.cshtml"));
        var pair = Assert.ContainsSingle(source.TagPairs);
        Assert.AreEqual("valid", text.Substring(pair.OpenName, pair.NameLength));
    }

    [TestMethod]
    public void RazorDoesNotLinkCssAcrossPotentiallyGeneratedBraces()
    {
        const string text = """
            <style>
                .dynamic {
                    @Html.Raw(Model.Css)
                }
                .safe {
                    display: block;
                }
            </style>
            """;
        var source = new RazorSourceFile(text, Path.Combine(Path.GetTempPath(), "DynamicStyleFixture.cshtml"));
        var safe = Assert.ContainsSingle(source.MarkupBrackets);
        Assert.AreEqual(text.IndexOf(".safe {", StringComparison.Ordinal) + ".safe ".Length, safe.Open);
    }
}
