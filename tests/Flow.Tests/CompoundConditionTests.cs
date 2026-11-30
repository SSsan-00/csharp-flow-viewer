using Flow.Analysis;
using Flow.Model;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Flow.Tests;

[TestClass]
public sealed class CompoundConditionTests
{
    [TestMethod]
    [DataRow("a && b || c")]
    [DataRow("a && (b || c)")]
    [DataRow("!(a && (!b || c))")]
    public void PureCSharpAndScriptConditionsShareOneSourceRangeAndBothOutcomes(string test)
    {
        var code = $"class D {{ static void Run(bool a,bool b,bool c) {{ if ({test}) Yes(); else No(); }} static void Yes(){{}} static void No(){{}} }}";
        var cs = AnalysisTests.File(code);
        var script = $"function run(a,b,c) {{ if ({test}) yes(); else no(); }} function yes() {{}} function no() {{}}";
        var js = new RazorJavaScript(script, "page.cshtml", [new RazorJavaScriptFragment(script,
            new SourceRange(0, script.Length, 1, "page.cshtml"))]);
        Check(cs.Analyze(cs.Methods.Single(m => m.Name == "Run").Id), code, "D.Yes()", "D.No()");
        Check(js.Analyze(js.Entries.Single(m => m.Name == "run").Id), script, "yes()", "no()");

        void Check(FlowDiagram graph, string original, string yes, string no)
        {
            var condition = Assert.ContainsSingle(graph.Nodes.Where(n => n.Kind == NodeKind.Condition));
            Assert.AreEqual(test, condition.Label);
            Assert.AreEqual(test, original.Substring(condition.Source!.Offset, condition.Source.Length));
            Assert.AreEqual(yes, Target(graph, condition, "True").Label);
            Assert.AreEqual(no, Target(graph, condition, "False").Label);
        }
    }

    [TestMethod]
    public void WhileBackedgeReturnsToWholeGuardNotAnOperand()
    {
        var file = AnalysisTests.File("class D { static void Run(bool a, bool b) { while (a || b) Work(); Done(); } static void Work(){} static void Done(){} }");
        var graph = file.Analyze(file.Methods.Single(m => m.Name == "Run").Id);
        var guard = Assert.ContainsSingle(graph.Nodes.Where(n => n.Kind == NodeKind.Condition));
        Assert.AreEqual("a || b", guard.Label);
        var body = Target(graph, guard, "True");
        Assert.AreEqual("D.Work()", body.Label);
        Assert.AreEqual(guard, Target(graph, body, null));
        Assert.AreEqual("D.Done()", Target(graph, guard, "False").Label);
    }

    [TestMethod]
    public void ScriptShortCircuitKeepsConditionalCallAndDefinition()
    {
        const string script = "function run(a) { if (a && check()) yes(); else no(); } function check(){} function yes(){} function no(){}";
        var js = new RazorJavaScript(script, "example.js", [new RazorJavaScriptFragment(script,
            new SourceRange(0, script.Length, 1, "example.js"))]);
        var graph = js.Analyze(js.Entries.Single(m => m.Name == "run").Id);
        var first = graph.Nodes.Single(n => n.Kind == NodeKind.Condition && n.Label == "a");
        Assert.AreEqual("no()", Target(graph, first, "False").Label);
        var conditionalCall = Target(graph, first, "True");
        Assert.AreEqual(js.Entries.Single(m => m.Name == "check").Id, conditionalCall.TargetMethod);
    }

    private static FlowNode Target(FlowDiagram graph, FlowNode from, string? label)
    {
        var edge = Assert.ContainsSingle(graph.Edges.Where(e => e.From == from.Id && e.IsReachable && e.Label == label));
        return graph.Nodes.Single(n => n.Id == edge.To);
    }
}
