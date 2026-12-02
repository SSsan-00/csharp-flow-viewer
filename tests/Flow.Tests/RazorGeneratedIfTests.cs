using Flow.Analysis;
using Flow.Model;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Flow.Tests;

[TestClass]
public sealed class RazorGeneratedIfTests
{
    [TestMethod]
    [DataRow(false, false, "\n")]
    [DataRow(true, false, "\r\n")]
    [DataRow(true, true, "\r\n")]
    public void GeneratedIfShowsAStaticClientConditionNextToRazorData(bool ready, bool nested, string newline)
    {
        var entryStart = ready ? "$(function () {" : "function run() {";
        var entryEnd = ready ? "});" : "}";
        var outerStart = nested ? "@if (Model.HasPage) { <text>" : "";
        var outerEnd = nested ? "</text> }" : "";
        var source = $$"""
            <script>
            function apply() {}
            function revert() {}
            {{entryStart}}
                {{outerStart}}
                @if (Model.ShowActions) {
                    <text>
                        const label = "@(Model.Title)";
                        if (clientReady) { apply(); } else { revert(); }
                    </text>
                } else {
                    <text>cancel();</text>
                }
                {{outerEnd}}
            {{entryEnd}}
            </script>
            """.ReplaceLineEndings(newline);
        var path = Path.GetFullPath("GeneratedIf.cshtml");
        var page = new RazorSourceFile(source, path);
        var graph = page.Analyze(page.Entries.Single(entry =>
            entry.Name.StartsWith(ready ? "JavaScript " : "run", StringComparison.Ordinal)).Id);
        var server = Assert.ContainsSingle(graph.Nodes.Where(node => node.Kind == NodeKind.Condition &&
            node.Source is { } span && source.Substring(span.Offset, span.Length) == "Model.ShowActions"));
        if (nested)
        {
            var outer = Assert.ContainsSingle(graph.Nodes.Where(node => node.Label == "Model.HasPage"));
            Assert.AreEqual(server, Next(graph, outer, "True"));
        }
        var rendered = Next(graph, server, "True");
        var condition = Next(graph, rendered, "生成JS（候補）");
        Assert.AreEqual((NodeKind.Condition, "clientReady"), (condition.Kind, condition.Label));
        Assert.AreEqual(source.IndexOf("clientReady", StringComparison.Ordinal), condition.Source!.Offset);
        foreach (var (outcome, name) in new[] { ("True", "apply"), ("False", "revert") })
        {
            var call = Next(graph, condition, outcome);
            Assert.AreEqual(name + "()", call.Label);
            Assert.AreEqual(source.IndexOf(name + "();", StringComparison.Ordinal), call.Source!.Offset);
            Assert.IsNotNull(call.GeneratedFrom);
            Assert.IsTrue(call.GeneratedFrom.ControlOffset < call.Source.Offset);
            Assert.IsTrue(call.GeneratedFrom.FragmentOffset <= call.Source.Offset &&
                call.Source.Offset + call.Source.Length <= call.GeneratedFrom.FragmentOffset + call.GeneratedFrom.FragmentLength);
            Assert.AreEqual("CallExpression", call.SyntaxRole);
            Assert.AreEqual(page.Entries.Single(entry => entry.Name == name).Id, call.TargetMethod);
            Assert.AreEqual(path, call.TargetFilePath);
        }
        Assert.AreEqual("cancel()", Next(graph, Next(graph, server, "False"), "生成JS（候補）").Label);
    }

    [TestMethod]
    [DataRow("if (@(Model.Enabled)) { apply(); }")]
    [DataRow("@Html.Raw(Model.Script); if (clientReady) { apply(); }")]
    [DataRow("if (clientReady) { apply();")]
    public void UnknownCodeOrIncompleteConditionStaysAPreview(string generated)
    {
        var page = new RazorSourceFile($$"""
            <script>
            function apply() {}
            function run() {
                @if (Model.ShowActions) {
                    <text>{{generated}}</text>
                }
            }
            </script>
            """, Path.GetFullPath("UnknownIf.cshtml"));
        var graph = page.Analyze(page.Entries.Single(entry => entry.Name == "run").Id);
        var server = Assert.ContainsSingle(graph.Nodes.Where(node => node.Label == "Model.ShowActions"));
        var rendered = Next(graph, server, "True");
        StringAssert.Contains(rendered.Label, "生成JS");
        Assert.DoesNotContain(edge => edge.From == rendered.Id && edge.Label == "生成JS（候補）", graph.Edges);
        Assert.DoesNotContain(node => node.Label is "apply()" or "clientReady" or "null", graph.Nodes);
        Assert.IsTrue(graph.IsPartial);
    }

    [TestMethod]
    [DataRow("\n")]
    [DataRow("\r\n")]
    public void NestedLineOutputShowsTheQuotedClientConditionAroundAnOpaqueRazorBlock(string newline)
    {
        var source = """
            <script>
            function before() {}
            function after() {}
            function rendered() {}
            function run() {
                @if (Model.Ready) {
            @:if (outer) {
            @:  if (foo === "@Model.Value") {
            @:    before();
                    @if (Model.Extra) {
            @:    rendered();
                    }
            @:    after();
            @:  }
            @:}
                }
            }
            </script>
            """.ReplaceLineEndings(newline);
        var path = Path.GetFullPath("NestedLineOutput.cshtml");
        var page = new RazorSourceFile(source, path);
        var graph = page.Analyze(page.Entries.Single(entry => entry.Name == "run").Id);
        var server = Assert.ContainsSingle(graph.Nodes.Where(node => node.Label == "Model.Ready"));
        var candidate = Next(graph, Next(graph, server, "True"), "生成JS（候補）");
        Assert.AreEqual("outer", candidate.Label);
        var condition = Next(graph, candidate, "True");
        const string expression = "foo === \"@Model.Value\"";
        Assert.AreEqual((NodeKind.Condition, expression), (condition.Kind, condition.Label));
        Assert.AreEqual(source.IndexOf(expression, StringComparison.Ordinal), condition.Source!.Offset);
        Assert.AreEqual(expression.Length, condition.Source.Length);
        Assert.AreEqual(path, condition.Source.FilePath);
        Assert.AreEqual(8, condition.Source.Line);
        var before = Next(graph, condition, "True");
        Assert.AreEqual("before()", before.Label);
        var boundary = Next(graph, before, null);
        Assert.AreEqual(NodeKind.Exception, boundary.Kind);
        Assert.AreEqual(source.IndexOf("if (Model.Extra)", StringComparison.Ordinal),
            boundary.Source!.Offset);
        var after = Next(graph, boundary, "続行する場合");
        Assert.AreEqual("after()", after.Label);
        Assert.AreEqual(NodeKind.End, Next(graph, condition, "False").Kind);
        Assert.IsNull(before.TargetMethod);
        Assert.IsNull(after.TargetMethod);
        Assert.DoesNotContain(node => node.Label == "rendered()", graph.Nodes);
        Assert.IsTrue(graph.IsPartial);
    }

    [TestMethod]
    [DataRow("foo === \"@Html.Raw(Model.Value)\"")]
    [DataRow("@Model.Value")]
    public void NestedRazorBlockDoesNotCertifyAnOpaqueClientCondition(string expression)
    {
        var source = $$"""
            <script>
            function run() {
                @if (Model.Ready) {
            @:if ({{expression}}) {
                    @if (Model.Extra) {
            @:        rendered();
                    }
            @:}
                }
            }
            </script>
            """;
        var page = new RazorSourceFile(source, Path.GetFullPath("OpaqueNestedOutput.cshtml"));
        var graph = page.Analyze(page.Entries.Single(entry => entry.Name == "run").Id);
        Assert.DoesNotContain(node => node.Kind == NodeKind.Condition && node.Label == expression, graph.Nodes);
        Assert.IsTrue(graph.IsPartial);
    }

    [TestMethod]
    [DataRow("foo === \"@Html.Raw(Model.Value)\"", "apply();")]
    [DataRow("foo === @Html.Raw(Json.Serialize(Model.Value))", "apply(@Html.Raw(Json.Serialize(Model.Value)));")]
    [DataRow("@Html.Raw(Json.Serialize(Model.Value))", "apply();")]
    public void RawValueInLineOutputShowsOnlyClientCandidates(string condition, string call)
    {
        var source = $$"""
            <script>
            function apply(value) {}
            function cancel() {}
            function run() {
                @if (Model.Enabled) {
            @:if ({{condition}}) {
            @:    {{call}}
            @:} else {
            @:    cancel();
            @:}
                }
            }
            </script>
            """;
        var path = Path.GetFullPath("RawValue.cshtml");
        var page = new RazorSourceFile(source, path);
        var graph = page.Analyze(page.Entries.Single(entry => entry.Name == "run").Id);
        var server = Assert.ContainsSingle(graph.Nodes.Where(node => node.Label == "Model.Enabled"));
        var output = Next(graph, server, "True");
        StringAssert.Contains(output.Label, "未確定");
        var client = Next(graph, output, "生成JS（候補）");
        Assert.AreEqual(NodeKind.Condition, client.Kind);
        if (condition.StartsWith("@Html.Raw", StringComparison.Ordinal))
            Assert.AreEqual("Razorで生成される条件（未確定）", client.Label);
        Assert.AreEqual(source.IndexOf(condition, StringComparison.Ordinal), client.Source!.Offset);
        Assert.AreEqual(condition.Length, client.Source.Length);
        Assert.AreEqual(path, client.Source.FilePath);
        var apply = Next(graph, client, "True");
        Assert.AreEqual(NodeKind.Call, apply.Kind);
        Assert.IsTrue(apply.Label.StartsWith("apply(", StringComparison.Ordinal));
        Assert.AreEqual(source.IndexOf(call, StringComparison.Ordinal), apply.Source!.Offset);
        Assert.IsNull(apply.TargetMethod);
        var cancel = Next(graph, client, "False");
        Assert.AreEqual("cancel()", cancel.Label);
        Assert.IsNull(cancel.TargetMethod);
        Assert.IsNull(apply.TargetFilePath);
        Assert.IsNull(cancel.TargetFilePath);
        Assert.IsTrue(graph.IncompleteAnnotationEvidence);
        Assert.IsTrue(graph.IsPartial);
    }

    [TestMethod]
    [DataRow("$", false)]
    [DataRow("jQuery", false)]
    [DataRow("$", true)]
    [DataRow("jQuery", true)]
    public void RawValueCandidatesKeepTheJQueryFilterWithoutHidingCustomReceivers(string jquery, bool shadowed)
    {
        var source = $$"""
            <script>
            function audit() {}
            function run({{(shadowed ? jquery : "")}}) {
                @if (Model.Enabled) {
            @:if (status === "@Html.Raw(Model.Value)") {
            @:    {{jquery}}("#target").addClass("active").removeClass("hidden").removeAttr("title").attr("role", "alert").off("change");
            @:    widget.addClass("custom");
            @:    audit();
            @:}
                }
            }
            </script>
            """;
        var page = new RazorSourceFile(source, Path.GetFullPath("RawJQuery.cshtml"));
        var graph = page.Analyze(page.Entries.Single(entry => entry.Name == "run").Id);
        var server = Assert.ContainsSingle(graph.Nodes.Where(node => node.Label == "Model.Enabled"));
        var condition = Next(graph, Next(graph, server, "True"), "生成JS（候補）");
        Assert.AreEqual(NodeKind.Condition, condition.Kind);
        var first = Next(graph, condition, "True");
        if (!shadowed)
        {
            Assert.AreEqual("widget.addClass(\"custom\")", first.Label);
            Assert.DoesNotContain(node => node.Kind == NodeKind.Call && node.Label.Contains("#target"), graph.Nodes);
        }
        else
        {
            Assert.IsTrue(first.Label.StartsWith(jquery + "(\"#target\")", StringComparison.Ordinal));
            first = Assert.ContainsSingle(graph.Nodes.Where(node => node.Label == "widget.addClass(\"custom\")"));
        }
        var audit = Next(graph, first, null);
        Assert.AreEqual("audit()", audit.Label);
        Assert.IsNull(audit.TargetMethod);
        Assert.IsTrue(graph.IncompleteAnnotationEvidence);
    }

    private static FlowNode Next(FlowDiagram graph, FlowNode from, string? outcome)
    {
        var edge = Assert.ContainsSingle(graph.Edges.Where(edge => edge.From == from.Id && edge.Label == outcome));
        return graph.Nodes.Single(node => node.Id == edge.To);
    }
}
