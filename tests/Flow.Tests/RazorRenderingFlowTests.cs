using Flow.Analysis;
using Flow.Model;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Flow.Tests;

[TestClass]
public sealed class RazorRenderingFlowTests
{
    [TestMethod]
    public void ConsecutiveMarkupIsGroupedWithinItsOwnRazorBranchInSourceOrder()
    {
        var source = """
            @if (Model.Ready) {
                <text><span>first</span></text>
                @: <b>second</b>
                @if (Model.Special) { <i>special</i> }
                @: <u>last</u>
            } else {
                <p>other</p>
            }
            """;
        var page = new RazorSourceFile(source, Path.GetFullPath("Display.cshtml"));
        var graph = page.Analyze(-1);
        var ready = Condition(graph, "Model.Ready");
        var before = Next(graph, ready, "True");
        StringAssert.Contains(before.Label, "<span>first</span> <b>second</b>");
        Assert.AreEqual(2, before.Source!.Line);
        var special = Next(graph, before);
        Assert.AreEqual(Condition(graph, "Model.Special"), special);
        StringAssert.Contains(Next(graph, special, "True").Label, "<i>special</i>");
        var last = Next(graph, special, "False");
        StringAssert.Contains(last.Label, "<u>last</u>");
        Assert.AreEqual(5, last.Source!.Line);
        StringAssert.Contains(Next(graph, ready, "False").Label, "<p>other</p>");
    }

    [TestMethod]
    [DataRow("\n")]
    [DataRow("\r\n")]
    public void MarkupOnlyIfAndElseIfConnectBothOutcomesDirectlyToTheContinuation(string newline)
    {
        var source = """
            @page
            @if (Model.IsReady)
            {
                <p>Ready</p>
            }
            else if (Model.IsPending)
            {
                <p>Pending</p>
            }
            else
            {
                <p>Unavailable</p>
            }
            """.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", newline, StringComparison.Ordinal);
        var path = Path.GetFullPath("Conditional.cshtml");
        var page = new RazorSourceFile(source, path);
        Assert.AreEqual(1, page.Entries.Count);
        var graph = page.Analyze(-1);

        var first = Condition(graph, "Model.IsReady");
        var second = Condition(graph, "Model.IsPending");
        Assert.IsNotNull(first.Source);
        Assert.AreEqual(path, first.Source.FilePath);
        Assert.AreEqual(2, first.Source.Line);
        Assert.AreEqual("Model.IsReady", source.Substring(first.Source.Offset, first.Source.Length));

        var whenTrue = Next(graph, first, "True");
        var whenFalse = Next(graph, first, "False");
        Assert.AreEqual(second, whenFalse);
        var end = Next(graph, whenTrue);
        Assert.AreEqual("描画終了", end.Label);
        Assert.AreEqual(end, Next(graph, Next(graph, second, "True")));
        Assert.AreEqual(end, Next(graph, Next(graph, second, "False")));
        Assert.DoesNotContain(node => node.Label == "合流", graph.Nodes);
    }

    [TestMethod]
    public void OnlyNormallyCompletedRazorArmsReachTheNextCondition()
    {
        var page = new RazorSourceFile("""
            @if (Model.Ready) {
                if (Model.Abort) { return; }
                if (Model.Fail) { throw new Exception(); }
                <p>Ready</p>
            }
            @if (Model.More) { <p>More</p> }
            """, Path.GetFullPath("ContinueRendering.cshtml"));
        var graph = page.Analyze(-1);
        var ready = Condition(graph, "Model.Ready");
        var more = Condition(graph, "Model.More");
        Assert.AreEqual(more, Next(graph, ready, "False"));
        var abort = Condition(graph, "Model.Abort");
        var fail = Next(graph, abort, "False");
        Assert.AreEqual(Condition(graph, "Model.Fail"), fail);
        var draw = Next(graph, fail, "False");
        StringAssert.Contains(draw.Label, "<p>Ready</p>");
        Assert.AreEqual(more, Next(graph, draw));
        foreach (var condition in new[] { abort, fail })
        {
            var transfer = Next(graph, condition, "True");
            Assert.AreEqual(NodeKind.Transfer, transfer.Kind);
            Assert.AreEqual("描画終了", Next(graph, transfer).Label);
        }
    }

    [TestMethod]
    public void ForAndNestedIfShowContinueAndLinkBreakDirectlyToExit()
    {
        var page = new RazorSourceFile("""
            @page
            @for (var index = 0; index < Model.Total; index++)
            {
                if (Model.Skip(index))
                {
                    continue;
                }
                if (Model.Stop(index))
                {
                    break;
                    <em>unreachable</em>
                }
                <p>@index</p>
            }
            """, Path.GetFullPath("Loop.cshtml"));
        var graph = page.Analyze(-1);

        var loop = Condition(graph, "index < Model.Total");
        var skip = Condition(graph, "Model.Skip(index)");
        var stop = Condition(graph, "Model.Stop(index)");
        var end = Next(graph, loop, "False");
        Assert.AreEqual(NodeKind.End, end.Kind);
        Assert.AreEqual(skip, Next(graph, loop, "True"));
        Assert.AreEqual(stop, Next(graph, skip, "False"));
        Assert.AreEqual(loop, Next(graph, Next(graph, skip, "True")));
        Assert.AreEqual(end, Next(graph, stop, "True"));
        Assert.DoesNotContain(node => node.Label == "break", graph.Nodes);
        Assert.IsFalse(graph.Nodes.Single(node => node.Label.Contains("<em>unreachable</em>", StringComparison.Ordinal)).IsReachable);
        var drawn = Next(graph, stop, "False");
        StringAssert.Contains(drawn.Label, "<p>");
        Assert.AreEqual(loop, Next(graph, drawn));
        Assert.DoesNotContain(node => node.Label == "更新して次の反復へ", graph.Nodes);
    }

    [TestMethod]
    public void ForHeaderCallsKeepTheirSourcesAndExecutionOrder()
    {
        const string source = """
            @for (var i = GetStart(), j = PickStart(); i < Model.Total; i = Next(i), Touch(j))
            {
                if (Model.Skip(i)) { continue; }
                if (Model.Stop(i)) { break; }
                <button type="button" onclick="go()">View</button>
            }
            <script>function go() {}</script>
            """;
        var page = new RazorSourceFile(source, Path.GetFullPath("LoopCalls.cshtml"));
        var graph = page.Analyze(-1);
        var first = Next(graph, graph.Nodes.Single(node => node.Label == "サーバー側描画"));
        var second = Next(graph, first);
        var loop = Next(graph, second);
        Assert.AreEqual(("GetStart()", "PickStart()", "i < Model.Total"), (first.Label, second.Label, loop.Label));
        var skip = Next(graph, loop, "True");
        Assert.AreEqual("Model.Skip(i)", skip.Label);
        var stop = Next(graph, skip, "False");
        var increment = Next(graph, Next(graph, skip, "True"));
        var touch = Next(graph, increment);
        Assert.AreEqual(("Next(i)", "Touch(j)"), (increment.Label, touch.Label));
        Assert.AreEqual(loop, Next(graph, touch));
        Assert.AreEqual(Next(graph, loop, "False"), Next(graph, stop, "True"));
        var draw = Next(graph, stop, "False");
        Assert.AreEqual(increment, Next(graph, draw));
        var browser = Next(graph, draw, "この描画経路のイベント候補");
        Assert.AreEqual(page.Entries.Single(entry => entry.Name == "go").Id, browser.TargetMethod);
        foreach (var call in new[] { first, second, increment, touch })
        {
            Assert.AreEqual(NodeKind.Call, call.Kind);
            Assert.AreEqual(call.Label, source.Substring(call.Source!.Offset, call.Source.Length));
            Assert.AreEqual(page.FilePath, call.Source.FilePath);
        }
    }

    [TestMethod]
    public void EmptyForHasAnExplicitBackEdgeButNoFalseExit()
    {
        var graph = new RazorSourceFile("@for (;;){ }", Path.GetFullPath("Infinite.cshtml")).Analyze(-1);
        var condition = Condition(graph, "for（条件なし）");
        Assert.AreEqual(condition, Next(graph, condition, "True"));
        Assert.DoesNotContain(edge => edge.From == condition.Id && edge.Label == "False", graph.Edges);
        Assert.DoesNotContain(node => node.Kind == NodeKind.Junction, graph.Nodes);
    }

    [TestMethod]
    public void SwitchCasesAndBrowserEventsRemainSeparate()
    {
        var source = """
            @page
            @switch (Model.State)
            {
                case 1:
                    <button id="first" type="button" onclick="go()">One</button>
                    break;
                default:
                    <p>Other</p>
                    break;
            }
            <script>function go() { if (window.ready) return 1; return 0; }</script>
            """;
        var page = new RazorSourceFile(source, Path.GetFullPath("Switch.cshtml"));
        var graph = page.Analyze(-1);
        var choice = Condition(graph, "switch (Model.State)");
        var first = Next(graph, choice, "case 1");
        var fallback = Next(graph, choice, "default");
        var uiEvent = Next(graph, first, "この描画経路のイベント候補");
        Assert.IsNotNull(uiEvent.TargetMethod);
        StringAssert.Contains(uiEvent.Label, "#first");
        Assert.DoesNotContain(node => node.Label == "break", graph.Nodes);
        Assert.AreEqual(NodeKind.End, Next(graph, first).Kind);
        Assert.AreEqual(Next(graph, first), Next(graph, fallback));
        Assert.DoesNotContain(node => node.Label.Contains("window.ready", StringComparison.Ordinal), graph.Nodes);
        Assert.Contains(node => node.Label.Contains("window.ready", StringComparison.Ordinal), page.Analyze(page.Entries.Single(entry => entry.Name == "go").Id).Nodes);
    }

    [TestMethod]
    public void ForeachAndWhileEachShowAnExitAndBackEdge()
    {
        var page = new RazorSourceFile("""
            @page
            @foreach (var item in Model.Items)
            {
                <p>@item</p>
            }
            @while (Model.More())
            {
                <p>More</p>
            }
            """, Path.GetFullPath("Loops.cshtml"));
        var graph = page.Analyze(-1);
        var items = Condition(graph, "Model.Items");
        var more = Condition(graph, "Model.More()");
        Assert.AreEqual(more, Next(graph, items, "要素なし"));
        Assert.AreEqual(items, Next(graph, Next(graph, items, "要素あり")));
        Assert.AreEqual(more, Next(graph, Next(graph, more, "True")));
        Assert.AreEqual(NodeKind.End, Next(graph, more, "False").Kind);
    }

    [TestMethod]
    public void EmptyIfWithoutElseGoesDirectlyToTheSwitchAndGotoDoesNotPretendToFallThrough()
    {
        var page = new RazorSourceFile("""
            @page
            @if (Model.Visible)
            {
            }
            @switch (Model.State)
            {
                case 1:
                    goto case 2;
                case 2:
                    <p>Two</p>
                    break;
            }
            """, Path.GetFullPath("EmptyAndGoto.cshtml"));
        var graph = page.Analyze(-1);
        var check = Condition(graph, "Model.Visible");
        var choice = Condition(graph, "switch (Model.State)");
        Assert.AreEqual(choice, Next(graph, check, "False"));
        Assert.AreEqual(choice, Next(graph, check, "True"));
        var boundary = Next(graph, Next(graph, choice, "case 1"));
        StringAssert.Contains(boundary.Label, "goto");
        Assert.DoesNotContain(edge => edge.From == boundary.Id, graph.Edges);
        Assert.AreEqual(NodeKind.End, Next(graph, choice, "一致なし").Kind);
    }

    private static FlowNode Condition(FlowDiagram graph, string text) =>
        graph.Nodes.Single(node => node.Kind == NodeKind.Condition && node.Label.Contains(text, StringComparison.Ordinal));

    private static FlowNode Next(FlowDiagram graph, FlowNode node, string? label = null) =>
        graph.Nodes.Single(target => target.Id == graph.Edges.Single(edge => edge.From == node.Id && edge.Label == label).To);
}
